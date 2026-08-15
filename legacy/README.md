# Legacy code — kept for reference only

These are the tint / backlight-glow versions of the mod, superseded by the outline-shader
approach. They are **not compiled** (the csproj excludes this folder).

Kept because there is no git history on this project and HANDOFF.md §3 refers to them.

- `Highlighter.cs.tint-and-light` — MaterialPropertyBlock tinting, flat-texture override,
  point-light "backlight", and the old camera-origin line-of-sight with the self-hit workaround.
- `Plugin.cs.tint-and-light` — the matching config surface.

Both worked; the tint was rejected on looks, the light was the wrong technique for a silhouette.
