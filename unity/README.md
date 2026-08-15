# Unity side — building the outline shader bundle

This tiny Unity project exists for one reason: to compile `EnemyOutline.shader` into an AssetBundle
that the BepInEx plugin loads at runtime. Nothing else lives here.

## One-time setup

1. Install **Unity 2022.3.43f1** via Unity Hub. This is the game's own Unity version (read from
   `EscapeFromTarkov_Data/globalgamemanagers`), and it is what current SPT mods build with —
   the bundles shipped by DrakiaXYZ-Waypoints and WTT-ContentBackport both carry a
   `2022.3.43f1` header.

   An exact match is not actually critical: QuestTracker's bundle in the same install was built
   with **2019.4.39f1** and loads fine, because Unity reads older bundle formats. So a nearby
   2022.3.x patch release is safe if 43f1 is awkward to get. Never go *newer* than the game.
2. In Unity Hub: **Add → Add project from disk** → select this `unity` folder.
   It must open as a **Built-in Render Pipeline** project — do *not* install URP or HDRP into it.
   `ProjectSettings/ProjectVersion.txt` is already present so Hub recognises the folder.
3. Open the project. First open takes a few minutes while Unity generates its Library folder.

## Every build

**HighlightEnemies → Build Asset Bundle** (or `Ctrl+Shift+H`).

That menu item:
- assigns the shader to a bundle named `highlightenemies.bundle`,
- builds it for `StandaloneWindows64` with a forced rebuild (a cached bundle silently ignores shader edits),
- writes it to `unity/Build/highlightenemies.bundle`,
- copies it to `C:\Games\SPT\BepInEx\plugins\HighlightEnemies\`.

If the copy fails because the game is running, the bundle in `Build/` is still valid — close the
game and copy it across by hand.

Restart EFT after replacing the bundle; the plugin loads it once at startup.

## Checking it worked

The BepInEx log should show, at startup:

```
[Info : HighlightEnemies] Outline shader loaded from bundle: HighlightEnemies/EnemyOutline
```

If instead you see a warning about a missing or unloadable bundle, the mod disables itself and does
nothing — it will not spam errors in a raid.

## Gitignore-worthy folders

`Library/`, `Temp/`, `Logs/`, `obj/`, `Build/` are all generated. Only `Assets/` and
`ProjectSettings/` are worth keeping.
