# Slab Mover

A BepInEx plugin for TaleSpire: named slabs, such as airships, that the GM can select, move, copy and delete as one
thing. The minis aboard come along and keep their places.

TaleSpire's own selection is a box, and its cut, copy and delete take everything touching that box. Slab Mover keeps
its own selection: exactly the pieces in a ship's index, lit with the game's highlight. A move goes out as operations
every client already understands: the ship's pieces built into a slab, the game's paste, and deletes of exactly the
old pieces. Players need nothing installed.

## Install

With r2modman (or another Thunderstore mod manager): install **SlabMover**. BepInExPack for TaleSpire is installed
with it. Start TaleSpire with **Start modded**. The plugin installs its side panel, the **Slab Mover** symbiote, in
TaleSpire's `Symbiotes` folder when the game starts (and updates it with the plugin), so there is nothing else to
install. Open it from the Symbiotes panel.

By hand: install BepInExPack for TaleSpire, put `SlabMover.dll` and the `symbiote` folder in
`BepInEx/plugins/SlabMover/`, and start the game once.

Only the GM needs it.

## Use (GM, in GM mode)

The controls are in the **Slab Mover** symbiote (side panel). The plugin does the work; the panel talks to it on
127.0.0.1 (port 47914, with a token the plugin writes into the symbiote's `connection.js` at startup).

- **New ship**: type a name, then either draw a box round the ship with the game's selection tool and click
  *From the box selection*, or click *Name the next paste* and paste the ship's slab.
- **Library**: every ship you name is also saved, as its design, to a library shared by all boards and campaigns
  (`BepInEx/config/SlabMover/library/<name>.json`, whose `code` is an ordinary slab code). Click a library entry
  to place it on the current board; it arrives named and indexed. *Save to library* updates a ship's design from
  its pieces as they are now (Add box / Remove box do that too). Renaming a ship renames its design.
- **Select**: click the ship's name. Its pieces light up.
- **Move** (or Ctrl+X): the ship rides the cursor at its own height. The game's build plane is set to the ship's
  keel for the move, so raising or lowering the build plane lifts or lowers it, and your build plane is put back
  afterwards. Click to drop it. Minis standing on its pieces, or flying up to 4 tiles above them, are carried along.
  A spot where the ship would sink into other pieces is refused: the ghost and the pieces it would hit are outlined
  in red and a click does nothing, so you can try another spot. (Touching is fine: a hull against a dock.) The same
  goes for nudges and steering, and for placing from the library (a design saved by an older version gets the check
  after it has been placed once).
- **Copy** (or Ctrl+C): places a copy as a new ship, without minis.
- **Delete** (click twice, or the Delete key).
- **Nudge**: the arrow pad moves the selected ship a tile; Up and Down move it half a tile. Hold a button to keep
  going. Numpad nudges exist but are off by default (`NumpadNudges`), because TaleSpire's camera uses those keys.
- **Steer** (panel button, or Ctrl+Shift+S): WASD moves the selected ship a step at a time, relative to the camera
  (W is away from you), and PageUp/PageDown raise and lower it. Holding a key keeps it going, one step each time the
  last has landed. Meanwhile the camera's keyboard move and height keys are switched off (Q/E still turn it, and the
  mouse works as usual). Escape or the button stops steering.
- **Turn measuring**: give the ship a speed (in the campaign's distance unit). The panel shows how far its centre has
  moved since *New turn*, as a straight line and as the path taken, and a line with the distance is drawn on the board
  from the turn's start (for the GM). Over its speed, both go red.
- **Undo move**: takes the last straight move back. Ctrl+Z stays the game's own undo.
- **Add box / Remove box**: adds or removes the pieces in the game's box selection.
- **Let go** (or Escape) ends the selection.

The ships on a board are kept in `BepInEx/config/SlabMover/<campaign>.<board>.json`. A piece is known by asset,
position and rotation, because TaleSpire gives placed pieces no lasting id. After each move the ship is re-indexed
from what landed.

Config (`BepInEx/config/org.chibi.slabmover.cfg`): `MiniDelaySeconds` (0.75), `NudgeTiles` (1), `NudgeRiseTiles`
(0.5), `NumpadNudges` (off), `Port` (47914), and `Token`.

A `Symbiotes/SlabMover` folder that is a link (a checkout of this repo linked in while working on the panel) is left
alone: the plugin only writes `connection.js` into it.

## Limits

- One slab is at most 30 KB compressed, which is roughly 3,500 pieces. A bigger ship has to be split into two ships.
- If the ship's box holds nothing but the ship, the old pieces go in one box delete. Otherwise (for example when
  docked beside a tower) the ship is split into smaller boxes that hold only its own pieces, and only the few pieces
  right where it overlaps something are deleted one at a time. Each delete is its own undo step, so the game's Ctrl+Z
  may need several presses to undo such a move; Undo move does it in one.
- A ship can't be put where it would sink into other pieces (see Move), and a design saved by a version before 0.4.0
  is only checked from its second placement on.
- Undo move only works for straight moves. A turned ship has to be placed back by hand.
- Only the loaded part of the board can be moved.

## Build

`cd src && dotnet build -c Release`, then copy `bin/Release/net472/SlabMover.dll` to `BepInEx/plugins/SlabMover/`
in the r2modman profile. It builds against the game's own libraries (`TaleSpire_Data/Managed`) and BepInEx from the
profile, found in Steam's and r2modman's default places; if yours are elsewhere, copy `src/local.props.example` to
`src/local.props` and edit it (or pass `-p:TaleSpire=... -p:Profile=...`). `python3 package.py` builds the
Thunderstore zip.

Release notes are in `CHANGELOG.md`. Released under the MIT license; see `LICENSE`.
