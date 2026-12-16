// Slab Mover: named slabs (airships) that can be selected, moved, copied and deleted as one thing, crew and all.
//
// The game's selection is a box; this keeps its own: exactly the pieces in a ship's index, lit with the game's own
// highlight. Moves go through ops every client understands (see Mover), so players need nothing installed.
//
// GM only. The controls are in the Slab Mover symbiote (side panel), which talks to this plugin through PanelServer.
// With a ship selected the keyboard also works: Ctrl+X move it (click where it goes), Ctrl+C place a copy, Delete
// delete it, Escape let go. Numpad nudges are off by default (TaleSpire's camera uses those keys too).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using DataModel;
using HarmonyLib;
using Unity.Mathematics;
using UnityEngine;

namespace SlabMover
{
    [BepInPlugin(Guid, Name, Version)]
    public class SlabMoverPlugin : BaseUnityPlugin
    {
        public const string Guid = "org.chibi.slabmover";
        public const string Name = "Slab Mover";
        public const string Version = "0.2.1";

        internal static SlabMoverPlugin Instance;
        internal static ManualLogSource Log;
        internal static float MiniDelay => Instance._miniDelay.Value;

        private ConfigEntry<float> _miniDelay;
        private ConfigEntry<float> _nudgeStep;
        private ConfigEntry<float> _nudgeRise;
        private ConfigEntry<bool> _nudgeKeys;
        private ConfigEntry<int> _port;
        private ConfigEntry<string> _token;

        private PanelServer _server;
        private string _message = "";
        private float _messageUntil;

        private string _selected;               // the selected ship's name
        private List<LivePiece> _lit = new List<LivePiece>();
        private int _missing;
        private float _relightAt;
        private string _boardKey;
        private float3 _queuedShift;            // nudges asked for while a move was finishing

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            _miniDelay = Config.Bind("Moving", "MiniDelaySeconds", 0.75f,
                new ConfigDescription("How long after a ship lands its minis are dropped aboard (the new deck must be there first).", new AcceptableValueRange<float>(0.1f, 5f)));
            _nudgeStep = Config.Bind("Moving", "NudgeTiles", 1f, new ConfigDescription("How far a nudge moves a ship sideways, in tiles.", new AcceptableValueRange<float>(1f, 20f)));
            _nudgeRise = Config.Bind("Moving", "NudgeRiseTiles", 0.5f, new ConfigDescription("How far a nudge moves a ship up or down, in tiles.", new AcceptableValueRange<float>(0.25f, 10f)));
            _nudgeKeys = Config.Bind("Moving", "NumpadNudges", false,
                "Numpad 8/2/4/6 north/south/west/east, 9/3 up/down nudge the selected ship. Off by default: TaleSpire's camera moves with them too.");
            _port = Config.Bind("Panel", "Port", 47914, new ConfigDescription("Where the symbiote finds the plugin (127.0.0.1 only).", new AcceptableValueRange<int>(1024, 65535)));
            _token = Config.Bind("Panel", "Token", "", "Shared with the symbiote through its connection.js; made on first run.");
            if (string.IsNullOrEmpty(_token.Value)) _token.Value = System.Guid.NewGuid().ToString("N") + System.Guid.NewGuid().ToString("N");

            new Harmony(Guid).PatchAll();
            if (!Pieces.Ready) Logger.LogError("This TaleSpire version has changed its board internals; Slab Mover cannot read pieces.");
            try
            {
                _server = new PanelServer(_port.Value, _token.Value);
            }
            catch (Exception e)
            {
                Logger.LogError($"The panel link could not open port {_port.Value}: {e.Message}");
            }
            WriteConnection();
            Logger.LogInfo($"{Name} {Version} loaded");
        }

        private void OnDestroy() => _server?.Dispose();

        /// <summary>Tells the symbiote where to find this plugin: connection.js in its own folder.</summary>
        private void WriteConnection()
        {
            string folder = Path.Combine(Application.persistentDataPath, "Symbiotes", "SlabMover");
            try
            {
                if (!Directory.Exists(folder))
                {
                    Logger.LogWarning($"No Slab Mover symbiote at {folder}; the panel will not find the plugin.");
                    return;
                }
                File.WriteAllText(Path.Combine(folder, "connection.js"),
                    $"window.SLAB_MOVER = {{ port: {_port.Value}, token: \"{_token.Value}\" }};\n");
            }
            catch (Exception e)
            {
                Logger.LogError($"Could not write the symbiote's connection.js: {e.Message}");
            }
        }

        internal static void Say(string text)
        {
            Log.LogInfo(text);
            if (Instance == null) return;
            Instance._message = text;
            Instance._messageUntil = Time.unscaledTime + 10f;
        }

        private Ship Selected => _selected == null ? null : ShipIndex.Find(_selected);

        private void Update()
        {
            TrackBoard();
            _server?.Serve(StateJson, Run);
            Board board = BoardSessionManager.Board;
            if (board == null || _boardKey == null) return;

            if (_selected != null && Selected == null) Select(null);
            if (Selected != null && Time.unscaledTime >= _relightAt)
            {
                // pieces come and go (moves, edits): look them up again now and then, and keep them lit
                _relightAt = Time.unscaledTime + 0.5f;
                if (!Mover.Busy) _lit = Pieces.Resolve(board, Selected, out _missing);
                Mover.Highlight(board, _lit, true);
            }

            if (!Mover.Busy && math.any(_queuedShift != float3.zero))
            {
                float3 shift = _queuedShift;
                _queuedShift = float3.zero;
                StartCoroutine(Mover.Shift(Selected, shift));
            }

            // keys stand down while the game's own box selection tool has them
            if (!LocalClient.IsInGmMode || Selected == null || BoardToolManager.CurrentTool is TilesSelectionBoardTool) return;
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.X)) Mover.BeginPlace(Selected, move: true);
            else if (ctrl && Input.GetKeyDown(KeyCode.C)) Mover.BeginPlace(Selected, move: false);
            // plain Delete only: Ctrl+Shift+Delete belongs to Board Prune
            else if (!ctrl && !Input.GetKey(KeyCode.LeftShift) && !Input.GetKey(KeyCode.RightShift) && Input.GetKeyDown(KeyCode.Delete)) DeleteSelected();
            else if (Input.GetKeyDown(KeyCode.Escape) && !Mover.Placing) Select(null);

            if (!_nudgeKeys.Value) return;
            float step = _nudgeStep.Value, rise = _nudgeRise.Value;
            if (Input.GetKeyDown(KeyCode.Keypad8)) _queuedShift.z += step;
            if (Input.GetKeyDown(KeyCode.Keypad2)) _queuedShift.z -= step;
            if (Input.GetKeyDown(KeyCode.Keypad6)) _queuedShift.x += step;
            if (Input.GetKeyDown(KeyCode.Keypad4)) _queuedShift.x -= step;
            if (Input.GetKeyDown(KeyCode.Keypad9)) _queuedShift.y += rise;
            if (Input.GetKeyDown(KeyCode.Keypad3)) _queuedShift.y -= rise;
        }

        private void LateUpdate() => Mover.HoldGhost();

        private void TrackBoard()
        {
            // only a different board is a new board: loading flickers and a missing board keep what we have
            if (BoardSessionManager.Board == null || BoardSessionManager.IsLoading) return;
            string key = $"{CampaignSessionManager.Id}.{BoardSessionManager.CurrentBoardInfo.Id}";
            if (key == _boardKey) return;
            Select(null);
            Mover.Cancel();
            _boardKey = key;
            ShipIndex.Load(CampaignSessionManager.Id.ToString(), BoardSessionManager.CurrentBoardInfo.Id.ToString());
        }

        private void Select(string name)
        {
            if (_lit.Count > 0) Mover.Highlight(BoardSessionManager.Board, _lit, false);
            _lit = new List<LivePiece>();
            _missing = 0;
            _selected = name;
            _relightAt = 0;
            _queuedShift = float3.zero;
        }

        private void Undo()
        {
            Ship ship = Mover.LastShip == null ? null : ShipIndex.Find(Mover.LastShip);
            if (ship == null) Say("Nothing to undo.");
            else if (Mover.LastTurned) Say("That move turned the ship; place it back by hand (Move).");
            else
            {
                float3 back = -Mover.LastShift;
                Mover.LastShip = null;
                StartCoroutine(Mover.Shift(ship, back));
            }
        }

        private void DeleteSelected()
        {
            Ship ship = Selected;
            Select(null);
            if (ship != null) Mover.Delete(ship);
        }

        // ---- the panel ----

        private string StateJson()
        {
            Board board = BoardSessionManager.Board;
            string Rows(IEnumerable<(string name, int pieces)> rows) =>
                Json.Arr(rows.Select(r => Json.Obj(("name", Json.Str(r.name)), ("pieces", Json.Num(r.pieces)))));
            return Json.Obj(
                ("version", Json.Str(Version)),
                ("board", Json.Bool(board != null && _boardKey != null)),
                ("gm", Json.Bool(LocalClient.IsInGmMode)),
                ("busy", Json.Bool(Mover.Busy || Mover.Placing)),
                ("canUndo", Json.Bool(Mover.LastShip != null && !Mover.LastTurned)),
                ("boxReady", Json.Bool(TilesSelectionBoardTool.TryGetWipSelection(out _))),
                ("selected", Json.Str(Selected?.name)),
                ("message", Json.Str(Time.unscaledTime < _messageUntil ? _message : "")),
                ("indexNext", Json.Str(Mover.IndexNextPasteName)),
                ("lit", Json.Num(_lit.Count)),
                ("missing", Json.Num(_missing)),
                ("nudge", Json.Num(_nudgeStep.Value)),
                ("rise", Json.Num(_nudgeRise.Value)),
                ("ships", Rows(ShipIndex.Current.ships.Select(s => (s.name, s.pieces.Count)))),
                ("library", Rows(Library.All.Select(s => (s.name, s.pieces)))));
        }

        private string Run(Command cmd)
        {
            string answer;
            try
            {
                answer = Do(cmd);
            }
            catch (Exception e)
            {
                Log.LogError($"{cmd.op}: {e}");
                answer = $"That failed: {e.Message}";
            }
            if (!string.IsNullOrEmpty(answer)) Say(answer);
            return Json.Obj(("ok", "true"), ("message", Json.Str(answer ?? "")));
        }

        private string Do(Command cmd)
        {
            if (BoardSessionManager.Board == null || _boardKey == null) return "Open a board first.";
            if (!LocalClient.IsInGmMode) return "Only the GM, in GM mode, can do that.";
            Ship ship = Selected;
            switch (cmd.op)
            {
                case "select":
                    Select(ShipIndex.Find(cmd.name) != null ? cmd.name : null);
                    return null;
                case "deselect":
                    Select(null);
                    return null;
                case "fromBox":
                    return IndexBox(cmd.name);
                case "namePaste":
                    Mover.IndexNextPaste(cmd.name);
                    return null;
                case "forget":
                    var gone = ShipIndex.Find(cmd.name);
                    if (gone == null) return null;
                    if (gone == ship) Select(null);
                    ShipIndex.Current.ships.Remove(gone);
                    ShipIndex.Save();
                    return $"Forgot {gone.name} (its pieces stay on the board).";
                case "rename":
                    var named = ShipIndex.Find(cmd.name);
                    if (named == null || string.IsNullOrWhiteSpace(cmd.newName)) return null;
                    named.name = ShipIndex.FreeName(cmd.newName);
                    if (_selected == cmd.name) _selected = named.name;
                    ShipIndex.Save();
                    // the design follows the ship's name
                    var design = Library.Find(cmd.name);
                    if (design != null && Library.Find(named.name) == null)
                    {
                        Library.Save(named.name, Convert.FromBase64String(design.code), design.pieces);
                        Library.Remove(cmd.name);
                    }
                    return null;
                case "place":
                    var saved = Library.Find(cmd.name);
                    if (saved == null) return $"{cmd.name} is not in the library.";
                    Mover.BeginPlaceSaved(saved);
                    return null;
                case "unsave":
                    Library.Remove(cmd.name);
                    return $"Took {cmd.name} out of the library (ships already placed stay).";
            }
            if (ship == null) return "Select a ship first.";
            switch (cmd.op)
            {
                case "move":
                    Mover.BeginPlace(ship, move: true);
                    return null;
                case "copy":
                    Mover.BeginPlace(ship, move: false);
                    return null;
                case "delete":
                    DeleteSelected();
                    return null;
                case "addBox":
                    return EditFromBox(ship, add: true);
                case "removeBox":
                    return EditFromBox(ship, add: false);
                case "nudge":
                    _queuedShift += new float3(cmd.x, cmd.y, cmd.z) * new float3(_nudgeStep.Value, _nudgeRise.Value, _nudgeStep.Value);
                    return null;
                case "undo":
                    Undo();
                    return null;
                case "save":
                    var all = Pieces.Resolve(BoardSessionManager.Board, ship, out _);
                    if (all.Count == 0) return $"None of {ship.name}'s pieces are here.";
                    Mover.SaveDesign(ship.name, all);
                    return $"{ship.name} saved to the library ({all.Count} pieces).";
                default:
                    return $"Unknown command {cmd.op}.";
            }
        }

        /// <summary>The pieces in the game's own box selection (select tool), as it would take them.</summary>
        private static bool BoxPieces(out List<LivePiece> pieces, out string problem)
        {
            pieces = null;
            problem = null;
            if (!TilesSelectionBoardTool.TryGetWipSelection(out var wip))
            {
                problem = "Draw a box with the game's selection tool first.";
                return false;
            }
            pieces = Pieces.In(BoardSessionManager.Board, wip.Bounds);
            if (pieces.Count == 0) problem = "Nothing in that box.";
            return pieces.Count > 0;
        }

        private string IndexBox(string name)
        {
            if (!BoxPieces(out var pieces, out string problem)) return problem;
            var ship = new Ship { name = ShipIndex.FreeName(name) };
            var seen = new HashSet<string>();
            var unique = new List<LivePiece>();
            foreach (var p in pieces)
                if (seen.Add(p.Key))
                {
                    ship.pieces.Add(Pieces.KeyOf(in p.Layout, in p.Placeable));
                    unique.Add(p);
                }
            ShipIndex.Current.ships.Add(ship);
            ShipIndex.Save();
            Mover.SaveDesign(ship.name, unique);
            Select(ship.name);
            return $"\"{ship.name}\": {ship.pieces.Count} pieces, saved to the library.";
        }

        private string EditFromBox(Ship ship, bool add)
        {
            if (!BoxPieces(out var pieces, out string problem)) return problem;
            var keys = new HashSet<string>(ship.pieces.Select(k => k.Key));
            int changed = 0;
            foreach (var p in pieces)
            {
                if (add && keys.Add(p.Key))
                {
                    ship.pieces.Add(Pieces.KeyOf(in p.Layout, in p.Placeable));
                    changed++;
                }
                else if (!add && keys.Remove(p.Key)) changed++;
            }
            if (!add) ship.pieces.RemoveAll(k => !keys.Contains(k.Key));
            ShipIndex.Save();
            var now = Pieces.Resolve(BoardSessionManager.Board, ship, out _);
            if (now.Count > 0) Mover.SaveDesign(ship.name, now);
            if (!add) Select(ship.name); // unlight what left
            return $"{ship.name}: {(add ? "added" : "removed")} {changed} pieces ({ship.pieces.Count} now).";
        }
    }
}
