// Reading the board's pieces as they stand: each tile and prop with what the game needs to delete it alone (asset,
// rotation, bounds, history, zone, owner) and what a slab needs to place it again (its placeable data).
//
// A zone keeps its settled pieces in InactiveSet (owner: nobody) and recent ones per client (ClientZoneData, owner:
// that client), as Zone.VisitAllPresentedAssetsInBounds walks them: layouts in order, each followed by AssetCount
// placeables. Disabled layouts and placeables (deleted, awaiting the host) are skipped.

using System.Collections.Generic;
using System.Reflection;
using Bounce.TaleSpire.AssetManagement;
using DataModel;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace SlabMover
{
    public struct LivePiece
    {
        public PlaceableLayout Layout;
        public Placeable Placeable;
        public Zone Zone;
        public Client Owner;
        public string Key;

        public PlaceableKind Kind => Layout.Kind;
        public Bounds Bounds => Placeable.SelectionBounds;
    }

    public static class Pieces
    {
        private static readonly FieldInfo ZonesField = typeof(Board).GetField("_zones", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo PerClientField = typeof(Zone).GetField("_perClientZoneAssetData", BindingFlags.NonPublic | BindingFlags.Instance);

        public static bool Ready => ZonesField != null && PerClientField != null;

        public static PieceKey KeyOf(in PlaceableLayout layout, in Placeable placeable)
        {
            int3 o = (int3)math.round(placeable.WorldOrigin * 100f);
            return new PieceKey { a = layout.ObjectId.ToString(), x = o.x, y = o.y, z = o.z, r = placeable.PackedRotationAndSpareBits.AsByte };
        }

        /// <summary>Every live piece intersecting the bounds (or every piece on the board, if none given).</summary>
        public static List<LivePiece> In(Board board, Bounds? within)
        {
            var found = new List<LivePiece>();
            if (board == null || !Ready) return found;
            var zones = (Zones)ZonesField.GetValue(board);
            if (zones == null) return found;
            var codes = zones.ZoneCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (!zones.TryGetValue(codes[i], out Zone zone)) continue;
                if (within.HasValue && !zone.Bounds.Intersects(within.Value)) continue;
                var inactive = zone.InactiveSet;
                if (inactive != null && inactive.Layouts.IsCreated)
                    Walk(found, zone, inactive.Layouts.AsArray(), inactive.Placeables.ActiveAsArray(), Client.Null, within);
                if (!(PerClientField.GetValue(zone) is ClientZoneData[] perClient)) continue;
                foreach (var data in perClient)
                {
                    if (data == null || !data.ActiveLayouts.IsCreated) continue;
                    Walk(found, zone, data.ActiveLayouts.AsArray(), data.Placeables.ActiveAsArray(), data.Client, within);
                }
            }
            return found;
        }

        private static void Walk(List<LivePiece> found, Zone zone, NativeArray<PlaceableLayout> layouts, NativeArray<Placeable> placeables,
            Client owner, Bounds? within)
        {
            int n = 0;
            for (int i = 0; i < layouts.Length; i++)
            {
                PlaceableLayout layout = layouts[i];
                for (int j = 0; j < layout.AssetCount; j++, n++)
                {
                    if (n >= placeables.Length) return;
                    if (layout.IsDisabled) continue;
                    Placeable p = placeables[n];
                    if (p.DisabledBy.IsSet) continue;
                    if (within.HasValue && !p.SelectionBounds.Intersects(within.Value)) continue;
                    found.Add(new LivePiece { Layout = layout, Placeable = p, Zone = zone, Owner = owner, Key = KeyOf(in layout, in p).Key });
                }
            }
        }

        /// <summary>The ship's pieces as they stand now, and how many of its index entries are missing.</summary>
        public static List<LivePiece> Resolve(Board board, Ship ship, out int missing)
        {
            var want = new HashSet<string>();
            int3 lo = new int3(int.MaxValue), hi = new int3(int.MinValue);
            foreach (var k in ship.pieces)
            {
                want.Add(k.Key);
                lo = math.min(lo, new int3(k.x, k.y, k.z));
                hi = math.max(hi, new int3(k.x, k.y, k.z));
            }
            var result = new List<LivePiece>();
            missing = want.Count;
            if (want.Count == 0) return result;
            // a piece's bounds reach some way from its origin; search generously round the origins
            var search = new Bounds();
            search.SetMinMax((float3)lo / 100f - 8f, (float3)hi / 100f + 8f);
            var seen = new HashSet<string>();
            foreach (var p in In(board, search))
                if (want.Contains(p.Key) && seen.Add(p.Key)) result.Add(p);
            missing = want.Count - result.Count;
            return result;
        }

        public static Bounds BoxOf(List<LivePiece> pieces)
        {
            var box = pieces[0].Bounds;
            foreach (var p in pieces) box.Encapsulate(p.Bounds);
            return box;
        }
    }
}
