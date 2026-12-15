# Water / WaterEffects optimization and wake fixes

## Changes in this package

### Water rendering
- `WaterMeshFrustumChunks` splits the 101x101 source surface into 6x6 child renderers.
- Frustum planes are recalculated late in the frame and immediately before each game-camera render. This uses the active camera's actual view/projection matrices, covering rotation, FOV/orthographic size, aspect ratio and clip planes.
- Chunks outside the current game-camera frustum are set `forceRenderingOff`; each game camera gets its own test, while editor/reflection cameras retain native renderer-bounds culling.
- Root `MeshRenderer.enabled` still controls all chunks. The original root renderer stays enabled for `SpectralOceanFFT` bounds and property-block propagation, with only its draw suppressed.
- No buoyancy, Boat, or Movement scripts/APIs were changed.

This is renderer/chunk-level culling, not per-triangle clipping. It reduces vertex-shader work because off-screen chunk renderers are not submitted, but a visible chunk still submits all of its triangles.

### Kelvin wake lifecycle
- The analytic Kelvin path is `WaterWakeField.EmitKelvinWake` -> `WaterFoamField.EmitKelvinWakeRipple` -> `EvaluateKelvinWakes` in `Wave.shader`.
- The 16-slot shader pool never overwrites an occupied slot. While full, new packet events are skipped instead of replacing live wakes or being queued for delayed playback. Existing wakes fade naturally before their slots are reused.
- Natural lifetime expiry is also preceded by a continuous shader fade. CPU removal happens only after the natural or forced fade completes.
- Far-away emitters are rejected using horizontal XZ distance to the configured Kelvin camera (explicit camera, `Camera.main`, or active game-camera fallback; default 65 m). Active wakes whose advected apex leaves that range begin the same fade-out path.
- The shader reduces wake growth speed, fades the wake over its lifetime, and uses a smooth spatial fade toward the end of its trailing length.
- `WaterFoamField` is added to `Water.prefab` so the camera range and removal fade duration are inspector-tunable.

## Suggested profiling

1. Test the 6x6 chunk grid with the normal gameplay camera and with it pointing away from the sea. Compare visible chunk counts and GPU time against the unchunked renderer.
2. Compare 4x4, 6x6 and 8x8 to find the draw-call/vertex-work crossover on target hardware.
3. Profile `Wave.shader` at high wake density; keep the 16-slot cap unless profiling proves a larger fixed shader loop is affordable.
4. If water is still visible at the edge of the frustum, increase chunk bounds padding only enough to cover the maximum GPU displacement. Excessive padding weakens culling.
5. If the project uses multiple gameplay cameras, assign the intended gameplay camera to `WaterMeshFrustumChunks.Culling Camera` and `WaterFoamField.Kelvin Wake Camera`. If those fields are empty, the components fall back to `Camera.main` and then an active game camera.

## Validation limits

Static source, prefab-reference, and archive checks are performed here. Unity compilation, Play Mode, and GPU profiling must still be run in the project editor.
