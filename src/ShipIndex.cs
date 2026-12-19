// The index: which pieces make up each named slab, per board, kept in a file on the GM's machine.
//
// TaleSpire gives a placed piece no lasting id; it knows a piece by what it is and where it stands (the per-piece
// delete names it by asset, rotation and exact bounds). So does the index: a piece is its asset, its origin in
// hundredths of a tile and its rotation byte. After every move the index is rewritten from what was pasted.

using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;

namespace SlabMover
{
    [Serializable]
    public class PieceKey
    {
        public string a;   // the asset (ContentGuid as the game prints it)
        public int x, y, z; // origin, hundredths of a tile (y is up)
        public int r;       // rotation byte, as the board stores it

        public string Key => $"{a}|{x}|{y}|{z}|{r}";
    }

    [Serializable]
    public class Ship
    {
        public string name;
        public float speed;   // per round, in the campaign's first distance unit (0: not set)
        public List<PieceKey> pieces = new List<PieceKey>();
    }

    [Serializable]
    public class BoardIndex
    {
        public List<Ship> ships = new List<Ship>();
    }

    public static class ShipIndex
    {
        private static string _file;
        public static BoardIndex Current = new BoardIndex();

        private static string Folder => Path.Combine(Paths.ConfigPath, "SlabMover");

        /// <summary>Loads the index for a board (campaign + board ids make the file name).</summary>
        public static void Load(string campaignId, string boardId)
        {
            _file = Path.Combine(Folder, $"{campaignId}.{boardId}.json");
            Current = new BoardIndex();
            try
            {
                if (File.Exists(_file)) Current = Read(File.ReadAllText(_file));
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogError($"Could not read {_file}: {e.Message}");
            }
        }

        public static void Unload()
        {
            _file = null;
            Current = new BoardIndex();
        }

        public static void Save()
        {
            if (_file == null) return;
            try
            {
                Directory.CreateDirectory(Folder);
                string tmp = _file + ".tmp";
                File.WriteAllText(tmp, Write(Current));
                if (File.Exists(_file)) File.Delete(_file);
                File.Move(tmp, _file);
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogError($"Could not write {_file}: {e.Message}");
            }
        }

        public static Ship Find(string name) => Current.ships.Find(s => s.name == name);

        // the file: {"ships": [{"name": "...", "pieces": [["asset", x, y, z, r], ...]}, ...]}, a piece a line
        private static string Write(BoardIndex index)
        {
            var ships = new List<string>();
            foreach (var ship in index.ships)
            {
                var pieces = new List<string>();
                foreach (var k in ship.pieces) pieces.Add($"[{Json.Str(k.a)},{k.x},{k.y},{k.z},{k.r}]");
                ships.Add("{\"name\":" + Json.Str(ship.name) + ",\"speed\":" + Json.Num(ship.speed) + ",\"pieces\":" + Json.Arr(pieces, ",\n  ") + "}");
            }
            return "{\"ships\":" + Json.Arr(ships, ",\n") + "}\n";
        }

        private static BoardIndex Read(string text)
        {
            var index = new BoardIndex();
            if (!(Json.Parse(text) is Dictionary<string, object> root)) return index;
            foreach (var o in root.GetArr("ships"))
            {
                if (!(o is Dictionary<string, object> s) || s.GetStr("name") == null) continue;
                var ship = new Ship { name = s.GetStr("name"), speed = (float)s.GetNum("speed") };
                foreach (var p in s.GetArr("pieces"))
                    if (p is List<object> v && v.Count == 5 && v[0] is string a)
                        ship.pieces.Add(new PieceKey { a = a, x = (int)(double)v[1], y = (int)(double)v[2], z = (int)(double)v[3], r = (int)(double)v[4] });
                index.ships.Add(ship);
            }
            return index;
        }

        /// <summary>A free name: the one asked for, or it with " 2", " 3"... after it.</summary>
        public static string FreeName(string wanted)
        {
            wanted = string.IsNullOrWhiteSpace(wanted) ? "Ship" : wanted.Trim();
            if (Find(wanted) == null) return wanted;
            for (int n = 2; ; n++)
                if (Find($"{wanted} {n}") == null) return $"{wanted} {n}";
        }
    }
}

namespace SlabMover
{
    /// <summary>A ship's design, kept for every board: its slab (a slab code: base64 of the compressed slab).</summary>
    [Serializable]
    public class SavedSlab
    {
        public string name;
        public int pieces;
        public string saved;   // when, as ISO 8601
        public string code;
        public List<Bounds> boxes = new List<Bounds>(); // each piece's box in the slab's own space (older designs: none)
    }

    /// <summary>The library: ship designs saved once defined, to place on any board of any campaign.</summary>
    public static class Library
    {
        private static string Folder => Path.Combine(Paths.ConfigPath, "SlabMover", "library");
        private static List<SavedSlab> _cache;

        public static List<SavedSlab> All
        {
            get
            {
                if (_cache != null) return _cache;
                _cache = new List<SavedSlab>();
                if (!Directory.Exists(Folder)) return _cache;
                foreach (string file in Directory.GetFiles(Folder, "*.json"))
                {
                    try
                    {
                        var o = Json.Parse(File.ReadAllText(file)) as Dictionary<string, object>;
                        var s = new SavedSlab { name = o.GetStr("name"), pieces = (int)o.GetNum("pieces"), saved = o.GetStr("saved"), code = o.GetStr("code") };
                        // [cx, cy, cz, sx, sy, sz] each
                        foreach (var b in o.GetArr("boxes"))
                            if (b is List<object> v && v.Count == 6 && v.TrueForAll(n => n is double))
                                s.boxes.Add(new Bounds(new Vector3((float)(double)v[0], (float)(double)v[1], (float)(double)v[2]),
                                    new Vector3((float)(double)v[3], (float)(double)v[4], (float)(double)v[5])));
                        if (!string.IsNullOrEmpty(s.name) && !string.IsNullOrEmpty(s.code)) _cache.Add(s);
                    }
                    catch (Exception e)
                    {
                        SlabMoverPlugin.Log.LogWarning($"Skipping {file}: {e.Message}");
                    }
                }
                _cache.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
                return _cache;
            }
        }

        public static SavedSlab Find(string name) => All.Find(s => s.name == name);

        /// <summary>The design's file: its name in letters, digits, space, - and _ only (whatever the platform thinks
        /// a file name may hold), plus a short hash of the real name when anything had to be replaced, so "A/B" and
        /// "A_B" never share a file.</summary>
        private static string FileOf(string name)
        {
            var safe = new System.Text.StringBuilder();
            foreach (char c in name)
                safe.Append(c < 128 && (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_') ? c : '_');
            string file = safe.ToString().Trim();
            if (file != name || file.Length == 0)
            {
                uint h = 2166136261;
                foreach (char c in name) h = (h ^ c) * 16777619;
                file = $"{file} {h:x8}";
            }
            return Path.Combine(Folder, file + ".json");
        }

        /// <summary>Saves (or replaces) a design under its name.</summary>
        public static void Save(string name, byte[] packed, int pieces, List<Bounds> boxes)
        {
            var entry = new SavedSlab { name = name, pieces = pieces, saved = DateTime.Now.ToString("s"), code = Convert.ToBase64String(packed), boxes = boxes };
            string R(float f) => Json.Num(Math.Round(f, 3));
            var boxJson = new List<string>();
            foreach (var b in boxes)
                boxJson.Add(Json.Arr(new[] { R(b.center.x), R(b.center.y), R(b.center.z), R(b.size.x), R(b.size.y), R(b.size.z) }));
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FileOf(name), Json.Obj(("name", Json.Str(entry.name)), ("pieces", Json.Num(entry.pieces)),
                    ("saved", Json.Str(entry.saved)), ("code", Json.Str(entry.code)), ("boxes", Json.Arr(boxJson))) + "\n");
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogError($"Could not save {name} to the library: {e.Message}");
                return;
            }
            All.RemoveAll(s => s.name == name);
            All.Add(entry);
            All.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
        }

        public static void Remove(string name)
        {
            try
            {
                if (File.Exists(FileOf(name))) File.Delete(FileOf(name));
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogError($"Could not remove {name} from the library: {e.Message}");
            }
            All.RemoveAll(s => s.name == name);
        }
    }
}
