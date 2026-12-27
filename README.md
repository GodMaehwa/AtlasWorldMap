# AtlasWorldMap

[한국어](README.ko.md)

A [GameHelper2](https://github.com/Gordin/GameHelper2) plugin for Path of Exile 2. It records the positions of the maps on your Atlas and shows them all in one separate window.

The game loads the Atlas piece by piece as you pan, and the Atlas is too wide to see at once. AtlasWorldMap remembers every map you have panned over, so you can look at the whole Atlas in one place. The window is a normal desktop window, not an overlay, so you can put it on another monitor.

## Features

- **Live map window:** new maps appear while you pan over the Atlas in the game.
- **Position dot:** shows which part of the Atlas is in the middle of your game screen.
- **Highlighted maps:** only the maps you search for get a name and a color.
- **Map count to the target:** shows how many maps you have to pass to reach a highlighted map.
- **Saved per character:** collected maps are still there after a restart.
- **Display options:** names, contents, connections, maps in the fog and names of completed maps.
- **Atlas `My groups` integration:** draws shortest routes to targets matching your `ContentGroups` rules from the [Atlas](https://github.com/yokkenUA/Atlas) plugin (`ContentName`, `id:`, `name:`, `tag:`, `type:`, `stat:`, `recruit:`).
- **In-window `My groups` panel:** collapsible top-left checklist in the map window to toggle groups and individual items live without opening plugin settings.
- **Incremental mod verification:** detects modifier/content changes via a lightweight `ModSig` signature and updates previously saved maps when panned back into view.

## Requirements

- Windows x64
- GameHelper2 3.0.12 or later
- Optional: the [Atlas](https://github.com/yokkenUA/Atlas) plugin, installed in the same `Plugins` folder. AtlasWorldMap uses its files for content icons and translated map names. Without it, contents are drawn as dots and names stay as the game provides them.

## Installation

1. In GameHelper, open **Settings → Plugins → Add from GitHub**.
2. Paste `https://github.com/GodMaehwa/AtlasWorldMap` and choose **Add**. If prompted, select **Use DLL**.
3. Confirm the installation, then enable **AtlasWorldMap** in the plugin list.

Use **Check for updates** in the same place to get later versions. Your settings and collected maps are kept.

### Build from source

This needs the GameHelper2 source code and the .NET 10 SDK. Run these commands from the GameHelper2 root folder.

```powershell
git clone https://github.com/GodMaehwa/AtlasWorldMap.git Plugins\AtlasWorldMap
dotnet sln GameOverlay.sln add .\Plugins\AtlasWorldMap\AtlasWorldMap.csproj --solution-folder Plugins
dotnet build GameOverlay.sln -c Release
```

Start `Launcher.exe` from `GameHelper\bin\Release\net10.0-windows\win-x64\`, then enable **AtlasWorldMap** under **Settings → Plugins**.

## How to use

1. Open the Atlas in the game. The map window opens by itself while **Show window** is on.
2. Pan over the areas you want to record. They appear in the map window within a few seconds.
3. Move the window wherever you like. Its position and size are remembered.

### Map window controls

| Input | Action |
| --- | --- |
| Mouse wheel | Zoom |
| Drag | Move the map |
| Double click | Follow the position dot |
| Right click | Show the whole map |

Without highlighted maps, names and contents appear once you zoom in far enough.

### Settings

| Setting | Description |
| --- | --- |
| Show window | Opens or closes the map window. |
| Map names | Shows map names. |
| Contents | Shows the contents of each map. |
| Connections | Shows the lines between maps. |
| Maps in the fog | Includes maps that the Atlas fog still covers. |
| Hide names of completed maps | Keeps completed maps on the map without their names. |
| Highlighted maps | Map or content names to highlight. Separate several with commas. |
| Show the number of maps on the way to a highlighted map | Adds a number after the name (see below). |
| Show My groups routes (from Atlas) | Draws paths to uncompleted targets matching `My groups` rules in Atlas settings. |
| Include built-in presets | Includes locked built-in Atlas preset groups alongside custom `My groups`. |
| Max routes per rule (0 = all) | Limits how many closest routes are drawn per group rule (`0` = unlimited). |
| Clear collected | Deletes the collected maps of the current character. Click twice to confirm. |

When maps are highlighted, all other maps turn gray and lose their names. Completed maps that match are not drawn.

The number after a highlighted map means:

- `(0)`: you can enter it now
- `(3)`: you have to pass 3 other maps first
- `(?)`: no known way in the area you have recorded

## Good to know

- Only areas you have panned over are recorded. A map's state and modifiers are re-verified and updated when the game renders it again on screen (after mass Atlas modifier changes, unvisited maps are marked unverified until panned over).
- `My groups` routing reads `Plugins\Atlas\config\settings.txt` (`ContentGroups`) and Atlas's `json\` catalogs (`maps.json`, `mapcontent.json`, `expeditionmods.json`, `conquerors.json`), automatically picking up `ContentName`, `id:`, `name:`, `tag:`, `type:`, `stat:`, and `recruit:` rules whenever present. Display toggles in the map window are saved in `AtlasWorldMap`'s own settings without modifying Atlas's config file.
- GameHelper2 3.0.12 stops listing Atlas maps once the game holds more than 30,000 Atlas elements, which can happen after a lot of panning. If no new maps appear, restart the game and continue. Collected maps are kept.
- The position dot moves only while the Atlas is open.
- Collected maps are stored in `Plugins\AtlasWorldMap\config\atlas_<character>.json` next to GameHelper.
- The plugin's own text is available in English, Korean, and Russian. Other languages show English.

## Disclaimer

This is an unofficial project and is not affiliated with Grinding Gear Games or Kakao Games. Use it at your own risk.
