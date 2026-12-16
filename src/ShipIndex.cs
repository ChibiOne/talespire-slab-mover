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
                if (File.Exists(_file)) Current = JsonUtility.FromJson<BoardIndex>(File.ReadAllText(_file)) ?? new BoardIndex();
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
                File.WriteAllText(tmp, JsonUtility.ToJson(Current, true));
                if (File.Exists(_file)) File.Delete(_file);
                File.Move(tmp, _file);
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogError($"Could not write {_file}: {e.Message}");
            }
        }

        public static Ship Find(string name) => Current.ships.Find(s => s.name == name);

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
