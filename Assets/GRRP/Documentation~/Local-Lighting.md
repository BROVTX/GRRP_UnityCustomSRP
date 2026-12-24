# Local Lights, Shadows and Volumetric Fog

**English** | [Русский](Local-Lighting.ru.md)

## Point Light Shadow Maps

Open **GRRP Asset → Local Shadows** and enable **Enabled**. On the **Light** itself pick **Hard Shadows** or **Soft Shadows**. The **Resolution** field sets the resolution of each of the light's six cube faces. Saved values and legacy defaults are read when loading existing scenes.

**Source Radius** appears on the light with **Soft Shadows** and is set in metres. **PCSS** uses this radius to compute the penumbra. **PCF** uses the shared **Blur Radius (texels)** from GRRP Asset → Local Shadows. The blocker search converts map depth into linear radial distance. The penumbra radius is estimated as `sourceRadius * (receiverDistance - blockerDistance) / blockerDistance`. Samples select the face by ray direction, including on face seams. **Maximum Penumbra** clamps the filter radius in texels. **Penumbra Offset** sets the distance in metres from the blocker at which the PCSS penumbra has not started to blur yet.

**PCSS → Temporal Accumulation** shifts the blocker-search and filter sample points within their strata every frame. In the deferred pass, visibility is accumulated separately per light, with reprojection by motion vectors and depth and normal checks. **History Weight** sets the accumulation strength.

The atlas is shared per camera. All six faces are reserved atomically. If space runs out, the next smaller resolution is tried. The most influential lights take the atlas first. When a cluster caster moves, the intersection of its old and new bounds with the light's influence sphere is tested. If Unity reports regular casters, the maps of the corresponding Point Light update every frame. More dynamic lights increase the caster render cost.

## Ray Traced Local Shadows

In **GRRP Asset → Local Shadows → Filter** you can pick **Ray Traced** (requires hardware inline ray tracing, DXR 1.1; without support it falls back to PCSS shadow maps). With **Ray Traced** selected, the shadow map, PCF and PCSS settings are hidden and the tracing and denoiser settings appear:

- **Mode**: **Local** (default) — each such light gets dedicated rays (**Local Samples**) outside the global budget; **Global** — stochastic light selection by per-pixel luminance estimate under a shared fixed ray budget (**Global Budget**, a MegaLights analogue).
- **Denoise**: **Max Denoise Radius**, **Temporal Weight**, **Temporal Clamp** and **Half Resolution** control the spatio-temporal filter with diffuse albedo demodulation and separate specular denoising.

On an individual light (**Light**), the **Shadow Filter** field lets you keep **Use Pipeline** (inherit from GRRP Asset) or force **Ray Traced**. When RT is active for the light (from the pipeline or forced), the **RT Mode** field is available (**Use Pipeline**, **Local** or **Global**). Local RT lights do not consume the global budget.

## Rectangle and Disc

For real-time use, pick **Rectangle** or **Disc** in the **Light → Type** field. For Rectangle, **Size** sets width and height; for Disc, **Diameter** sets the diameter. Light points along the local +Z axis. Transparent materials use the existing forward path with its local light limit.

Rectangle and Disc selected through the GRRP inspector use a Unity Point Light for culling and caster lists. Native Unity Rectangle and Disc lights are supported as well. For them, editing resolution or radius on the Light registers the light with GRRP. For native Rectangle/Disc, shadow maps cover cluster geometry, and a Point Light with Rectangle or Disc shape additionally uses the standard Unity ShadowCaster lists. Previously saved GRRP parameters are read from the same data.

The finite emitter integral is approximated with four points. This gives directional diffuse light and widens specular highlights. The shadow comes from the central cube map with PCSS based on the emitter size. Partial occlusion of a long rectangle is limited in this approximation. Light emitted and shadowed by the whole area would require rays to individual points on the source.

## Fog

**Environment → Fog → Volumetric** integrates the sun, its shadows and sky ambient light on a depth grid. **Tile Size** controls the grid step in screen pixels, **Depth Slices** controls depth resolution, **Volumetric Distance** bounds the visibility computation. Beyond it, exponential fog continues with the same density and phase function. Cascades and resident VSM pages provide shadows inside the volume. Point and area lights still light surfaces only. Their injection into fog is part of the next stage of local light rendering.

## MegaLights research

MegaLights limits the number of stochastic light samples per pixel, selects significant lights and reconstructs the result with a spatio-temporal denoiser. A short screen-space test uses visible depth, then a world-space test continues the ray. Epic's public documentation describes hardware BVH as the standard path and VSM as a per-light setting. A development discussion confirms that a software path over the Global Distance Field existed for debugging and possible scalability. The `r.MegaLights.SoftwareRayTracing.Allow` variable defaults to zero in the published reference of a third-party catalogue. [Epic documentation](https://dev.epicgames.com/documentation/unreal-engine/megalights-in-unreal-engine) · [Epic developer discussion](https://forums.unrealengine.com/t/megalights-feedback-thread/2051575) · [Software tracer variable](https://unrealdirective.com/resources/console-variables/r-megalights-softwareraytracing-allow/)

For GRRP, light contribution in a tile can be estimated by power, falloff and angle. Sampling from distribution `p` gives the estimate `BRDF × Li × visibility / p`. A shared pass generates a ray towards a point on the light. A short Hi-Z test checks small visible details. After it, the software backend uses the existing Mesh SDF for the near segment and the Global Distance Field with Terrain beyond, while the hardware path plugs in the existing scene query. Reprojection checks depth, normal and owner; history accounts for variance. A small fraction of probes keeps testing occluded lights so that newly appearing light is detected in time. Software fields approximate foliage, thin walls and off-screen displacement. Shadow maps remain the exact path for important lights. The trace cost is bounded by the probe budget, and candidate-building cost depends on the number of fixtures crossing a tile.
