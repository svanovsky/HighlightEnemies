# HighlightEnemies — Handoff

Written 2026-08-15, updated the same day once the outline implementation landed. Read this before touching the mod; it records what was tried, what was
*proven* false, and what the remaining plan is. Several approaches here look obviously correct and
are not — the evidence for each is included so they don't get re-attempted.

---

## 1. The goal

A **Valorant-style red outline** around enemies: a crisp edge tracing the silhouette, with the
character's model and texture left completely untouched. Only while the enemy is genuinely visible
(on screen and not behind geometry) — explicitly **not** a wallhack.

Two things the user has explicitly rejected along the way:

- **A red-tinted / repainted enemy.** "i dont want a red tinted enemy." Any approach that recolours
  the body is out, even though it's the easiest thing to make work.
- Damage nerfs, screen-space ESP boxes, and head markers were never the ask.

Reference image the user supplied: Valorant's enemy highlight — coloured edge, normal character
underneath.

---

## 2. Environment

| | |
|---|---|
| SPT | **4.1.2** (`cf04a1`) |
| EFT client | **0.16.9.5.40743** |
| Unity | **2022.3.43f1** (read from `EscapeFromTarkov_Data/globalgamemanagers`) |
| Game root | `C:\Games\SPT` |
| Client plugins | `C:\Games\SPT\BepInEx\plugins` |
| Client log | `C:\Games\SPT\BepInEx\LogOutput.log` |
| Mod source | `E:\TESTTARKOV\HighlightEnemies` |
| Toolchain | .NET SDK 6 / 9 / 10 installed. **No .NET Framework 4.7.2 dev pack** — legacy-style csproj fails with MSB3644; use SDK-style csproj with `<TargetFramework>net472</TargetFramework>`, which resolves refs via NuGet. |
| Unity Editor | **INSTALLED** at `C:/Program Files/Unity 2022.3.43f1/Editor/Unity.exe` (backslashes in the real path) — exact version match with the game. |
| Unity licence | **ACTIVE.** Personal, refreshed 2026-08-15, `StopDate 2026-09-14`. It expires again — if batchmode ever reports *"No valid Unity Editor license found"*, sign in to Unity Hub to refresh. |

Client mod builds target `net472` and reference DLLs from
`C:\Games\SPT\EscapeFromTarkov_Data\Managed`, `C:\Games\SPT\BepInEx\core`, and
`C:\Games\SPT\BepInEx\plugins\spt`.

---

## 3. What was tried — and what actually happened

### 3.1 Material tint via MaterialPropertyBlock — WORKS, but rejected
Auto-detects a colour property per shader (`HasProperty` over a candidate list) and sets it through a
`MaterialPropertyBlock`.

- **Result:** functional but **dim**. `_Color` on EFT's character shader is a *multiplier* over
  `_MainTex`; multiplying dark camo by red gives dark red.
- Raising intensity does not help — dark pixels stay dark.
- **Status:** works, but produces a tinted enemy → rejected by the user.

### 3.2 Flat texture override — WORKS, but rejected
Override `_MainTex` with a white 1×1 texture so `_Color` paints on a blank canvas → solid bright red
body. Also sets `_SpecColor` so the original specular doesn't mute it.

- **Status:** this is the "red painted enemy" the user does not want. Code still present as
  `HighlightMode.FlatTint`.

### 3.3 Backlight glow (point Light behind the enemy) — CONCEPTUALLY WRONG
Attach a `Light` and place it on the far side of the enemy hoping for a rim.

- **Result:** invisible. A point light *behind* an object lights the side facing away from you.
  Rasterised point lights do not produce silhouette edges. This was a bad idea, not a bug.

### 3.4 Light moved toward the camera — untested by the user, likely visible but wrong look
Moved the light 0.9 m toward the camera, default intensity 3 → 6.

- **Caveat that wasted time:** BepInEx keeps existing config values, so the user's file stayed at
  `intensity = 3`; the new default never applied. **Always check the actual .cfg, not the code default.**
- Even if visible, this lights the enemy red — same category as 3.1/3.2, so not the goal.

### 3.5 Line-of-sight — WAS BROKEN, now understood
Diagnostics (`[dbg]` counters) showed `inFrustum=2 unoccluded=0` — every on-screen enemy was being
rejected as occluded.

- **Cause:** linecast from the **camera** to `renderer.bounds.center` (a point *inside* the body),
  using `GameWorld.LootMaskObstruction`, which includes player colliders. Every enemy occluded
  themselves.
- A self-hit-exclusion workaround got it to `unoccluded=3 glowing=3 lightsEnabled=3`.
- **The proper fix is in §5** — the workaround was papering over the wrong mask.

### 3.6 "EFT ignores runtime lights" — **THIS CONCLUSION WAS WRONG**
After lights were confirmed created, enabled, positioned and coloured but still not visible, the
session concluded EFT's renderer ignores dynamically created lights. **That is false.** The
Enemy Markers mod (see §6) ships the *identical* light setup and it works.

The real explanation is most likely a combination of: intensity stuck at 3, the light being placed
behind the enemy, and the broken LOS gate meaning it rarely switched on at all.

---

## 4. Dead ends — proven, do not re-attempt

| Idea | Why it's dead |
|---|---|
| Enable an outline keyword on the character shader | Probed every keyword on the live shaders. `p0/Reflective/Bumped Specular SMap_Decal` has 26 keywords, all stock Unity (fog/lightmap/shadow/stereo). **No outline keyword.** |
| Use `_EmissionColor` for a glow | **The character shaders have no emission property.** Only `_Color`, `_SpecColor`, `_ReflectColor`. |
| Copy AmandsSense's `OUTLINE_ON` trick | That's `TMP_Text.fontMaterial` — **TextMeshPro UI text outline**, not 3D geometry. Irrelevant. |
| `AmbientHighlight` / `_StencilType` | `StencilType` is only `Static=0, Characters=1, Hands=2` — a *global ambient lighting category*, applied per category. Cannot single out one enemy. |
| `Shader.Find("...")` for a built-in outline shader | Scanned every installed plugin: **not one uses `Shader.Find`.** They all ship AssetBundles. Nothing usable is guaranteed present. |
| Point lights to create an edge | Physically can't. Lights illuminate surfaces; they don't trace silhouettes. |

---

## 5. Verified API facts (all confirmed against the live 4.1.2 assemblies)

### Character rendering
- Shaders on a geared scav: `p0/Reflective/Bumped Specular SMap_Decal` (26 material slots),
  `p0/Reflective/Bumped Specular SMap` (8), `Transparent/DepthZwriteDithered` (4 — Rayban lenses),
  `shadow` (2 — the shadow caster, has only `_Factor`/`_Units`).
- **Must skip** the `shadow` shader and anything with `renderQueue >= 3000` (transparent), or glasses
  become opaque blobs on the face.
- `PlayerBody.GetRenderersNonAlloc(List<Renderer>)` — body + gear in one call.
- `PlayerBody.GetBodyRenderersNonAlloc(List<BodyRenderer>)` — note `BodyRenderer` is a **struct**
  wrapping `Renderer[] Renderers`, not a `Renderer`.

### Enemy enumeration
- `Singleton<GameWorld>.Instance.AllAlivePlayersList` (field, `List<Player>`)
- `Singleton<GameWorld>.Instance.MainPlayer`
- `Player.IsYourPlayer`, `Player.IsAI`, `Player.Side`, `Player.HealthController.IsAlive`
- `Player.transform` is **deprecated** in EFT — use `player.gameObject.transform`.
- `Player.MainParts` → `Dictionary<BodyPartType, EnemyPart>`, each with `.Position`
- `BodyPartType`: `body, head, leftArm, rightArm, leftLeg, rightLeg`

### Camera
- `EFT.CameraControl.CameraManager.Instance.Camera` (fall back to `Camera.main`)

### THE CORRECT LINE-OF-SIGHT (use this — replaces everything in §3.5)
Technique learned from Enemy Markers (MIT, by flir — credit in comments; implement independently,
don't copy their code):

```csharp
var origin   = gameWorld.MainPlayer.MainParts[BodyPartType.head].Position;   // head bone, NOT the camera
var mask     = LayersMaskController.HighPolyWithTerrainMask;                 // world geometry ONLY
if (foliageMasking) mask |= LayersMaskController.Foliage;

bool visible = false;
foreach (var part in new[] { BodyPartType.head, BodyPartType.body, BodyPartType.leftLeg })
{
    if (Physics.Linecast(origin, target.MainParts[part].Position, mask)) continue;
    visible = true;
    break;   // early exit
}
```

Why each piece matters:
- **`HighPolyWithTerrainMask` contains no player layers**, so the self-occlusion problem cannot occur
  at all. The self-hit-exclusion workaround becomes unnecessary.
- **Head-bone origin** is camera-independent — correct in third person, where the camera sits behind
  your character (the user runs HollywoodCam).
- **Per-body-part targets with early exit** handles partially exposed enemies and is far cheaper than
  iterating 30 renderer bounds.

Other useful masks on `LayersMaskController`: `HighPolyCollider`, `TerrainMask`, `Foliage`,
`PlayerMask`, `HitColliderMask`, `LootLayerMask`.

---

## 6. Prior art (checked — do not duplicate)

**Enemy Markers** by flir — <https://gitlab.com/flir063-spt/enemymarkers> — MIT, **v1.4.0
(2026-08-11), requires SPT 4.1.0**. Billboard `TextMesh` "v" marker above each visible enemy,
distance readout, per-faction colours, `Y` to toggle, **plus optional point lights above characters
(off by default, intensity 2 / range 5)**. Their light code is identical to ours — this is the proof
that lights work.

It does **not** do a silhouette outline. So it doesn't solve the actual goal, but it is the sane
fallback if the plan below is abandoned. Prebuilt zip in the GitLab release registry.

---

## 7. The plan — outline shader in an AssetBundle

Established after everything in §4 was ruled out. **All of it is now implemented except the bundle
itself, which needs the Unity Editor.**

### 7.1 Technique
**Inverted-hull outline.** Draw the mesh a second time, expanded along its normals, with **front faces
culled** so only the inside of the expanded shell renders. Where the real character covers the shell
it fails the depth test; the surviving band around the silhouette *is* the outline.

`Cull Front` cannot be set through material properties, which is exactly why a custom shader is
unavoidable. Skinned meshes work because Unity skins before the vertex stage.

### 7.2 Design change: occlusion is the depth test, not a raycast

The original plan gated the outline behind a line-of-sight raycast. That is the wrong tool.

With `ZTest LEqual`, the shell fragments are the mesh's **back** faces, so their depth is *behind* the
character's front faces. Over the body the test fails and nothing draws; over the background it passes
and the band appears. If a wall is in front of the enemy, the wall's depth is nearer and the outline is
rejected — **per pixel, by the GPU, for free**. An enemy half behind a crate gets exactly half an
outline, which a whole-body raycast can never express.

So the raycast is now an optional *performance* gate (`Require line of sight`, **default off**), not
the thing that keeps this from being a wallhack. The see-through mode is a separate, explicit toggle
that flips the shader to `ZTest Always`.

### 7.3 Status

| Piece | State |
|---|---|
| `unity/Assets/HighlightEnemies/EnemyOutline.shader` | **DONE.** Inverted hull, pixel-width expansion, `_OutlineColor`, `_OutlineWidth`, `_ZTestMode`, `_StencilComp` |
| `unity/Assets/HighlightEnemies/EnemyMask.shader` | **DONE.** Stencil-only pass for outer-boundary mode (§7.9) |
| `unity/Assets/HighlightEnemies/Editor/BuildAssetBundle.cs` | **DONE.** Menu item, forced rebuild, StandaloneWindows64, auto-copies into the plugin folder |
| `unity/ProjectSettings/ProjectVersion.txt` + `unity/README.md` | **DONE.** Hub recognises the folder; README has the exact steps |
| `OutlineBundle.cs` — loader + shared material | **DONE.** Validates `isSupported`, fails soft with one warning |
| `Outliner.cs` — apply/remove via `sharedMaterials` | **DONE** |
| LOS rewrite per §5 | **DONE** (now optional, see §7.2) |
| `Plugin.cs` — config + extended F9 probe | **DONE** |
| The `.bundle` artifact | **BUILT** — `unity/Build/highlightenemies.bundle`, 18,609 bytes, both shaders, deployed to the plugin folder |

**Everything is built and deployed. The core technique is CONFIRMED WORKING in a raid** — see §7.9
for what the first test showed and what changed as a result.

Build verification (from the batchmode log, not from the exit code):
- both passes compiled — `Compiling shader "HighlightEnemies/EnemyOutline" pass "OUTLINE" (vp)` and `(fp)`, 2 variants each (instancing on/off), no errors or warnings
- `Serialized binary data for shader HighlightEnemies/EnemyOutline`
- the bundle contains `Assets/HighlightEnemies/EnemyOutline.shader` (4.3 kb of shader data) and the
  manifest lists `Class: 48` — Unity's Shader class
- bundle header reads `UnityFS / 2022.3.43f1`

If the bundle is ever missing, the plugin loads, logs one warning naming the missing file, and stays
completely inert — it will not error-spam a raid.

### 7.4 Shader details worth knowing

- **Width is in screen pixels, not world units.** `_OutlineWidth * 2.0 / _ScreenParams.xy` converts
  pixels to NDC, which also cancels the aspect ratio. Thickness is therefore identical at 5 m and
  200 m. Default 2.5 px. Above ~5 px a distant enemy becomes a solid blob.
- **Degenerate-normal guard.** A vertex whose normal points nearly straight at the camera projects to a
  near-zero 2D direction; normalizing that turns float noise into visible spikes. Guarded with
  `len > 1e-5`.
- `_ZTestMode` **must be a declared property.** An undeclared name inside a `[bracketed]` ShaderLab
  command silently does nothing — the shader on disk had this bug before it was ever built.

### 7.5 Submeshes — measured, and why some enemies looked wrong

Unity maps material *i* to submesh *i*, and redraws only the **last** submesh with any material beyond
the submesh count. So appending covers a single-submesh mesh completely, but on a two-submesh mesh
submesh 0 gets **neither the mask nor the hull**.

An unmasked hole is worse than a missing outline: neighbouring hulls pass the stencil test over it and
draw straight across, which is exactly the "sometimes it outlines the outer boundary, sometimes it
doesn't" symptom. It is **gear-dependent, not random**.

Measured with F9 on a geared USEC at 40 m (92 renderers):

| renderers | submeshes | path | outcome |
|---|---|---|---|
| 77 | 1 | append | clean |
| **10** | **2** | **clone** | would show interior edges if appended |
| 4 | 1 | skipped | `shadow` proxy / transparent |

The ten are `CR_Ana_Tactical_M2` (chest rig, LOD0+LOD1, mesh and skinned variants) and
`item_equipment_glasses_*_base` (frames — the lenses are separate and skipped). A PMC in a chest rig
showed heavy interior edges; a scav without one looked clean.

**The fix: clone the renderer for multi-submesh meshes.** A clone shares `sharedMesh` and, for skinned
meshes, `bones` / `rootBone`, so Unity poses it identically for free. It carries **one copy of the
material per submesh**, which reaches every submesh rather than only the last. The source renderer is
not touched at all.

Two clones are needed per such renderer, mask and hull. One cannot host both: material index maps to
submesh index, and putting both passes in a single material would break the global ordering that makes
the stencil work (§7.9).

Details that matter:

- **Clones track their source's `enabled` state every scan.** EFT keeps LOD0 and LOD1 renderers side
  by side and toggles between them; a clone left permanently on would draw the hidden LOD's outline too.
- **Clones are hidden, not destroyed, when an enemy leaves view**, and only torn down when the renderer
  set actually changes.
- **The 5 s renderer refresh is guarded by a raw renderer-count comparison.** Rebuilding tears down and
  recreates ~20 GameObjects per enemy; doing that unconditionally every 5 s risked a micro-stutter.

The F9 probe now prints the path (`append` / `CLONE` / `skip`) per renderer and totals each. A non-zero
CLONE count is expected and healthy.

### 7.6 Rebuilding the bundle

No Editor GUI needed — this one command does it headlessly and copies the result into the plugin
folder. It is how the current bundle was produced:

```bash
"C:/Program Files/Unity 2022.3.43f1/Editor/Unity.exe" -batchmode -quit -nographics -projectPath "E:/TESTTARKOV/HighlightEnemies/unity" -executeMethod HighlightEnemies.EditorTools.BuildAssetBundle.Build -logFile "<some log path>"
```

Takes about 30 s. **The exit code is meaningless — always check that
`unity/Build/highlightenemies.bundle` exists and grep the log for `Compiling shader`.**

The Editor GUI route (**HighlightEnemies → Build Asset Bundle**, `Ctrl+Shift+H`) does exactly the same
thing if you prefer it.

Version notes: 2022.3.43f1 matches the game and is what current SPT mods use — the bundles in
`DrakiaXYZ-Waypoints` and `WTT-ContentBackport` both carry a `2022.3.43f1` header. An exact match is
not critical (`DrakiaXYZ-QuestTracker`'s bundle is `2019.4.39f1` and loads fine) but never build
*newer* than the game.

### 7.7 Next: first in-raid test

1. Start a raid. Expect `Outline shader loaded from bundle: HighlightEnemies/EnemyOutline` in
   `BepInEx/LogOutput.log` at startup.
2. **Press F9 next to a geared enemy** and read the submesh table (§7.5) before judging any partial
   outline.
3. Turn on **Debug logging** in F12 if nothing appears — the per-second counter line says exactly
   which stage is dropping enemies.
4. Tune `Outline width (pixels)` and colour in F12.

### 7.8 Risks — resolved and still open

**Resolved by the first in-raid test (2026-08-15):**
- EFT's rendering setup does *not* fight a `Transparent+100` pass. The outline renders correctly,
  crisply, with no flicker and no broken materials.
- Pixel-width expansion looks right in practice — readable at mid range, not blobby.
- **Dead bodies are correctly skipped.** A corpse in frame at 8 s carried no outline while a live scav
  a second later did. The `HealthController.IsAlive` gate works.
- Multi-submesh renderers are evidently not a problem: the outline covered every gear piece with no
  visible gaps. (The F9 submesh table in §7.5 is still the way to confirm properly.)

**Still open:**
- **Scopes.** A scoped frame at 19 s shows an un-outlined body, but it appears to be a corpse, so it
  proves nothing either way. Untested.
- **Stencil conflicts.** Outer-boundary mode (§7.9) uses the stencil buffer, which Unity's built-in
  deferred renderer also uses for light culling. Mitigated with a dedicated bit and read/write masks,
  but unproven. If it misbehaves, `Outer boundary only = false` returns to the confirmed-good path.
- **Thermal / night vision** passes are untested.

---

### 7.9 First in-raid result, and the outer-boundary mode it prompted

The first working build outlined **every renderer separately**. Because each gear item, each limb and
the weapon are all separate renderers, each got its own inverted hull — so the enemy came out traced
all over: rig straps, pouches, backpack, sunglasses, knee pads, arms, weapon. Readable and arguably
useful, but not the single clean edge in the Valorant reference.

**The fix is a stencil pre-pass**, added as `EnemyMask.shader`:

1. `EnemyMask` renders the character's own geometry with `ColorMask 0`, stamping one stencil bit
   wherever the character covers a pixel. It draws nothing.
2. `EnemyOutline` then runs with `Comp NotEqual` against that bit, so the hull is rejected everywhere
   the character already is. Only the outer boundary survives.

Three details make it work:

- **Render queue is the ordering guarantee.** The mask is `Transparent+50`, the outline
  `Transparent+100`. Unity groups draw calls by queue before sorting within one, so *every* mask on
  *every* renderer of *every* enemy is written before *any* hull is drawn. Two materials on the same
  renderer would otherwise have no defined order.
- **The mask's ZTest must track the outline's.** In see-through mode the outline uses `ZTest Always`;
  if the mask stayed at `LEqual` it would stamp nothing behind a wall, every hull pixel would pass the
  stencil test, and the enemy would render as a **solid filled shape** instead of an edge.
- **One dedicated stencil bit, read and written through masks** (`Ref 32 / ReadMask 32 /
  WriteMask 32`, and `WriteMask 0` on the outline). Unity's built-in deferred renderer uses the
  stencil buffer for light culling; this leaves every other bit alone.

Both styles ship. `Outer boundary only` (default **on**) picks between them, and switching it at
runtime strips and re-applies the materials rather than leaving a mismatched set attached.

---

### 7.10 Return-fire trigger (`AfterTheyShootAtYou`)

Outlines an enemy only once they have shot at you, hit or miss. All of it comes from EFT's own bot
bookkeeping, so nothing needs tracking on our side and no Harmony patch is involved.

Two fields on `EnemyInfo`, which is per (bot, target) and reachable as
`player.AIData.BotOwner.EnemiesController.EnemyInfos[you]`:

| Field | Written by | Meaning |
|---|---|---|
| `PersonalLastShootTime` | `EFT.Player/FirearmController.Shot` -> `botOwner.Memory.GoalEnemy.SetLastShootTime()` | the bot fired while you were its goal enemy, so it covers **misses** |
| `LastDoHitTime` | `BotEnemiesController.HitTarget` | the bot **hit** you, covering the case where it was nominally aiming elsewhere |

Both are `UnityEngine.Time.time`, the same clock the outliner uses. Take the max of the two.

All of the above was verified by IL inspection with Mono.Cecil rather than inferred from the names --
`PersonalLastShootTime` could just as easily have meant "when I last shot at them".

Notes:
- The gate runs before any renderer work, so enemies who have not engaged you cost almost nothing.
- `AIData.BotOwner` is null for non-AI, which in SPT means it simply never triggers for them.
- The `EnemyInfos` dictionary is keyed by `IPlayer` and the key is normally the same object, but there
  is a `ProfileId` fallback rather than silently reporting "never shot at us".
- **Build note:** touching `IPlayer`-typed members requires a reference to `DissonanceVoip.dll` --
  `EFT.IPlayer` inherits `IDissonancePlayer`. Without it the compiler errors CS0012 on code that never
  mentions Dissonance.

---

## 8. Current state of the code

`E:\TESTTARKOV\HighlightEnemies\`

| File | Role |
|---|---|
| `Plugin.cs` | BepInEx entry, config, bundle load on first frame, F9 probe |
| `OutlineBundle.cs` | Loads the bundle, validates the shader, owns the one shared `Material` |
| `Outliner.cs` | `EnemyOutliner` MonoBehaviour — enumerate, gate, apply/remove the outline (append + clone paths) |
| `HighlightEnemies.csproj` | SDK-style `net472`; copies DLL **and** bundle to the plugin folder; warns if the bundle is missing |
| `unity/` | Unity project: `EnemyOutline.shader`, `EnemyMask.shader`, editor build script, README |
| `legacy/` | The old tint/light implementation. Excluded from compilation. Kept because there is no git history here |

Build: `dotnet build`

### Things in the code that are load-bearing

- **`sharedMaterials`, never `.materials`.** Reading `.materials` clones every material on the
  renderer. A geared character has 30+ renderers; this is a genuine memory and perf trap.
- **Removal strips our material off the end of the *current* array**, rather than reinstating the
  cached one. The game reassigns gear materials at runtime, and blindly restoring a stale cache would
  silently undo its change. The cached array is only the fallback for when our material has moved.
- **Renderer filter.** Skips non-geometry renderers (particles/trails), the `shadow` shader (EFT's
  shadow-caster proxy — outlining it produces a second silhouette floating beside the character), and
  `renderQueue >= 3000` transparents (glasses/visors).
- **Renderer lists are re-collected every 5 s**, and the outline is removed *before* re-collecting.
  Skipping that leaves our material stuck on renderers we have stopped tracking.
- **Bundle load is deferred to the first `Update`**, not `Awake`. BepInEx plugins load before Unity's
  graphics device is fully up, and `LoadFromFile` that early can return null.
- **The enemy cap never drops an already-outlined enemy** to make room, so it cannot flicker between
  two enemies competing for the last slot.
- **Failure is soft.** No bundle → one warning naming the missing file, then the mod stays inert.
  A throw inside the scan disables the component for the raid rather than throwing every frame.

### Config (F12)

| Setting | Default | Notes |
|---|---|---|
| Enabled | on | |
| Highlight when | Always | `AfterTheyShootAtYou` gates on return fire (§7.10) |
| Remember shots for | 8 s | How long an enemy stays lit after their last shot at you |
| Max distance | 300 m | |
| Outline colour | red | |
| Outline width (pixels) | 2.5 | Screen pixels, so constant at any range |
| Outer boundary only | **on** | One clean silhouette (stencil). Off = every gear piece outlined separately |
| See through walls | **off** | On = deliberate wallhack, for testing |
| Skip transparent parts | on | Glasses/visors |
| Scan interval | 0.1 s | Only affects pickup latency; drawing is per-frame on the GPU |
| Max outlined enemies | 12 | |
| Require line of sight | **off** | Optional perf gate only — see §7.2 |
| Foliage blocks line of sight | off | Only used when the above is on |
| Debug logging | off | Per-second pipeline counters |
| Shader probe key | F9 | Writes `shader-probe.txt` beside the DLL |

---

## 9. Process lessons (these cost several raids)

1. **Instrument before theorising.** The `[dbg]` counter line
   (`alive/inRange/inFrustum/unoccluded/glowing/lightsEnabled`) found the real bug in one raid after
   three raids of guessing. Add it first next time.
2. **Check the deployed build is the running build.** Compare the DLL's mtime against the game
   process start time. This caused false conclusions twice.
3. **Check the actual `.cfg`, not the code default.** BepInEx never overwrites existing config values,
   so a changed default silently does nothing.
4. **Probe close up and fully geared.** A probe at 44 m found 1 shader; at 5 m with full gear it found
   4 — including the glasses shader that would have been visibly broken.
5. **Verify against the real assembly, not assumptions or upstream examples.** Multiple SPT model
   names differed from the published examples.
6. **Don't over-trust a working mod as evidence** — AmandsSense "does glows" turned out to be
   TextMeshPro text outlines plus sprites, not the 3D technique assumed.
7. **Unity batchmode exits 0 even when it did nothing.** A licence failure, a compile error, or a
   missing `-executeMethod` target all still return exit code 0. Never trust the exit code — check
   that the artifact exists, and read the log.
8. **Check the artifact, not the intent.** The same applies to the bundle: `BuildAssetBundles`
   returning a manifest is not proof the file was written.
9. **Read the game's own shipped bundles for ground truth.** `head -c 120 some.bundle` shows the
   Unity version it was built with in plain text. That is how 2022.3.43f1 was confirmed as the
   version current SPT mods use, and how 2019.4.39f1 bundles were found still loading fine.
10. **"Sometimes it works" almost always means "depends on the data".** The intermittent outline was
    not a race or a timing bug — it was whether the enemy happened to be wearing a chest rig. The F9
    submesh table answered it in one press after screenshots alone had suggested randomness.
11. **Build the diagnostic before you need it.** The submesh column was added speculatively when the
    limitation was still theoretical, and it is what identified the bug immediately.
