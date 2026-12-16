// Moving, copying and deleting exactly a ship's pieces, with the minis aboard.
//
// The game's own cut/copy/delete only take a box (and every client applies them to whatever touches it), so the
// ship's pieces travel by ops every client already understands:
//  - copy: the plugin builds the slab itself from the live pieces, with the game's own serializers
//    (Copied.SerializeAndAppendHeader, PlaceableDataExtractedForCopy, PlaceableCopyDataV2), and pushes it to the
//    game's clipboard as a pasted slab code would be (Board.PushDataToTsClipboard: limit 30 KB compressed);
//  - placing: the game's slab tool (ghost on the cursor, R/arrows to turn) or, for nudges, Board.PasteCopied
//    straight away. Every piece lands at pasteOrigin + rotate(angle) * (local - slabOrigin) (PasteCopiedJob);
//  - deleting: one box delete when the ship's box holds nothing but the ship, else one DeleteSingleAsset per piece
//    (as PlaceableHandle.RequestDelete does). Deletes are queued before the paste, so they never reach the new ship.
// Minis standing on (or flying just above) the ship's pieces are dropped at the same transform, after the paste.
// Afterwards the ship is re-indexed from what is actually there.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Bounce.Mathematics;
using Bounce.TaleSpire.AssetManagement;
using Bounce.Unmanaged;
using DataModel;
using HarmonyLib;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace SlabMover
{
    public static class Mover
    {
        // a mini counts as aboard when its feet are this close to the top of a ship piece under it (flying: this high)
        private const float StandBelow = 0.35f, StandAbove = 0.6f, FlyAbove = 4f;

        private class Pending
        {
            public Ship Ship;          // the ship moved, or null when pasting something new to index
            public string NewName;     // copy / index-next-paste: the name for what lands
            public bool Move;
            public List<LivePiece> Pieces = new List<LivePiece>();
            public float3 Base;
            public int CopiedId;
        }

        private static Pending _pending;
        private static string _indexNextPaste;
        private static NativeList<byte> _lastPacked;

        public static bool Busy { get; private set; }
        public static string IndexNextPasteName => _indexNextPaste;

        // the last move, for Undo: only straight moves can be taken back exactly
        public static string LastShip;
        public static float3 LastShift;
        public static bool LastTurned;

        private static readonly FieldInfo CreatureDataField = typeof(CreatureBoardAsset).GetField("_mostRecentCreatureData", BindingFlags.NonPublic | BindingFlags.Instance);

        // ---- starting things ----

        /// <summary>Puts the ship on the cursor in the game's slab tool; the click that places it moves (or copies) it.</summary>
        public static void BeginPlace(Ship ship, bool move)
        {
            Board board = BoardSessionManager.Board;
            if (!Prepare(board, ship, move, out var pending, out var copied)) return;
            _pending = pending;
            SlabBuilderBoardTool.SpawnSlab(Slab.Spawn(copied));
            SlabMoverPlugin.Say(move ? $"Click where {ship.name} goes (it moves with everyone aboard)." : $"Click where the copy of {ship.name} goes.");
        }

        /// <summary>Moves the ship by whole steps without the slab tool: a nudge.</summary>
        public static IEnumerator Shift(Ship ship, float3 shift)
        {
            Board board = BoardSessionManager.Board;
            if (!Prepare(board, ship, true, out var pending, out var copied)) yield break;
            Busy = true;
            float waited = 0;
            while (!copied.IsCommitted && waited < 10f)
            {
                waited += Time.unscaledDeltaTime;
                yield return null;
            }
            if (!copied.IsCommitted)
            {
                Busy = false;
                SlabMoverPlugin.Say("The game did not take the ship's slab (no answer from the host).");
                yield break;
            }
            _pending = pending;
            float3 slabOrigin = copied.RoughBoundsInfo.Origin;
            // straight shift: pasteOrigin - slabOrigin = base + shift, so every piece lands at its origin + shift
            board.PasteCopied(pending.Base + slabOrigin + shift, 0);
            if (_pending == pending)
            {
                // the paste hook did not take it (something else on the game's clipboard): nothing moved
                _pending = null;
                Busy = false;
                SlabMoverPlugin.Say("The move did not go through; try again.");
            }
        }

        public static void IndexNextPaste(string name)
        {
            _indexNextPaste = ShipIndex.FreeName(name);
            SlabMoverPlugin.Say($"The next slab you paste becomes \"{_indexNextPaste}\".");
        }

        public static void Delete(Ship ship)
        {
            Board board = BoardSessionManager.Board;
            var pieces = Pieces.Resolve(board, ship, out int missing);
            if (pieces.Count == 0)
            {
                SlabMoverPlugin.Say($"None of {ship.name}'s pieces are here (is that part of the board loaded?).");
                return;
            }
            bool box = DeletePieces(board, pieces);
            ShipIndex.Current.ships.Remove(ship);
            ShipIndex.Save();
            SlabMoverPlugin.Say($"Deleted {ship.name}: {pieces.Count} pieces" + (box ? " (one box delete)." : " (piece by piece)."));
        }

        private static bool Prepare(Board board, Ship ship, bool move, out Pending pending, out Copied copied)
        {
            pending = null;
            copied = null;
            if (board == null || !LocalClient.IsInGmMode)
            {
                SlabMoverPlugin.Say("Only the GM, in GM mode, can move slabs.");
                return false;
            }
            if (Busy)
            {
                SlabMoverPlugin.Say("Still finishing the last move.");
                return false;
            }
            var pieces = Pieces.Resolve(board, ship, out int missing);
            if (pieces.Count == 0)
            {
                SlabMoverPlugin.Say($"None of {ship.name}'s pieces are here (is that part of the board loaded?).");
                return false;
            }
            if (missing > 0) SlabMoverPlugin.Log.LogInfo($"{ship.name}: {missing} indexed pieces are gone; moving the {pieces.Count} still there.");
            if (!TryBuildCopied(board, pieces, out copied, out float3 basePos, out string error))
            {
                SlabMoverPlugin.Say(error);
                return false;
            }
            pending = new Pending
            {
                Ship = move ? ship : null, NewName = move ? null : ShipIndex.FreeName(ship.name + " copy"), Move = move,
                Pieces = pieces, Base = basePos, CopiedId = copied.Id,
            };
            return true;
        }

        // ---- the slab ----

        private static bool TryBuildCopied(Board board, List<LivePiece> pieces, out Copied copied, out float3 basePos, out string error)
        {
            copied = null;
            error = null;
            basePos = new float3(float.MaxValue);
            var groups = new Dictionary<string, List<LivePiece>>();
            foreach (var p in pieces)
            {
                basePos = math.min(basePos, p.Placeable.WorldOrigin);
                string id = p.Layout.ObjectId.ToString();
                if (!groups.TryGetValue(id, out var list)) groups[id] = list = new List<LivePiece>();
                list.Add(p);
            }
            var raw = new NativeList<byte>(64 + groups.Count * 20 + pieces.Count * 8, Allocator.Temp);
            try
            {
                Copied.SerializeAndAppendHeader(raw);
                NativeHelpers.SerializeUnmanagedAndAppend(raw, (ushort)groups.Count);
                NativeHelpers.SerializeUnmanagedAndAppend(raw, (ushort)0); // no creatures in the slab: minis go separately
                foreach (var g in groups.Values)
                    NativeHelpers.SerializeUnmanagedAndAppend(raw, new Copied.Layout(g[0].Layout.ObjectId, (ushort)g.Count));
                foreach (var g in groups.Values)
                foreach (var p in g)
                {
                    PlaceableDataExtractedForCopy wip;
                    if (p.Kind == PlaceableKind.Tile) PlaceableDataExtractedForCopy.FromTile(in p.Placeable, out wip);
                    else PlaceableDataExtractedForCopy.FromProp(in p.Placeable, out wip);
                    NativeHelpers.SerializeUnmanagedAndAppend(raw, PlaceableCopyDataV2.Create(in wip, basePos));
                }
                NativeHelpers.SerializeUnmanagedAndAppend(raw, (ushort)0);

                if (_lastPacked.IsCreated) _lastPacked.Dispose();
                _lastPacked = new NativeList<byte>(raw.Length, Allocator.Persistent);
                SlabData.CompressSlabDataInto(raw.AsArray(), _lastPacked, SlabData.SlabCompressApproach.GZip);
                switch (board.PushDataToTsClipboard(_lastPacked.AsArray(), out copied))
                {
                    case PushToTsClipboardResult.Success:
                        return true;
                    case PushToTsClipboardResult.TooLarge:
                        error = $"Too big for one slab ({pieces.Count} pieces, {_lastPacked.Length / 1024} KB; TaleSpire takes 30 KB).";
                        return false;
                    default:
                        error = "TaleSpire would not take the ship's slab.";
                        return false;
                }
            }
            finally
            {
                raw.Dispose();
            }
        }

        // ---- deleting ----

        /// <summary>Deletes exactly these pieces; true if one box delete could do it.</summary>
        private static bool DeletePieces(Board board, List<LivePiece> pieces)
        {
            var mine = new HashSet<string>();
            foreach (var p in pieces) mine.Add(p.Key);
            Bounds box = Pieces.BoxOf(pieces);
            // a hair smaller, so pieces merely touching its faces from outside are not caught
            box.Expand(-0.02f);
            bool clean = true;
            foreach (var other in Pieces.In(board, box))
                if (!mine.Contains(other.Key))
                {
                    clean = false;
                    break;
                }
            if (clean)
            {
                board.DeleteAssetsInSelection(board.MakeSelection(box));
                return true;
            }
            foreach (var p in pieces)
                board.DeleteSingleAsset(p.Layout.ObjectId, p.Placeable.PackedRotationAndSpareBits.ToPackedPlaceableRot(),
                    new Selection(p.Bounds, p.Layout.HistoryIds), p.Zone.Coord, p.Owner);
            return false;
        }

        // ---- the paste ----

        [HarmonyPatch(typeof(Board), nameof(Board.PasteCopied))]
        private static class PastePatch
        {
            private static void Prefix(Board __instance, float3 position, byte angle) => OnPaste(__instance, position, angle);
        }

        private static void OnPaste(Board board, float3 position, byte angle)
        {
            Copied copied = board.GetMostRecentCopied_LocalOnly();
            if (copied == null) return;
            Pending p;
            if (_pending != null && copied.Id == _pending.CopiedId)
            {
                p = _pending;
                _pending = null;
            }
            else if (_indexNextPaste != null)
            {
                p = new Pending { NewName = _indexNextPaste, Base = float3.zero };
                _indexNextPaste = null;
            }
            else return;

            float3 slabOrigin = copied.RoughBoundsInfo.Origin;
            quaternion turn = AssetMath.DecodeAngleToQuaternion(angle);
            float3 Place(float3 world) => position + math.mul(turn, world - p.Base - slabOrigin);

            // where it lands, generously: the slab's own bounds (slab space = world - base) carried over
            Bounds local = copied.RoughBoundsInfo.CombinedBounds;
            Bounds landing = new Bounds((Vector3)Place((float3)local.center + p.Base), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                float3 corner = new float3((i & 1) == 0 ? local.min.x : local.max.x, (i & 2) == 0 ? local.min.y : local.max.y, (i & 4) == 0 ? local.min.z : local.max.z);
                landing.Encapsulate((Vector3)Place(corner + p.Base));
            }
            landing.Expand(2f);
            var before = new HashSet<string>();
            foreach (var piece in Pieces.In(board, landing)) before.Add(piece.Key);

            var riders = new List<(CreatureGuid id, float3 at, float3 euler)>();
            if (p.Move)
            {
                riders = Riders(p.Pieces);
                foreach (var piece in p.Pieces) before.Remove(piece.Key); // gone by the time we look: anything there is new
                bool box = DeletePieces(board, p.Pieces);
                SlabMoverPlugin.Log.LogInfo($"{p.Ship.name}: {p.Pieces.Count} pieces deleted " + (box ? "by box" : "one by one") + $", {riders.Count} minis aboard");
                LastShip = p.Ship.name;
                LastTurned = angle != 0;
                LastShift = Place(p.Pieces[0].Placeable.WorldOrigin) - p.Pieces[0].Placeable.WorldOrigin;
            }
            Busy = true;
            SlabMoverPlugin.Instance.StartCoroutine(AfterPaste(p, Place, angle, landing, before, riders));
        }

        private static IEnumerator AfterPaste(Pending p, Func<float3, float3> place, byte angle, Bounds landing, HashSet<string> before,
            List<(CreatureGuid id, float3 at, float3 euler)> riders)
        {
            // the new pieces must be there before the minis are dropped onto them
            yield return new WaitForSeconds(SlabMoverPlugin.MiniDelay);
            foreach (var (id, at, euler) in riders)
            {
                float3 e = euler + new float3(0f, angle * 15f, 0f);
                CreatureManager.DropAtPosition(id, place(at), quaternion.EulerZXY(math.radians(e)) /* Unity's own order */);
            }
            yield return new WaitForSeconds(0.5f);

            Board board = BoardSessionManager.Board;
            var landed = new List<PieceKey>();
            var seen = new HashSet<string>();
            foreach (var piece in Pieces.In(board, landing))
                if (!before.Contains(piece.Key) && seen.Add(piece.Key))
                    landed.Add(Pieces.KeyOf(in piece.Layout, in piece.Placeable));
            if (p.Move)
            {
                p.Ship.pieces = landed;
                SlabMoverPlugin.Say($"{p.Ship.name} moved: {landed.Count} pieces, {riders.Count} minis aboard.");
            }
            else
            {
                ShipIndex.Current.ships.Add(new Ship { name = p.NewName, pieces = landed });
                SlabMoverPlugin.Say($"\"{p.NewName}\" indexed: {landed.Count} pieces.");
            }
            ShipIndex.Save();
            Busy = false;
        }

        // ---- minis ----

        /// <summary>Minis standing on the pieces (or flying a little above them): id, where its feet are, its turn.</summary>
        private static List<(CreatureGuid, float3, float3)> Riders(List<LivePiece> pieces)
        {
            var tops = new Dictionary<(int, int), List<float>>();
            foreach (var p in pieces)
            {
                Bounds b = p.Bounds;
                for (int x = (int)math.floor(b.min.x - 0.25f); x <= (int)math.floor(b.max.x + 0.25f - 1e-4f); x++)
                for (int z = (int)math.floor(b.min.z - 0.25f); z <= (int)math.floor(b.max.z + 0.25f - 1e-4f); z++)
                {
                    if (!tops.TryGetValue((x, z), out var list)) tops[(x, z)] = list = new List<float>();
                    list.Add(b.max.y);
                }
            }
            var riders = new List<(CreatureGuid, float3, float3)>();
            // walked with its enumerator: BList's indexer wants System.Index, which the game's mscorlib lacks
            foreach (CreatureBoardAsset c in CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets())
            {
                if (c == null) continue;
                float3 at = c.LastPlacedPosition;
                if (!tops.TryGetValue(((int)math.floor(at.x), (int)math.floor(at.z)), out var under)) continue;
                float above = c.Flying ? FlyAbove : StandAbove;
                foreach (float top in under)
                    if (at.y >= top - StandBelow && at.y <= top + above)
                    {
                        riders.Add((c.CreatureId, at, TurnOf(c)));
                        break;
                    }
            }
            return riders;
        }

        private static float3 TurnOf(CreatureBoardAsset c)
        {
            try
            {
                object data = CreatureDataField?.GetValue(c);
                if (data is CreatureDataV4 d) return d.Rotation.ToEulerDegrees();
            }
            catch (Exception e)
            {
                SlabMoverPlugin.Log.LogWarning($"Could not read a mini's turn: {e.Message}");
            }
            return ((Quaternion)c.transform.rotation).eulerAngles;
        }

        // ---- highlight ----

        public static void Highlight(Board board, List<LivePiece> pieces, bool on)
        {
            if (board == null) return;
            ShaderStateArray states = board.BoardPresentation.ShaderStateManager.GetShaderStateArray();
            foreach (var p in pieces)
            {
                ref ShaderState s = ref states.ElementRef(p.Placeable.ShaderStateId);
                if (s.IsHighlighted != on)
                    ShaderState.UpdateAdditiveState(ref s, GlobalShaderData.ShaderTime, ShaderState.AdditiveAnimationKind.Highlight,
                        on ? ShaderState.AdditiveDirection.In : ShaderState.AdditiveDirection.Out);
            }
        }

        public static void Cancel()
        {
            _pending = null;
            _indexNextPaste = null;
        }
    }
}
