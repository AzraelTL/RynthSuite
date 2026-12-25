# RynthRadar - a new plugin: a round radar that is also the map

Date: 2026-12-15
Plugin: RynthCore.Plugin.RynthRadar 0.2.0 (new)

A round radar that is also the map, as a RynthSuite plugin, built and tested on rynth-host with Mattekar.

- One frameless round window ("Radar", sections manifest `window:radar`), on the Rynth bar and open at start.
- Outdoors: land by terrain, roads, buildings, trees and rocks, and towns / lifestones / portal names from a
  places.tsv the player puts beside the radar's settings (none ships with it). Wheel out to a world map.
- Dungeons: the floors of your level, ramps warm, walls along the floor edges, open at doorways, lower levels fading.
  Where you have been this visit is lit and the rest dimmed (5 m round your path; forgotten on leaving).
- Drag inside the map to pan it, drag the rim to move the radar, drag the gold corner on the bezel (bottom right) to
  size it (kept square). While panned, a head-and-shoulders button in the top-left corner puts you back in the middle.
- Keeps its place: the nearest screen corner and the gap to it, saved in its settings. Put back after Mattekar's Status
  Only (which shrinks the screen and pushes windows inside) and on the next start (the host doesn't save places).
- Dots for monsters, players, NPCs, portals, doors and corpses; hover names, click selects, double-click uses.
- Range rings (metric or imperial), a day/night medallion (the server's clock, or ACE's when the client sends none),
  N/E/S/W on the bezel, north-up or heading-up.
- A gold arrow to coordinates: your own chat lines (say, /f, a tell to yourself) or `/radar arrow <coords>`.
- Colours follow the Rynth theme. Chat answers go through the shared CommandReply.

Tested in game on rynth-host (managed x64) only. The retail NativeAOT x86 build is set up like RynthVision's but has
not been built (that needs Windows) or tried in game.
