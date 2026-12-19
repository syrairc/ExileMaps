# ExileMaps

An ExileCore2 overlay plugin for the endgame Atlas. It scores every map on the Atlas from weights you set, styles the nodes and labels to match, draws the connections between them, and manages waypoints and multi-stop tours with real routing behind them.

## Donations

This plugin would not be possible without the hard work of the ExileCore/ExileAPI developers. If you want to support plugin development, donate to them. See below for donation information.

ExileAPI: https://github.com/exApiTools/ExileApi-Compiled

ExileCore2: https://github.com/exCore2/ExileCore2

## Credits

Weight-aware routing for tours and waypoints (the `Weight-aware routing` / `Extra map cost` controls, and the Dijkstra route cost that backs them) is sTafnio's work, from pull request #33. The refactor moved the code into `Cache.cs` / `Features.cs`, but the routing model is theirs.

## Forks

You may fork and re-release as you please.

## Pull Requests

If you submit a pull request, please explain what problem it is solving.

If you are contributing UI elements and used AI for code, please ensure it does not use non-ascii characters (em-dash, middle dot, curly quotes) that do not render with imgui.

## AI usage disclosure

GitHub Copilot was used for various aspects of this project, including code generation, documentation, and troubleshooting.

Claude was used at one point and turned this into 90 fucking files for no reason???

## Fork changes

This fork adds an **Atlas Progress** planner on top of the original ExileMaps. Everything lives in the new `Progress` tab of the plugin settings (and in an `Atlas Progress` entry in the atlas side panel).

- Added a planner that draws the fastest route to maps that award an atlas point, counted in maps you still have to run. It starts from maps you can enter right now (unlocked), not from a distant completed node.
- Added detection of atlas point maps from node data: a map counts when it has the point-doodad stat and at least one bonus stat. Maps with only the plain stat, or with only another mechanic's bonus (Breach, Ritual...), do not count.
- Added route labels per target: points gained, maps to run on that leg, and a running total of maps and points along the route.
- Added a multi-point preference slider so a 2-point target does not beat a much closer 1-point map (0% = nearest first).
- Added an arrow to the first map to run: pulsing at the screen edge when it is off-screen, bobbing over the map when it is visible. Size, edge distance, pulse and color are configurable.
- Added a star marker over every unfinished point map, with a configurable size and an `xN` tag for multi-point maps.
- Added configurable route colors (next target and later targets) with quick color swatches.
- Added a next-stop arrow for the active tour when its next stop is off-screen.
- Added routing rules: unfinished quest gates (for example The Burning Monolith) are never routed through, and Precursor Towers are skipped until their access is known.
- Added tooltip learning: hovering a node records its Waystone tier and any "Complete the X to access" lock, shown in the plan table.
- Added `My priority order`: the route follows your own list of goals (story, Fortress points, Atlas Masters, points of each league tree). Recruitment Outposts and map mechanics without points are left to the weights. Goals can be moved and switched on or off, and each target says why it is on the route.
- Added `Extra maps for lower goals`: goals close to the way are taken along.
- Added `Prefer good maps %`: the way uses your map weights, so it goes over good maps and around bad ones.
- Added `Create Tour from plan`, an `Add` waypoint button per target, and manual per-map point overrides.
- Added a `Save dump` button in Node Debug and an `Export all nodes (debug)` button, which write node data to `debug/` for troubleshooting.
