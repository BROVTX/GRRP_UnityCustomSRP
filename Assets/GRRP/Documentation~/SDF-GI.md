# Global Illumination

**English** | [Русский](SDF-GI.ru.md)

Unpack the GRRP folder into Assets, replacing files. In a Volume Profile pick **Add Override → Lighting → Global Illumination**. The editor adds the component to the standard GRRP profile if it is not there yet. When the component is created, the editor migrates the previous values from the GRRP Asset. If the component already exists, its values are kept. Sky lives in Lighting, fog in Environment, image effects in Post-processing.

## Volume

| Parameter | Default | Purpose |
| --- | --- | --- |
| Enabled | Yes | Traced indirect lighting of opaque geometry |
| Intensity | 1 | Indirect lighting multiplier |
| Tracing | Software | Software traces distance fields and clipmaps. Hardware traces triangles, see RayTracing.md. The inspector shows only the settings and debug views of the selected mode |
| Indirect Sun Intensity | 1 | Diffuse bounce multiplier for the main directional light |
| Indirect Sky Intensity | 1 | Multiplier for sky seen from the point and for sky light bounces |
| Trace Distance | 12 | Maximum length to a surface that can produce a bounce |
| Mesh Trace Distance | 3 | Length of the ray segment from the start point traced through per-mesh fields. Beyond it the ray follows the shared clipmaps, so cost does not grow with scene density |
| Screen Trace Distance | 8 | Screen trace reach over the depth hierarchy. At 0 screen tracing is disabled |
| Scene Radius | 64 | Minimum half-size of the trace area around the camera |
| Far Field Distance | 256 | Half-size of the outer clipmap for off-screen visibility. Range 16 to 1024, respecting the Scene Radius minimum |
| Surface Cache | Yes | Caches diffuse light of visible surfaces in world space and reuses it on following frames |
| Pixel Spacing | 4 | Step on both axes of the internal resolution. At step 2 there are four times as many samples as at 4 |
| Rays Per Probe | 2 | Number of stratified rays per probe. Range 1 to 4 |
| Ray Miss Fallback | No | For misses against all geometry, takes light from the four nearest GI probes of the current frame. Probes of another layer or of incompatible depth and normal are excluded. |
| Ray Miss Brightness | 1 | Multiplier for the substituted light, 0 to 1. Without suitable probes the sky contribution is kept. |
| Temporal Weight | 0.97 | Upper bound of the history weight after warm-up. At 0 the current frame is used |
| Temporal Clamp | 0.35 | Strength of the history correction when light changes consistently around the point. At 0 the correction is disabled |
| Filter Radius | 7 | À-trous radius in GI samples, 0 to 15. At 0 the spatial filter is disabled |
| Debug View | None | Distance Field, Indirect Lighting, History Weight, Irradiance, Screen Traces, Distance Field Clipmaps or Distance Field Coverage |
| Debug Exposure | +3 EV | Exposure of the Indirect Lighting and Irradiance modes |

**Distance Field** shows the diffuse colour of the nearest hit via the mesh field and the normal for Terrain. For meshes with several materials, a separate R16 map holds the nearest submesh index. The index addresses a shared material table, from which colour, emission, two-sidedness and translucency are taken. Without the map, the first opaque material is used. Index maps are stored separately from the distance fields. The base texture's average albedo is read asynchronously and cached per world. While the texture colour loads, the material's base colour is shown. **Distance Field Clipmaps** shows the coverage of the composite field including Terrain. Gaps are visible even where rasterisation draws the object. **Indirect Lighting** shows the indirect diffuse contribution in the surface colour. **Irradiance** shows light before multiplication by albedo, material occlusion and the global Intensity. Exposure of these modes applies to debug only. **History Weight** shows the actual weight of accepted history. Black corresponds to zero. When checking this mode, move the camera and watch where history resets. **Screen Traces** shows the fraction of primary rays that hit along screen depth. White means all accumulated rays hit visible geometry.

**Distance Field Coverage** checks the SDF at the opaque surface from the depth buffer. Green means the field surface matches the pixel and the owner when rasterisation provides its ID. Orange marks a mismatch in field position or owner ID, including when another LOD is substituted. Red means no suitable field nearby. Cyan marks Terrain with trace data. All three field diagnostics run at the camera's full resolution. Coverage and screen hit matching use the owner map written during this camera's visibility resolve before shadows are built.

## Lighting

With GI enabled, opaque deferred lighting gets sky light through rays that left the traced scene. The primary hit is searched along the screen depth hierarchy with a check of the source depth and world-space position. The segment to the screen candidate is tested against mesh fields, clipmaps and Terrain. The nearest intersection determines the bounce surface. An opaque back side blocks the ray. Visible leaves and branches can block the ray or reflect light with their G-buffer colour. Editing a material updates its entry in the buffer. Instances hold references to the material table, and moving an instance changes BVH leaf bounds and uploads only the changed ranges to the GPU. Bulk loading can merge additions into a single tree rebuild. MeshRenderer registration and instance activation after cluster loading share the frame budget. The tree update interval and clipmap limits are configured in GRRP Asset under Geometry.

For materials without export, the off-screen bounce uses the linear tint of the first opaque material, accounting for `_Metallic`. In **Distance Field** and reflections, the material of the selected slot uses an albedo estimate from its main texture. Two-sidedness when searching for an intersection is determined by field properties, while when lighting a hit it is taken from the selected material.

### Custom mesh materials

The `GRRPSdfSurface` pass submits average diffuse colour, HDR emission and foliage parameters to the shared SDF table. When material indices are present, GI and reflections read the data of the submesh the ray hit. Data comes from `GRRPSurface` with its textures and keywords. Probes are weighted by coverage for `_ALPHATEST_ON`. The result is cached asynchronously per material and per world; until ready, an estimate from regular material properties is used.

Add the pass to the SubShader after the shared `HLSLINCLUDE` block that includes `Core.hlsl` and the material's `GRRPSurface` implementation. With alpha test, the same implementation provides `GRRPAlphaCutoff()`.

```shaderlab
Pass
{
    Name "GRRPSdfSurface"
    Tags { "LightMode" = "GRRPSdfSurface" }
    Cull Off
    ZTest Always
    ZWrite Off

    HLSLPROGRAM
    #pragma vertex GRRPSdfSurfaceVert
    #pragma fragment GRRPSdfSurfaceFrag
    #include "Assets/GRRP/ShaderLibrary/SdfSurface.hlsl"
    ENDHLSL
}
```

Export evaluates the average response over the UV range 0 to 1 with a fixed view direction and white vertex colour. The baked field still describes triangles, so the alpha cutout pattern, vertex deformation and normal map normals are available in the on-screen rasterised pass. Off-screen, the ray sees the field approximation with the geometric normal. Glass transparency and refraction are drawn by the forward shader. Terrain uses a separate `GRRPAlbedo` export.

The surface cache is updated with sparse deferred lighting pixels. It stores emission, diffuse direct light and part of the accumulated indirect light for further bounces. Before reading, the surface identifier, plane distance, normal and record age are verified. Without a record, hit lighting is computed with a visibility check for sky, sun and the selected local light. A short screen trace is also used for visible occluders between the hit and the light.

For Foliage materials, the share of light reflected from the back side on a bounce is set by Translucency. Light is visibility-tested from the side of the leaf it arrives from. The reflected and transmitted shares are distributed within a single bounce. For hits on visible geometry, GI uses the sun shadow maps where there is coverage. Other hits are tested with a ray. Sun and sky multipliers apply to their indirect contribution.

The regular shadow maps keep drawing direct sun shadows. For trees planted through Terrain, the shadow casting flag is taken from the prototype's MeshRenderer. For direct local lights, the opaque pass tests mesh fields.

Terrain participates in tracing through its existing height map. When it updates, GRRP builds a height upper-bound hierarchy and a low-resolution albedo cache for off-screen hits. Terrain geometry appears in Distance Field mode, and its light contribution in Indirect Lighting. Terrain colour accounts for each Terrain Layer's diffuse remap range and the texel centres of the splat map. Custom Terrain shaders without a GRRPAlbedo pass use neutral albedo for off-screen hits. Height map tracing uses the Terrain set already supported by the GRRP atlas.

Mesh fields are baked at import from bounds size in local units. The long side gets 24 to 64 voxels including padding, and short axis sizes are chosen with the same step. Format is R8. The target step is 0.18 units, within the chosen grid size. The editor gradually upgrades fields of the previous version in the catalog. Until upgraded, the old 24³ field is still read. Fields are stored in `Assets/GRRPGenerated/DistanceFields`, referenced from `Assets/GRRPGenerated/Resources/GRRPProject/GeometryCatalog.asset`. On upgrade, the old catalog is moved there automatically. References from the catalog pull the fields into the Player.

SDF is registered by the scene's original MeshRenderers. Fields are available while clusters load and during regular rasterisation. When an imported mesh without a record is detected, the editor restores the reference to an already baked field or queues the mesh for baking. If Unity creates a mesh copy in Play Mode, the field can be reused when vertices, indices, sections and bounds match. For a LODGroup, the first level is chosen whose fields are ready for all of its opaque meshes in the camera mask. Without a complete level, the first level with usable fields is used.

Fields are shared between instances of one mesh. The tree covers the trace area plus headroom for camera motion. The headroom size depends on the GI distance, capped at 768 m. On large camera movement, whole instance groups outside the area are discarded using their saved bounds. Moving an object updates its leaf and node bounds without a rebuild. The tree serves the near ray segment of length Mesh Trace Distance. Over the remaining distance the ray reads six nested 64³ clipmaps. With Far Field Distance 256, the nearest-level cell is 0.25 m. Visibility rays from bounce points traverse mesh fields only for the first metre, and the sun at those points is taken from shadow maps when they cover it. New and changed pages are filled in batches, starting with the nearest pages of the detailed levels. The number of pages, visited nodes and candidates per frame is limited. A dense page may take several frames. A page is available for tracing once complete and may leave a temporary gap in far GI before that. A page holds distances and surface references for bounce colour estimation. When the camera moves, new pages are filled with geometry. When objects are added while existing surface indices are preserved, only affected pages are re-baked. If indices changed, pages are rebuilt from scratch. Baking also covers triangle edges, and near tracing accounts for thin-surface sampling error. Far from visible geometry, thin details, alpha masks and GRRP assemblies stay approximate. Transparent materials use the existing forward pass.

## Denoising and upscaling

Each block can hold two probes. The first represents an opaque surface, the second a material with the Foliage model. So the background does not push the leaf out of accumulation. Ray directions over foliage are distributed on both sides. Changing the leaf side is allowed in the history check. The previous frame's sample can suggest a position for a new ray if foliage of similar depth is still visible at that position.

The temporal pass normalises geometrically valid history samples. In blocks with thin geometry, an extra neighbour search recovers history at partial coverage. Weight grows with the number of accumulated frames up to the set limit. History stores a variance estimate of log luminance and near-hit statistics. Clamping requires several consistent neighbours and is relaxed for leaves. À-trous accounts for light uncertainty and occluder proximity. Distant samples are discarded if foreground geometry is visible between them and the centre probe.

At step 4 and internal resolution 1920×1080, the denoise targets take about 20 MiB per camera. The depth hierarchy starts at half resolution. The surface cache takes 4 MiB when enabled. The second probe appears in blocks where both surface types are found. Saved Volume values keep working.

Parts of the pass appear in the GPU Profiler as GRRP Global Illumination Trace, Temporal and Atrous. Upsampling and direct light visibility checks are part of deferred lighting.

CameraEffect implementations are plugged in through CameraRenderer.m_Effects. BeforeLighting receives the G-buffer and ready shadows. BindLighting binds inputs to the deferred core. AfterLighting receives the lit HDR target before sky and transparency. Each effect manages its camera resources through Dispose.

## Ambient Occlusion

**Add Override → Lighting → Ambient Occlusion** enables GTAO. The component is added to the standard GRRP profile automatically. The pass searches horizons on both sides of screen depth slices and integrates the visible part of the hemisphere around the surface normal.

| Parameter | Default | Purpose |
| --- | --- | --- |
| Enabled | Yes | Enables GTAO for opaque geometry |
| Intensity | 1 | GTAO strength in the selected mode |
| Radius | 0.5 | Search radius for occluding geometry in world units |
| Mode | Overlay | Overlay darkens the lit opaque surface. GI Injection applies GTAO only to indirect light |
| Half Resolution | Yes | Initial trace mode. Full resolution preserves more fine detail |
| Slices / Steps | 2 / 4 | Number of slices and depth samples on each side |
| Temporal Weight | 0.94 | Upper bound of valid history weight after warm-up. At 0 the current sample is used |
| Temporal Clamp | 0.25 | Strength of the history correction when several consistent neighbours exist. At 0 the correction is disabled |
| Filter Radius | 1 | Spatial filter radius in AO samples. At 0 the filter is disabled |
| Debug View | None | Occlusion shows the applied occlusion including the sun. History Weight shows the actual history weight |

Reprojection and upscaling use the normal and surface position data shared with GI. At half resolution the front surface of the block is taken, then the result is upscaled with rejection of incompatible surfaces. History normalises valid samples only and accumulates weight with age. The spatially filtered result is used in the frame, while history stores the original accumulation. In Overlay mode GTAO is applied over direct and indirect light before fog. Emission keeps its original brightness. GI Injection applies GTAO to the indirect lighting result or to ambient if Global Illumination is disabled. Surfaces fully lit by the sun get unit visibility in both modes. In penumbra AO ramps up smoothly. The sun mask is applied after AO accumulation, so a moving shadow leaves no trace in GTAO history. Horizons are computed from the geometric normal from depth, and points on the tangent plane are excluded from occluders. Both modes use one GTAO result and its history. Indirect light with GI Injection includes GTAO applied in the Indirect Lighting debug view. The profiler shows GRRP GTAO Horizons, Temporal and Filter.
