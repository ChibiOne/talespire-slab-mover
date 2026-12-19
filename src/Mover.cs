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
            public bool SaveToLibrary; // a newly named paste: its design goes in the library too
            public List<LivePiece> Pieces = new List<LivePiece>();
            public float3 Base;
            public int CopiedId;
            public Footprint Footprint;        // its pieces' boxes in slab space, for the overlap check (null: none)
            public HashSet<string> Ignore;     // a move: the ship's own pieces, deleted as it lands, don't count
            public string LibraryName;         // placed from the library: its design, to give it boxes once it lands
            public int LibraryPieces;
        }

        // the ghost's overlap check (see Clash): where it was last checked, and whether it overlaps there
        private const int MaxShownClashes = 40;
        private static string _ghostAt;
        private static bool _ghostClash, _blocked;
        private static readonly MethodInfo SnapInfo = typeof(Slab).GetMethod("CalculateCommonSnapInfo", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo SlabAngle = typeof(Slab).GetField("_angleI", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo ToolValid = typeof(SlabBuilderBoardTool).GetField("_inValidPosition", BindingFlags.NonPublic | BindingFlags.Instance);

        private static Pending _pending;
        // bumped when the board changes or everything is cancelled: a landing from before then saves nothing
        private static int _generation;
        private const float LandingPoll = 0.1f, LandingTimeout = 3f;
        // deleting a ship that shares its box with other pieces: split into boxes of only its own pieces, each one box
        // delete, down to this many pieces, which go one by one. A thousand single deletes with the paste on their heels
        // made TaleSpire commit out of order and reload the board (seen 2026-12-19), leaving the ship half indexed.
        private const int SingleDeletesFrom = 6, SplitDepth = 12;
        // how long a paste waits for a split delete to be gone from the board before it goes ahead anyway
        private const float DeleteWait = 5f;
        private static bool _replaying;
        private static string _indexNextPaste;

        public static bool Busy { get; private set; }
        public static string IndexNextPasteName => _indexNextPaste;

        // the last move, for Undo: only straight moves can be taken back exactly
        public static string LastShip;
        public static float3 LastShift;
        public static bool LastTurned;

        private static readonly FieldInfo SlabToolInstance = typeof(SlabBuilderBoardTool).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly FieldInfo SlabToolSlab = typeof(SlabBuilderBoardTool).GetField("_slab", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo PlaneEnabled = typeof(BuildPlane).GetField("_isEnabled", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo PlaneHeight = typeof(BuildPlane).GetField("_actualHeight", BindingFlags.NonPublic | BindingFlags.Instance);

        // while a ship rides the cursor: the game's build plane is put at its base, and the GM's own plane put back after
        public static bool Placing { get; private set; }
        private static bool _planeWasOn;
        private static float _planeWasAt;

        // ---- starting things ----

        /// <summary>Puts the ship on the cursor in the game's slab tool; the click that places it moves (or copies) it.</summary>
        public static void BeginPlace(Ship ship, bool move)
        {
            Board board = BoardSessionManager.Board;
            if (!Prepare(board, ship, move, out var pending, out var copied)) return;
            _pending = pending;
            SlabBuilderBoardTool.SpawnSlab(Slab.Spawn(copied));
            // the slab tool lays the ghost on whatever the mouse ray hits (the ground, far below a flying ship) unless
            // the build plane is on and nearer; so the plane goes to the ship's keel, and HoldGhost keeps the ghost on it.
            // Raising or lowering the build plane with the game's own keys then lifts or lowers the ship.
            BuildPlane plane = BoardToolManager.BuildPlane;
            if (!Placing && plane != null)
            {
                _planeWasOn = PlaneEnabled != null && (bool)PlaneEnabled.GetValue(plane);
                _planeWasAt = PlaneHeight != null ? (float)PlaneHeight.GetValue(plane) : 0f;
            }
            if (plane != null)
            {
                plane.EnableBuildPlane(true);
                plane.SetHeight(Pieces.BoxOf(pending.Pieces).min.y);
            }
            Placing = true;
            SlabMoverPlugin.Say(move ? $"Click where {ship.name} goes (it moves with everyone aboard)." : $"Click where the copy of {ship.name} goes.");
        }

        /// <summary>Each frame while placing: the ghost stays on the build plane; when the slab tool is gone, the plane goes back.</summary>
        public static void HoldGhost()
        {
            if (!Placing) return;
            if (!(BoardToolManager.CurrentTool is SlabBuilderBoardTool))
            {
                EndPlacing();
                return;
            }
            if (CameraController.IsPanning || CameraController.IsRotating) return;
            var tool = SlabToolInstance?.GetValue(null);
            if (tool != null && SlabToolSlab?.GetValue(tool) is Slab slab && slab != null)
                slab.Transform.position = MouseManager.CalculateBuildHeightPosition();
        }

        /// <summary>
        /// While a ship's ghost is on the cursor: where the game would paste it now (the slab's own snapped paste
        /// position and turn), and whether it would overlap other pieces there. If it would, the ghost is outlined in
        /// red with the pieces it hits, and the slab tool is told the spot is not valid, so a click does not paste.
        /// </summary>
        public static void CheckGhost()
        {
            Pending p = _pending;
            var tool = BoardToolManager.CurrentTool is SlabBuilderBoardTool ? SlabToolInstance?.GetValue(null) : null;
            Slab slab = tool != null ? SlabToolSlab?.GetValue(tool) as Slab : null;
            Board board = BoardSessionManager.Board;
            Copied copied = board != null ? board.GetMostRecentCopied_LocalOnly() : null;
            if (p == null || p.Footprint == null || slab == null || copied == null || copied.Id != p.CopiedId || SnapInfo == null || SlabAngle == null)
            {
                ClearGhostCheck();
                return;
            }
            var args = new object[3];
            SnapInfo.Invoke(slab, args);
            float3 position = (float3)args[2];
            byte angle = (byte)SlabAngle.GetValue(slab);
            string at = $"{position.x:0.00},{position.y:0.00},{position.z:0.00},{angle}";
            if (at != _ghostAt)
            {
                _ghostAt = at;
                float3 origin = copied.RoughBoundsInfo.Origin;
                var hits = Clash.At(board, p.Footprint, position, angle, origin, p.Ignore, MaxShownClashes);
                bool clash = hits.Count > 0;
                if (clash)
                {
                    var boxes = new List<Bounds> { Clash.ToWorld(p.Footprint.All, position, AssetMath.DecodeAngleToQuaternion(angle), origin) };
                    foreach (var h in hits) boxes.Add(h.Bounds);
                    ClashOutline.Show(boxes);
                }
                else ClashOutline.Hide();
                if (clash && !_ghostClash)
                    SlabMoverPlugin.Say($"That spot overlaps {(hits.Count >= MaxShownClashes ? $"{MaxShownClashes}+" : hits.Count.ToString())} piece(s) (outlined in red): move it and click again.");
                _ghostClash = clash;
            }
            if (_ghostClash) ToolValid?.SetValue(tool, false);
        }

        private static void ClearGhostCheck()
        {
            if (_ghostAt == null && !_ghostClash) return;
            _ghostAt = null;
            _ghostClash = false;
            ClashOutline.Hide();
        }

        /// <summary>Whether a paste of the pending ship at position, turned by angle, would overlap other pieces.</summary>
        private static bool Overlaps(Board board, Pending p, Copied copied, float3 position, byte angle) =>
            p.Footprint != null && Clash.At(board, p.Footprint, position, angle, copied.RoughBoundsInfo.Origin, p.Ignore, 1).Count > 0;

        private static void EndPlacing()
        {
            ClearGhostCheck();
            if (!Placing) return;
            Placing = false;
            BuildPlane plane = BoardToolManager.BuildPlane;
            if (plane == null) return;
            plane.SetHeight(_planeWasAt);
            plane.EnableBuildPlane(_planeWasOn);
            // a ship placed or let go: nothing more should land from this clipboard by accident
            if (_pending != null && !Busy) _pending = null;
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
            _blocked = false;
            float3 slabOrigin = copied.RoughBoundsInfo.Origin;
            // straight shift: pasteOrigin - slabOrigin = base + shift, so every piece lands at its origin + shift
            board.PasteCopied(pending.Base + slabOrigin + shift, 0);
            if (_pending == pending)
            {
                // the paste hook did not take it: it would overlap other pieces, or something else was on the game's
                // clipboard. Nothing moved.
                _pending = null;
                Busy = false;
                SlabMoverPlugin.Say(_blocked ? $"{ship.name} would run into other pieces there; it stays where it is." : "The move did not go through; try again.");
            }
        }

        /// <summary>Arms (or, asked again while armed, disarms) naming the next paste.</summary>
        public static void IndexNextPaste(string name)
        {
            if (_indexNextPaste != null)
            {
                SlabMoverPlugin.Say($"Not naming the next paste after all (\"{_indexNextPaste}\").");
                _indexNextPaste = null;
                return;
            }
            _indexNextPaste = ShipIndex.FreeName(name);
            SlabMoverPlugin.Say($"The next slab you paste becomes \"{_indexNextPaste}\". Click again to cancel.");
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
            int ops = DeletePieces(board, pieces);
            ShipIndex.Current.ships.Remove(ship);
            ShipIndex.Save();
            SlabMoverPlugin.Say($"Deleted {ship.name}: {pieces.Count} pieces" + (ops == 1 ? " (one box delete)." : $" ({ops} deletes)."));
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
            var boxes = new List<Bounds>();
            foreach (var piece in pieces) boxes.Add(new Bounds(piece.Bounds.center - (Vector3)basePos, piece.Bounds.size));
            HashSet<string> own = null;
            if (move)
            {
                own = new HashSet<string>();
                foreach (var piece in pieces) own.Add(piece.Key);
            }
            pending = new Pending
            {
                Ship = move ? ship : null, NewName = move ? null : ShipIndex.FreeName(ship.name + " copy"),
                Pieces = pieces, Base = basePos, CopiedId = copied.Id, Footprint = new Footprint(boxes), Ignore = own,
            };
            return true;
        }

        // ---- the slab ----

        private static bool TryBuildCopied(Board board, List<LivePiece> pieces, out Copied copied, out float3 basePos, out string error)
        {
            copied = null;
            byte[] packed = Pack(pieces, out basePos);
            return Push(board, packed, pieces.Count, out copied, out error);
        }

        /// <summary>The pieces as a compressed slab (what a slab code is, before base64), placed relative to basePos.</summary>
        public static byte[] Pack(List<LivePiece> pieces, out float3 basePos)
        {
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
            var packed = new NativeList<byte>(1024, Allocator.Temp);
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
                SlabData.CompressSlabDataInto(raw.AsArray(), packed, SlabData.SlabCompressApproach.GZip);
                return packed.AsArray().ToArray();
            }
            finally
            {
                raw.Dispose();
                packed.Dispose();
            }
        }

        /// <summary>
        /// A compressed slab onto the game's clipboard as its code, exactly as pasting a slab code puts it there, so the
        /// game reads it into memory of its own. (Handing it our own persistent buffer instead, PushDataToTsClipboard,
        /// left TaleSpire hung on quit after a ship was placed -- seen twice, 2026-12-19.)
        /// </summary>
        private static bool Push(Board board, byte[] packed, int pieces, out Copied copied, out string error)
        {
            copied = null;
            error = null;
            switch (board.PushStringToTsClipboard(Convert.ToBase64String(packed), out copied))
            {
                case PushToTsClipboardResult.Success:
                    return true;
                case PushToTsClipboardResult.TooLarge:
                    error = $"Too big for one slab ({pieces} pieces, {packed.Length / 1024} KB; TaleSpire takes 30 KB).";
                    return false;
                default:
                    error = "TaleSpire would not take the slab.";
                    return false;
            }
        }

        /// <summary>A ship from the library onto the cursor; where it lands becomes a ship of that name on this board.</summary>
        public static void BeginPlaceSaved(SavedSlab saved)
        {
            Board board = BoardSessionManager.Board;
            if (board == null || !LocalClient.IsInGmMode)
            {
                SlabMoverPlugin.Say("Only the GM, in GM mode, can place slabs.");
                return;
            }
            if (Busy)
            {
                SlabMoverPlugin.Say("Still finishing the last move.");
                return;
            }
            byte[] packed;
            try
            {
                packed = Convert.FromBase64String(saved.code);
            }
            catch (FormatException)
            {
                SlabMoverPlugin.Say($"The library copy of {saved.name} is damaged.");
                return;
            }
            if (!Push(board, packed, saved.pieces, out var copied, out string error))
            {
                SlabMoverPlugin.Say(error);
                return;
            }
            // slab space: Base zero, as for any pasted code
            _pending = new Pending
            {
                NewName = ShipIndex.FreeName(saved.name), Base = float3.zero, CopiedId = copied.Id,
                // a design saved before designs kept their pieces' boxes can't be checked; it gets them once it lands
                Footprint = saved.boxes.Count > 0 ? new Footprint(saved.boxes) : null,
                LibraryName = saved.name, LibraryPieces = saved.pieces,
            };
            SlabBuilderBoardTool.SpawnSlab(Slab.Spawn(copied));
            SlabMoverPlugin.Say($"Click where {saved.name} goes.");
        }

        /// <summary>Puts a ship's design in the library (every board, every campaign).</summary>
        public static void SaveDesign(string name, List<LivePiece> pieces)
        {
            byte[] packed = Pack(pieces, out float3 basePos);
            if (packed.Length > 30 * 1024)
            {
                SlabMoverPlugin.Say($"{name} is too big for one slab ({packed.Length / 1024} KB); not saved to the library.");
                return;
            }
            // each piece's box in the slab's own space, for the overlap check when it is placed again
            var boxes = new List<Bounds>();
            foreach (var p in pieces) boxes.Add(new Bounds(p.Bounds.center - (Vector3)basePos, p.Bounds.size));
            Library.Save(name, packed, pieces.Count, boxes);
        }

        // ---- deleting ----

        /// <summary>Deletes exactly these pieces; true if one box delete could do it.</summary>
        /// <summary>
        /// Deletes the pieces in as few operations as it can: one box delete when the ship's box holds nothing else,
        /// else the ship split (longest side, at the middle piece) into boxes that hold only its own pieces, each a box
        /// delete, and one-by-one deletes only for the few pieces where it overlaps something. Returns how many
        /// operations went out (1 = a single box delete).
        /// </summary>
        private static int DeletePieces(Board board, List<LivePiece> pieces)
        {
            var mine = new HashSet<string>();
            foreach (var p in pieces) mine.Add(p.Key);
            return DeleteSplit(board, pieces, mine, 0);
        }

        private static int DeleteSplit(Board board, List<LivePiece> pieces, HashSet<string> mine, int depth)
        {
            if (pieces.Count == 0) return 0;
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
                return 1;
            }
            if (pieces.Count <= SingleDeletesFrom || depth >= SplitDepth)
            {
                foreach (var p in pieces)
                    board.DeleteSingleAsset(p.Layout.ObjectId, p.Placeable.PackedRotationAndSpareBits.ToPackedPlaceableRot(),
                        new Selection(p.Bounds, p.Layout.HistoryIds), p.Zone.Coord, p.Owner);
                return pieces.Count;
            }
            Vector3 size = box.size;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            var sorted = new List<LivePiece>(pieces);
            sorted.Sort((a, b) => a.Bounds.center[axis].CompareTo(b.Bounds.center[axis]));
            int half = sorted.Count / 2;
            return DeleteSplit(board, sorted.GetRange(0, half), mine, depth + 1)
                + DeleteSplit(board, sorted.GetRange(half, sorted.Count - half), mine, depth + 1);
        }

        // ---- the paste ----

        [HarmonyPatch(typeof(Board), nameof(Board.PasteCopied))]
        private static class PastePatch
        {
            // false: the paste is held back until the ship's old pieces are gone, then made again (see OnPaste)
            private static bool Prefix(Board __instance, float3 position, byte angle) => _replaying || OnPaste(__instance, position, angle);
        }

        /// <summary>Whether the game's paste goes ahead now (false: DeferredPaste makes it once the old ship is gone).</summary>
        private static bool OnPaste(Board board, float3 position, byte angle)
        {
            Copied copied = board.GetMostRecentCopied_LocalOnly();
            if (copied == null) return true;
            Pending p;
            if (_pending != null && copied.Id == _pending.CopiedId)
            {
                // a spot that would overlap other pieces is refused: the ghost stays, to be put somewhere else
                if (Overlaps(board, _pending, copied, position, angle))
                {
                    _blocked = true;
                    SlabMoverPlugin.Say("That spot overlaps other pieces (outlined in red): move it and click again.");
                    return false;
                }
                p = _pending;
                _pending = null;
                ClearGhostCheck();
            }
            else if (_indexNextPaste != null)
            {
                p = new Pending { NewName = _indexNextPaste, Base = float3.zero, SaveToLibrary = true };
                _indexNextPaste = null;
            }
            else return true;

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

            var riders = new List<(CreatureBoardAsset mini, float3 at)>();
            int ops = 0;
            if (p.Ship != null)
            {
                riders = Riders(p.Pieces);
                foreach (var piece in p.Pieces) before.Remove(piece.Key); // gone by the time we look: anything there is new
                ops = DeletePieces(board, p.Pieces);
                SlabMoverPlugin.Log.LogInfo($"{p.Ship.name}: {p.Pieces.Count} pieces deleted in {ops} operation(s), {riders.Count} minis aboard");
                LastShip = p.Ship.name;
                LastTurned = angle != 0;
                LastShift = Place(p.Pieces[0].Placeable.WorldOrigin) - p.Pieces[0].Placeable.WorldOrigin;
            }
            Busy = true;
            var after = AfterPaste(p, Place, angle, landing, before, riders);
            // one box delete goes with the paste as it always has; a split delete is left to land first, so the paste's
            // pieces never arrive ahead of the deletes
            if (ops <= 1)
            {
                SlabMoverPlugin.Instance.StartCoroutine(after);
                return true;
            }
            SlabMoverPlugin.Instance.StartCoroutine(DeferredPaste(board, p, position, angle, after));
            return false;
        }

        /// <summary>The paste held back by OnPaste: made once the ship's old pieces are gone (or DeleteWait has passed).</summary>
        private static IEnumerator DeferredPaste(Board board, Pending p, float3 position, byte angle, IEnumerator after)
        {
            int generation = _generation;
            for (float waited = 0; waited < DeleteWait; waited += LandingPoll)
            {
                yield return new WaitForSeconds(LandingPoll);
                if (generation != _generation || BoardSessionManager.Board != board || !BoardSessionManager.InBoard)
                {
                    Busy = false;
                    yield break;
                }
                var left = new HashSet<string>();
                foreach (var piece in p.Pieces) left.Add(piece.Key);
                bool gone = true;
                foreach (var piece in Pieces.In(board, Pieces.BoxOf(p.Pieces)))
                    if (left.Contains(piece.Key))
                    {
                        gone = false;
                        break;
                    }
                if (gone) break;
            }
            _replaying = true;
            try
            {
                board.PasteCopied(position, angle);
            }
            finally
            {
                _replaying = false;
            }
            yield return after;
        }

        private static IEnumerator AfterPaste(Pending p, Func<float3, float3> place, byte angle, Bounds landing, HashSet<string> before,
            List<(CreatureBoardAsset mini, float3 at)> riders)
        {
            int generation = _generation;
            try
            {
                // one ship, one landing: close the slab tool (a frame on, once its click has finished with the slab)
                yield return null;
                if (p.CopiedId != 0 && BoardToolManager.CurrentTool is SlabBuilderBoardTool tool) tool.Back();

                // wait for the pieces to land rather than a fixed time: a move knows how many to expect; anything else
                // waits until the count stops changing. Every check is cheap next to the paste itself.
                Board board = BoardSessionManager.Board;
                var landedPieces = new List<LivePiece>();
                int expect = p.Ship != null ? p.Pieces.Count : -1, lastCount = -1;
                for (float waited = 0; waited < LandingTimeout; waited += LandingPoll)
                {
                    yield return new WaitForSeconds(LandingPoll);
                    if (generation != _generation) yield break; // the board changed under us: nothing of this belongs there
                    if (BoardSessionManager.Board != board || !BoardSessionManager.InBoard)
                    {
                        // the board reloaded mid-move (TaleSpire resyncs it when its operations go out of order): what
                        // landed can't be told from what was there, so the ship's index is left as it was
                        SlabMoverPlugin.Say($"The board reloaded during the move; {p.Ship?.name ?? p.NewName}'s list was not changed. Check it and move it again.");
                        yield break;
                    }
                    landedPieces = Landed(board, landing, before);
                    if (expect >= 0 ? landedPieces.Count >= expect : landedPieces.Count > 0 && landedPieces.Count == lastCount) break;
                    lastCount = landedPieces.Count;
                }

                // the game's own drop, as when a mini is put down by hand: it slides there on every screen and its saved
                // place follows (CreatureManager.DropAtPosition alone only moved the saved place, so minis lagged and drifted)
                if (riders.Count > 0)
                {
                    yield return new WaitForSeconds(SlabMoverPlugin.MiniDelay);
                    if (generation != _generation) yield break;
                    foreach (var (mini, at) in riders)
                    {
                        if (mini == null) continue;
                        // the ship turned by angle × 15° about the vertical (AssetMath.DecodeAngleToQuaternion): so does the mini
                        if (angle != 0) mini.Rotator.Rotate(Vector3.up, angle * 15f, Space.World);
                        Vector3 to = (Vector3)place(at);
                        mini.Drop(to, to.y);
                    }
                }

                var landed = new List<PieceKey>();
                foreach (var piece in landedPieces) landed.Add(Pieces.KeyOf(in piece.Layout, in piece.Placeable));
                if (p.SaveToLibrary && landedPieces.Count > 0) SaveDesign(p.NewName, landedPieces);
                // a library design from before boxes were kept: what landed whole is the design, now with its boxes
                if (p.LibraryName != null && p.Footprint == null && landedPieces.Count == p.LibraryPieces)
                    SaveDesign(p.LibraryName, landedPieces);
                if (p.Ship != null)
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
            }
            finally
            {
                // whatever went wrong above, the next move must not find the plugin still "busy" for ever
                Busy = false;
            }
        }

        /// <summary>The pieces in the landing box that were not there before the paste (once each).</summary>
        private static List<LivePiece> Landed(Board board, Bounds landing, HashSet<string> before)
        {
            var found = new List<LivePiece>();
            var seen = new HashSet<string>();
            foreach (var piece in Pieces.In(board, landing))
                if (!before.Contains(piece.Key) && seen.Add(piece.Key)) found.Add(piece);
            return found;
        }

        // ---- minis ----

        /// <summary>Minis standing on the pieces (or flying a little above them), with where their feet are.</summary>
        private static List<(CreatureBoardAsset, float3)> Riders(List<LivePiece> pieces)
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
            var riders = new List<(CreatureBoardAsset, float3)>();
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
                        riders.Add((c, at));
                        break;
                    }
            }
            return riders;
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
            EndPlacing();
            ClearGhostCheck();
            _generation++;
            _pending = null;
            _indexNextPaste = null;
            Busy = false;
        }
    }
}
