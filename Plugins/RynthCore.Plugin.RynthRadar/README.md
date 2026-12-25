# RynthRadar

A round radar / map as a RynthCore plugin, for rynth-host (Mattekar + Rynth).
One frameless round window, "Radar", hosted through the sections manifest (`window:radar`), on the Rynth bar and open at start.

- Outdoors: land coloured by terrain and lit from the north-west, roads, buildings and walls from above, trees and rocks,
  and the towns, lifestones and outdoor portals you list in your own places file (below). Wheel out to a world map.
- Dungeons: the floors of your level, ramps warm, walls along the floor edges (open at doorways), lower levels dark and
  fading; where you have been this visit lit, the rest dimmed.
- Drag inside the map to pan it; drag the rim to move the radar; drag the gold corner (bottom right) to size it. The figure in the top-left corner (while panned) goes back to you.
- Dots: monsters red, players green, NPCs blue, portals violet, doors, corpses X; farther creatures on the rim;
  selection ringed gold. Hover shows the name, click selects, double-click uses.
- N on the rim: north-up / heading-up. Coordinates under the centre: click to copy. Rings with distances, gold ring at 77.7 m.
- `/radar` opens/closes, `/radar north` flips the orientation. Settings: `<suite dir>\RynthRadar\settings.txt`.

Map data comes from the game's dats (client_cell_1.dat, client_portal.dat; `Los.cs`) on a worker thread.
rynth-host only sends the client draw lists and the font picture, so everything is plain triangles and lines.

Builds like the other plugins: a NativeAOT x86 DLL for retail (`dotnet publish -c Release`, Windows only, into
`C:\Games\RynthSuite\RynthRadar\`), and a managed x64 build for rynth-host (see BUILD.md, "Publish — other plugins").
Only the rynth-host build has been run in game so far.

Rynth's shared files (ImGuiNativeBinding, SafeImGui, RynthUi, RynthIcons, CommandReply) are linked from `Plugins/Shared`.

Colours: every colour is worked out from the Rynth theme each frame (`Palette` in `RadarView.cs`). The default
theme lands on the radar's own palette (night-blue floors, cyan-white walls, warm ramps, bronze bezel); another theme recolours the
radar. Monsters stay red, players green, the selection gold, tinted toward the theme.

Goal arrow: coordinates in your own chat lines ("You say, 12.3N, 45.6E", a /f line, a tell to yourself) or `/radar arrow <coords>`;
`/radar arrow off` clears it. `/radar units metric|imperial` picks the distance units.

Your own places: no list of towns ships with the radar (RynthSuite takes no data from a server's world database). Put a
`places.tsv` in `<suite dir>\RynthRadar\` and the radar labels what's in it. One place per line, tab-separated: the kind
(`T` town, `L` lifestone, `P` portal), the name, then the coordinates as decimals, north/south first, south and west
negative: a town at 12.3N, 45.6W is `T<tab>Its Name<tab>12.3<tab>-45.6`. Lines that don't read are skipped.

Brought over from Project ACX's own repo (as EhRadar).
