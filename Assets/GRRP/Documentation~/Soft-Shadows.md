# Soft Shadows

**English** | [Русский](Soft-Shadows.ru.md)

In **GRRP Asset → Shadows → Filter**, pick **PCSS** or **SMRT**. Existing settings open with **PCF**. PCSS supports cascaded and virtual maps. SMRT uses virtual maps. When the pipeline switches to cascades, PCSS is applied.

PCSS first estimates the surface-to-blocker distance, then filters depth comparisons with a radius proportional to that distance and the sun's angular radius. SMRT probes depth along rays towards the sun disc in the virtual map. The ray reach depends on the farthest blocker found. On depth discontinuities **Gap Filling** re-checks missed intersections against the near and far layers. This is an approximation for a map that stores one depth layer per texel. Rays beyond the available pages are discarded.

| Setting | Default | Purpose |
| --- | --- | --- |
| Sun Angular Radius | 0.27° | Size of the sun disc. At 0 shadows are hard |
| Blocker Search | 10 | Blocker search radius in map texels |
| Blocker Samples | 8 | 1 to 32 samples around the pixel for PCSS and SMRT. The centre is checked separately to keep contact |
| Max Penumbra | 16 | Maximum sample radius in map texels |
| Penumbra Offset | 0 | Distance in metres from the blocker within which the PCSS shadow stays sharp and does not start to blur |
| Penumbra Samples | 12 | 1 to 32 PCSS filter samples. In SMRT mode used when falling back to cascades |
| Rays / Samples per Ray | 4 / 6 | 1 to 8 rays and 1 to 12 steps per ray for SMRT |
| Gap Filling | 1 | Strength of the SMRT light-leak correction on depth discontinuities. At 0 the extra checks are disabled |
| Max Denoise Radius | 7 | Upper bound of the spatial filter in screen pixels |
| Temporal Weight | 0.92 | Maximum weight of history that passed the geometry check |
| Temporal Clamp | 0.3 | Strength of the history correction from neighbours. At 0 clamping is disabled |
| Half Resolution | Off | Reduces sample cost. Full resolution preserves fine contact better |

With a single sample, its position still changes every frame. The temporal pass uses motion vectors, jitter, surface position and normal. The weight is accumulated after normalising valid samples. The spatial pass radius depends on the distance to the blocker. Near contact the spatial blur is skipped and history has less influence on the transition. The filtered result is not written into history. The neighbour weight in the spatial filter accounts for its world-space distance along the surface relative to the penumbra width, so on surfaces at a grazing angle to the camera the penumbra is not blurred along the slope.

The mask is used for opaque direct light and for the sun shadow mask of GTAO. **Debug View → Shadows** shows this mask in grayscale within its coverage. Transparency, fog and the sun check inside the GI bounce use the original shadow map. In the profiler the passes appear as **GRRP Soft Shadow Samples** and **GRRP Soft Shadow Denoise**.
