# Slab Mover

A BepInEx plugin for TaleSpire: named slabs, such as airships, that the GM can select, move, copy and delete as one
thing. The minis aboard come along and keep their places.

TaleSpire's own selection is a box, and its cut, copy and delete take everything touching that box. Slab Mover keeps
its own selection: exactly the pieces in a ship's index, lit with the game's highlight. A move goes out as operations
every client already understands: the ship's pieces built into a slab, the game's paste, and deletes of exactly the
old pieces. Players need nothing installed.

## Use (GM, in GM mode)

Ctrl+Shift+M opens the window.

- **New ship**: type a name, then either draw a box around the ship with the game's selection tool and click
  *From the box selection*, or click *Name the next paste* and paste the ship's slab.
- **Select**: click the ship's name. Its pieces light up.
- **Move**: Ctrl+X, or *Move*. The ship rides on the cursor like a pasted slab (turn it as you would a slab).
  Click to drop it. Minis standing on its pieces, or flying up to 4 tiles above them, are carried along.
- **Copy**: Ctrl+C, or *Copy*. Places a copy as a new ship, without minis.
- **Delete**: the Delete key, or *Delete*.
- **Nudge**: the numpad moves the selected ship. 8/2/4/6 go north/south/west/east, 9/3 go up/down. The window's
  N/S/W/E/Up/Down buttons do the same.
- **Undo move**: takes the last straight move back. Ctrl+Z stays the game's own undo.
- **Add box / Remove box**: adds or removes the pieces in the game's box selection, for pieces added to or taken
  off the ship by hand.
- Escape lets go of the selection.

The index is kept per board in `BepInEx/config/SlabMover/<campaign>.<board>.json`. A piece is known by asset,
position and rotation, because TaleSpire gives placed pieces no lasting id. After each move the ship is re-indexed
from what landed.

Config (`BepInEx/config/org.chibi.slabmover.cfg`): the window key, `MiniDelaySeconds` (how long after landing the
minis are dropped, 0.75), `NudgeTiles` (1), and `NudgeRiseTiles` (0.5).

## Limits

- One slab is at most 30 KB compressed, which is roughly 3,500 pieces. A bigger ship has to be split into two ships.
- If the ship's box holds nothing but the ship, the old pieces go in one box delete. Otherwise (for example when
  docked beside a tower) they go one delete per piece. That is one message and one undo step each, so the game's
  Ctrl+Z cannot undo such a move in one press.
- Undo move only works for straight moves. A turned ship has to be placed back by hand.
- Only the loaded part of the board can be moved.

## Build

`cd src && dotnet build -c Release`, then copy `bin/Release/net472/SlabMover.dll` to `BepInEx/plugins/SlabMover/`
in the r2modman profile. It builds against the game's own libraries (`TaleSpire_Data/Managed`). The paths are in
`src/SlabMover.csproj`.

## Status

0.1.0: first build, not yet tried in game.
