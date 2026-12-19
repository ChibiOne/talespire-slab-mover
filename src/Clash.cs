// Where a ship would overlap what is already on the board, before it is pasted: each of its pieces' boxes, in the slab's
// own space, carried to where the paste would put them (the paste position and turn the game's slab tool would use),
// against the pieces standing there. A ship whose pieces would sink into other pieces is refused (the user asked for it,
// 2026-12-19: a move onto other pieces had reloaded the board), and shown in red: an outline round the ghost and round
// the pieces it would hit. The game's ghost itself can't be tinted (it is drawn by a batch renderer with the slab's own
// materials), so the outline is drawn the way Paste Placer draws its boxes.

using System.Collections.Generic;
using DataModel;
using Unity.Mathematics;
using UnityEngine;

namespace SlabMover
{
    /// <summary>A ship's pieces as boxes in its slab's own space (a piece's world box less the slab's base).</summary>
    public class Footprint
    {
        // two boxes that only touch, or overlap by less than this (in tiles, each side), are not a clash: a ship resting
        // on a dock, a hull against a wall
        public const float Margin = 0.1f;

        public readonly List<Bounds> Boxes = new List<Bounds>();
        public Bounds All;
        private readonly Dictionary<int3, List<int>> _cells = new Dictionary<int3, List<int>>();

        public Footprint(IEnumerable<Bounds> boxes)
        {
            bool first = true;
            foreach (var b in boxes)
            {
                int i = Boxes.Count;
                Boxes.Add(b);
                if (first) All = b; else All.Encapsulate(b);
                first = false;
                foreach (var cell in Cells(Shrunk(b))) Add(cell, i);
            }
        }

        public bool IsEmpty => Boxes.Count == 0;

        private void Add(int3 cell, int i)
        {
            if (!_cells.TryGetValue(cell, out var list)) _cells[cell] = list = new List<int>();
            list.Add(i);
        }

        public static Bounds Shrunk(Bounds b)
        {
            b.Expand(-2f * Margin);
            if (b.size.x < 0 || b.size.y < 0 || b.size.z < 0) b.size = Vector3.Max(b.size, Vector3.zero);
            return b;
        }

        private static IEnumerable<int3> Cells(Bounds b)
        {
            int3 lo = (int3)math.floor((float3)b.min), hi = (int3)math.floor((float3)b.max);
            for (int x = lo.x; x <= hi.x; x++)
            for (int y = lo.y; y <= hi.y; y++)
            for (int z = lo.z; z <= hi.z; z++)
                yield return new int3(x, y, z);
        }

        /// <summary>Whether a box (in the slab's own space) overlaps any of the ship's boxes by more than the margin.</summary>
        public bool Hits(Bounds local)
        {
            Bounds a = Shrunk(local);
            if (a.size == Vector3.zero) return false;
            foreach (var cell in Cells(a))
            {
                if (!_cells.TryGetValue(cell, out var list)) continue;
                foreach (int i in list)
                    if (Shrunk(Boxes[i]).Intersects(a)) return true;
            }
            return false;
        }
    }

    public static class Clash
    {
        /// <summary>A box carried by the paste: slab space to the world (position + turn·(p − slabOrigin)), as an AABB.</summary>
        public static Bounds ToWorld(Bounds local, float3 position, quaternion turn, float3 slabOrigin) =>
            Transform(local, p => position + math.mul(turn, p - slabOrigin));

        /// <summary>A world box back into the slab's space for that paste, as an AABB.</summary>
        public static Bounds ToLocal(Bounds world, float3 position, quaternion turn, float3 slabOrigin)
        {
            quaternion back = math.inverse(turn);
            return Transform(world, p => math.mul(back, p - position) + slabOrigin);
        }

        private static Bounds Transform(Bounds b, System.Func<float3, float3> f)
        {
            var o = new Bounds((Vector3)f(b.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                var c = new float3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                o.Encapsulate((Vector3)f(c));
            }
            return o;
        }

        /// <summary>
        /// The board's pieces the ship would overlap if pasted at position, turned by angle (15° steps): at most `most`
        /// of them. Pieces whose keys are in `ignore` (the ship's own, about to be deleted for a move) don't count.
        /// </summary>
        public static List<LivePiece> At(Board board, Footprint fp, float3 position, byte angle, float3 slabOrigin,
            HashSet<string> ignore, int most)
        {
            var hits = new List<LivePiece>();
            if (board == null || fp == null || fp.IsEmpty) return hits;
            quaternion turn = AssetMath.DecodeAngleToQuaternion(angle);
            Bounds area = ToWorld(fp.All, position, turn, slabOrigin);
            foreach (var piece in Pieces.In(board, area))
            {
                if (ignore != null && ignore.Contains(piece.Key)) continue;
                if (!fp.Hits(ToLocal(piece.Bounds, position, turn, slabOrigin))) continue;
                hits.Add(piece);
                if (hits.Count >= most) break;
            }
            return hits;
        }
    }

    /// <summary>Red wire boxes: round the ghost, and round the pieces it would hit.</summary>
    public static class ClashOutline
    {
        private const float Width = 0.08f;
        private static readonly Color Red = new Color(0.95f, 0.15f, 0.12f, 1f);
        private static readonly List<LineRenderer> Lines = new List<LineRenderer>();
        private static Material _material;

        public static void Show(List<Bounds> boxes)
        {
            _material ??= new Material(Shader.Find("Hidden/Internal-Colored"));
            while (Lines.Count < boxes.Count)
            {
                var go = new GameObject("SlabMoverClash");
                Object.DontDestroyOnLoad(go);
                var line = go.AddComponent<LineRenderer>();
                line.useWorldSpace = true;
                line.positionCount = 16;
                line.startWidth = line.endWidth = Width;
                line.material = _material;
                line.startColor = line.endColor = Red;
                Lines.Add(line);
            }
            for (int i = 0; i < Lines.Count; i++)
            {
                if (i >= boxes.Count)
                {
                    Lines[i].enabled = false;
                    continue;
                }
                Vector3 a = boxes[i].min, c = boxes[i].max;
                Vector3 P(float x, float y, float z) => new Vector3(x, y, z);
                Lines[i].SetPositions(new[]
                {
                    P(a.x, a.y, a.z), P(c.x, a.y, a.z), P(c.x, a.y, c.z), P(a.x, a.y, c.z), P(a.x, a.y, a.z), // bottom
                    P(a.x, c.y, a.z), P(c.x, c.y, a.z), P(c.x, c.y, c.z), P(a.x, c.y, c.z), P(a.x, c.y, a.z), // top
                    P(c.x, c.y, a.z), P(c.x, a.y, a.z), P(c.x, a.y, c.z), P(c.x, c.y, c.z), P(a.x, c.y, c.z), P(a.x, a.y, c.z),
                });
                Lines[i].enabled = true;
            }
        }

        public static void Hide()
        {
            foreach (var l in Lines)
                if (l != null) l.enabled = false;
        }
    }
}
