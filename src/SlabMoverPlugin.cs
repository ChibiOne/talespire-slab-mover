// Slab Mover: named slabs (airships) that can be selected, moved, copied and deleted as one thing, crew and all.
//
// The game's selection is a box; this keeps its own: exactly the pieces in a ship's index, lit with the game's own
// highlight. Moves go through ops every client understands (see Mover), so players need nothing installed.
//
// GM only. Ctrl+Shift+M opens the window. With a ship selected: Ctrl+X move it (click where it goes), Ctrl+C place
// a copy, Delete delete it, the numpad nudges it (8/2/4/6 north/south/west/east, 9/3 up/down), Escape lets go.
// "Undo move" (a button, not Ctrl+Z, which stays the game's) takes the last straight move back.

using System.Collections.Generic;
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
        public const string Version = "0.1.0";

        internal static SlabMoverPlugin Instance;
        internal static ManualLogSource Log;
        internal static float MiniDelay => Instance._miniDelay.Value;

        private ConfigEntry<KeyboardShortcut> _windowKey;
        private ConfigEntry<float> _miniDelay;
        private ConfigEntry<float> _nudgeStep;
        private ConfigEntry<float> _nudgeRise;

        private bool _open;
        private Rect _rect = new Rect(80, 120, 380, 460);
        private Vector2 _scroll;
        private string _newName = "Cloudstrider";
        private string _message = "";
        private float _messageUntil;

        private string _selected;               // the selected ship's name
        private List<LivePiece> _lit = new List<LivePiece>();
        private float _relightAt;
        private string _boardKey;
        private float3 _queuedShift;            // nudges pressed while a move was finishing

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            _windowKey = Config.Bind("Keys", "Window", new KeyboardShortcut(KeyCode.M, KeyCode.LeftControl, KeyCode.LeftShift), "Opens and closes the Slab Mover window.");
            _miniDelay = Config.Bind("Moving", "MiniDelaySeconds", 0.75f,
                new ConfigDescription("How long after a ship lands its minis are dropped aboard (the new deck must be there first).", new AcceptableValueRange<float>(0.1f, 5f)));
            _nudgeStep = Config.Bind("Moving", "NudgeTiles", 1f, new ConfigDescription("How far a numpad nudge moves a ship sideways, in tiles.", new AcceptableValueRange<float>(1f, 20f)));
            _nudgeRise = Config.Bind("Moving", "NudgeRiseTiles", 0.5f, new ConfigDescription("How far numpad 9/3 move a ship up or down, in tiles.", new AcceptableValueRange<float>(0.25f, 10f)));
            new Harmony(Guid).PatchAll();
            if (!Pieces.Ready) Logger.LogError("This TaleSpire version has changed its board internals; Slab Mover cannot read pieces.");
            Logger.LogInfo($"{Name} {Version} loaded");
        }

        internal static void Say(string text)
        {
            Log.LogInfo(text);
            if (Instance == null) return;
            Instance._message = text;
            Instance._messageUntil = Time.unscaledTime + 8f;
        }

        private Ship Selected => _selected == null ? null : ShipIndex.Find(_selected);

        private void Update()
        {
            TrackBoard();
            if (_windowKey.Value.IsDown()) _open = !_open;
            Board board = BoardSessionManager.Board;
            if (board == null || _boardKey == null) return;

            if (Selected == null && _lit.Count > 0) Select(null);
            if (Selected != null && Time.unscaledTime >= _relightAt)
            {
                // pieces come and go (moves, edits): look them up again now and then, and keep them lit
                _relightAt = Time.unscaledTime + 0.5f;
                if (!Mover.Busy) _lit = Pieces.Resolve(board, Selected, out _);
                Mover.Highlight(board, _lit, true);
            }

            // keys stand down while typing in the window, and while the game's own box selection tool has them
            if (!LocalClient.IsInGmMode || Selected == null || GUIUtility.keyboardControl != 0 || BoardToolManager.CurrentTool is TilesSelectionBoardTool) return;
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.X)) Mover.BeginPlace(Selected, move: true);
            else if (ctrl && Input.GetKeyDown(KeyCode.C)) Mover.BeginPlace(Selected, move: false);
            else if (Input.GetKeyDown(KeyCode.Delete)) DeleteSelected();
            else if (Input.GetKeyDown(KeyCode.Escape)) Select(null);

            float step = _nudgeStep.Value, rise = _nudgeRise.Value;
            if (Input.GetKeyDown(KeyCode.Keypad8)) _queuedShift.z += step;
            if (Input.GetKeyDown(KeyCode.Keypad2)) _queuedShift.z -= step;
            if (Input.GetKeyDown(KeyCode.Keypad6)) _queuedShift.x += step;
            if (Input.GetKeyDown(KeyCode.Keypad4)) _queuedShift.x -= step;
            if (Input.GetKeyDown(KeyCode.Keypad9)) _queuedShift.y += rise;
            if (Input.GetKeyDown(KeyCode.Keypad3)) _queuedShift.y -= rise;
            if (!Mover.Busy && math.any(_queuedShift != float3.zero))
            {
                float3 shift = _queuedShift;
                _queuedShift = float3.zero;
                Nudge(shift);
            }
        }

        private void TrackBoard()
        {
            string key = BoardSessionManager.Board != null && !BoardSessionManager.IsLoading
                ? $"{CampaignSessionManager.Id}.{BoardSessionManager.CurrentBoardInfo.Id}"
                : null;
            if (key == _boardKey) return;
            Select(null);
            Mover.Cancel();
            _boardKey = key;
            if (key == null) ShipIndex.Unload();
            else ShipIndex.Load(CampaignSessionManager.Id.ToString(), BoardSessionManager.CurrentBoardInfo.Id.ToString());
        }

        private void Select(string name)
        {
            if (_lit.Count > 0) Mover.Highlight(BoardSessionManager.Board, _lit, false);
            _lit = new List<LivePiece>();
            _selected = name;
            _relightAt = 0;
            _queuedShift = float3.zero;
        }

        private void Nudge(float3 shift)
        {
            Ship ship = Selected;
            if (ship != null) StartCoroutine(Mover.Shift(ship, shift));
        }

        private void Undo()
        {
            Ship ship = Mover.LastShip == null ? null : ShipIndex.Find(Mover.LastShip);
            if (ship == null) Say("Nothing to undo.");
            else if (Mover.LastTurned) Say("That move turned the ship; place it back by hand (Ctrl+X).");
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

        // ---- the window ----

        private void OnGUI()
        {
            if (!_open) return;
            _rect = GUILayout.Window(0x5A8B, _rect, DrawWindow, $"{Name} {Version}");
        }

        private void DrawWindow(int id)
        {
            Board board = BoardSessionManager.Board;
            if (board == null || _boardKey == null)
            {
                GUILayout.Label("Open a board first.");
                GUI.DragWindow();
                return;
            }
            if (!LocalClient.IsInGmMode)
            {
                GUILayout.Label("GM mode only.");
                GUI.DragWindow();
                return;
            }

            GUILayout.Label("New ship");
            _newName = GUILayout.TextField(_newName);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("From the box selection")) IndexBox(_newName);
            if (GUILayout.Button(Mover.IndexNextPasteName == null ? "Name the next paste" : "Waiting for a paste...")) Mover.IndexNextPaste(_newName);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Ships on this board");
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(180));
            foreach (var ship in ShipIndex.Current.ships.ToList())
            {
                GUILayout.BeginHorizontal();
                bool on = ship.name == _selected;
                if (GUILayout.Toggle(on, $"{ship.name} ({ship.pieces.Count})", "Button") != on) Select(on ? null : ship.name);
                if (GUILayout.Button("Forget", GUILayout.Width(60)))
                {
                    if (on) Select(null);
                    ShipIndex.Current.ships.Remove(ship);
                    ShipIndex.Save();
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();

            Ship sel = Selected;
            if (sel != null)
            {
                GUILayout.Label($"{sel.name}: {_lit.Count} of {sel.pieces.Count} pieces found here");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Move (Ctrl+X)")) Mover.BeginPlace(sel, move: true);
                if (GUILayout.Button("Copy (Ctrl+C)")) Mover.BeginPlace(sel, move: false);
                if (GUILayout.Button("Delete")) DeleteSelected();
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Add box")) EditFromBox(sel, add: true);
                if (GUILayout.Button("Remove box")) EditFromBox(sel, add: false);
                if (GUILayout.Button("Undo move")) Undo();
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                float s = _nudgeStep.Value, r = _nudgeRise.Value;
                if (GUILayout.Button("N")) Nudge(new float3(0, 0, s));
                if (GUILayout.Button("S")) Nudge(new float3(0, 0, -s));
                if (GUILayout.Button("W")) Nudge(new float3(-s, 0, 0));
                if (GUILayout.Button("E")) Nudge(new float3(s, 0, 0));
                if (GUILayout.Button("Up")) Nudge(new float3(0, r, 0));
                if (GUILayout.Button("Down")) Nudge(new float3(0, -r, 0));
                GUILayout.EndHorizontal();
            }

            if (Time.unscaledTime < _messageUntil) GUILayout.Label(_message);
            GUI.DragWindow();
        }

        /// <summary>The pieces in the game's own box selection (select tool), as it would take them.</summary>
        private bool BoxPieces(out List<LivePiece> pieces)
        {
            pieces = null;
            if (!TilesSelectionBoardTool.TryGetWipSelection(out var wip))
            {
                Say("Draw a box with the game's selection tool first.");
                return false;
            }
            pieces = Pieces.In(BoardSessionManager.Board, wip.Bounds);
            if (pieces.Count == 0)
            {
                Say("Nothing in that box.");
                return false;
            }
            return true;
        }

        private void IndexBox(string name)
        {
            if (!BoxPieces(out var pieces)) return;
            var ship = new Ship { name = ShipIndex.FreeName(name) };
            var seen = new HashSet<string>();
            foreach (var p in pieces)
                if (seen.Add(p.Key)) ship.pieces.Add(Pieces.KeyOf(in p.Layout, in p.Placeable));
            ShipIndex.Current.ships.Add(ship);
            ShipIndex.Save();
            Select(ship.name);
            Say($"\"{ship.name}\": {ship.pieces.Count} pieces.");
        }

        private void EditFromBox(Ship ship, bool add)
        {
            if (!BoxPieces(out var pieces)) return;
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
            if (!add) Select(ship.name); // unlight what left
            Say($"{ship.name}: {(add ? "added" : "removed")} {changed} pieces ({ship.pieces.Count} now).");
        }
    }
}
