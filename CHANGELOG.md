# Changelog

## 0.4.1

- README: the limits describe how a move beside other pieces clears its old place now (split box deletes, a few
  single deletes where it overlaps), and the overlap check for older library designs. No change to the plugin.

## 0.4.0

- The plugin installs its side panel (the Slab Mover symbiote) in TaleSpire's `Symbiotes` folder when the game
  starts, and keeps it matching the plugin, so a mod manager install is the whole install.
- TaleSpire no longer hangs when you quit after placing a ship: the ship's slab goes to the game's clipboard as a slab
  code, which the game copies, instead of a buffer of the plugin's own that was never let go.
- Moving a ship onto or into other pieces no longer reloads the board and leaves the ship half listed. Its old place
  is cleared in a few box deletes round whatever it overlaps (not a thousand one-piece deletes), the paste waits for
  them to land, and a board that reloads mid-move leaves the ship's list as it was.
- A ship can't be put where it would sink into other pieces: while its ghost would overlap anything, the ghost and the
  pieces it would hit are outlined in red and the click is refused, so you can pick another spot. Nudges and steering
  into other pieces are refused too. Library designs now keep their pieces' boxes for this; an older design gets them
  the first time it is placed.

## 0.3.2

- Request bodies read off the game's main thread and capped at 16 KB; JSON nesting limited; "null" origins refused; a
  failed move can no longer leave the plugin busy; moves wait for the ship to land instead of fixed delays (no mini
  delay when nobody is aboard); a board change mid-move saves nothing to the new board; safe library file names;
  name-the-next-paste can be cancelled; deleting a ship clears its turn line.

## 0.3.1

- Minis aboard are put down with the game's own drop, so they move on every screen and keep their places.

## 0.3.0

- Steering with WASD (camera keys off meanwhile); per-ship speed and a turn line measured from the ship's centre.

## 0.2.1

- Ship lists and the library are written with the plugin's own JSON. Unity's JsonUtility had saved every board's ship
  list as `{}`, so ships vanished from the panel. A board that is briefly loading no longer reloads its list.

## 0.2.0

- Controls moved to a side-panel symbiote (the in-game window let clicks through to the board); a moved ship starts at
  its own height on the build plane; numpad nudges off by default; a library of ship designs for any board.

## 0.1.0

- First build. Tried in game: worked "pretty well".
