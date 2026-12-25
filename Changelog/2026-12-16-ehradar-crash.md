# EhRadar - crash fix, doorways, explored shading, pan and a resize corner

Date: 2026-12-16
Plugin: RynthCore.Plugin.EhRadar

- Fixed: the window could appear and then go dead for the rest of the session ("Collection was modified" in the log).
  The list of nearby things was rebuilt while the window was drawing from it. Each update now builds a new list and
  swaps it in.
- Fixed: logging out could empty the radar's object table while an update was writing to it.
- Dungeons: walls are open at doorways, and where you have been this visit is lit while the rest is dimmed.
- Drag inside the map to pan it; drag the rim to move the radar; a button brings you back to the middle.
- A gold corner on the rim resizes the radar (on RynthCore it takes the new size when you let go).
