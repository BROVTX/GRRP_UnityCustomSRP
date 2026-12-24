# Hardware Ray Tracing

**English** | [Русский](RayTracing.ru.md)

GRRP traces triangles through DXR inline ray queries (DXR 1.1, Direct3D 12). A GPU with inline ray tracing support is required. Without it, GI switches to Software and shadows switch to Virtual Shadow Maps. The GRRP Asset and Volume inspectors show a warning about this.

- **GI**: Volume → Lighting → Global Illumination → **Tracing → Hardware**.
- **Shadows**: GRRP Asset → Shadows → **Technique → Ray Traced**.

Both effects share one acceleration structure per frame, common to all cameras.

## Geometry

For each mesh a `RayTracingGeometry` asset is pre-baked into `Assets/GRRPGenerated/RayTracing`, referenced from the GRRP geometry catalog. The asset contains:

- a mesh for the BLAS. If the triangle count exceeds **Proxy Triangle Budget** (default 250,000), it is a proxy cut from the cluster DAG via `GRRPBuilder lodcut`. Foliage in the proxy stays as alpha-tested cards. Meshes within the budget are traced as-is;
- packed hit attributes: octahedral normal and UV, 8 bytes per vertex, plus indices.

On load, attributes are only copied into a shared GPU pool, so preparation is fast. In the editor, missing geometry is baked automatically in the background when an RT effect requests it (**Bake Automatically**). Large meshes are cut one at a time in a separate process. Changing the source mesh or the budget triggers a re-bake. **Tools → GRRP → Bake Ray Tracing Geometry** bakes everything for the open scenes. A player build bakes what is missing if the GRRP Asset or any Volume Profile uses RT.

Identical instances of one geometry (Terrain trees, MegaPlants assemblies) are added to the structure as a single instanced group. A forest of thousands of trees builds one BLAS per view. Regular MeshRenderers are added individually, and moving one updates only the instance transform. The object set is rebuilt on structural scene changes, not on cluster streaming. LOD0 is used; transparent materials do not participate.

Cutout materials are tested against the GRRP alpha mask atlas, so any shader with a GRRPResolve pass works without a separate RT pass. Albedo at the hit point comes from a 64×64 material atlas taking the base texture tiling into account. Terrain is still intersected through its height map.

## GI in Hardware mode

Probes, bounce point lighting, the surface cache, foliage and denoising are the same as in Software. The scene queries differ: the primary ray follows triangles up to **Ray Length**, and sun, sky and light visibility from the bounce point is tested with rays against the same triangles. Both modes use screen hits with a visibility check against their own scene structure. For a matched surface, position, material and ID come from the G-buffer, including when reading the bounce cache. For off-screen materials, Hardware GI uses the same diffuse factor as Software, including the GRRPSdfSurface pass result. Rays start outside the receiver neighbourhood (2 cm or two pixels of projection), because the proxy differs from the rasterised surface. Contact is preserved by GTAO.

| Parameter | Default | Purpose |
| --- | --- | --- |
| Rays per Probe | 2 | Rays per probe per frame, 1 to 64 |
| Ray Length | 256 | Maximum ray length. A ray that exits gets sky light |
| Bounce Distance | 12 | Reach of a hit that can produce a bounce |
| Surface Cache, Pixel Spacing | | As in Software |
| Temporal Weight, Temporal Clamp, Filter Radius | | Shared denoiser |

Screen Trace Distance is available in both modes. Distance field settings and their debug views are hidden in Hardware mode. Debug: Indirect Lighting, Irradiance, History Weight, **Ray Traced Hit Normals** and **Ray Traced Hit Albedo** (normal and albedo of the probe's first hit, misses are black).

## BVH view

In GRRP Asset → Debug → Debug View pick **BVH Normals** or **BVH Albedo**. Rays from the camera show the nearest triangles from the DXR acceleration structure with alpha testing. The first mode shows interpolated normals in world space, the second shows base colour from the RT atlas. Misses are black. The modes are available regardless of the GI setting in the Volume.

## Ray Traced shadows

For each pixel of the main directional light, **Rays per Pixel** rays are cast towards the sun disc of radius **Sun Angular Radius**, with alpha testing, up to **Max Ray Distance**. The average blocker distance sets the penumbra width for the filter. The denoiser is shared with PCSS and SMRT: temporal accumulation by position and normal, and a spatial filter whose radius follows the penumbra width. Shadow maps are kept as a light fallback for transparency and fog: two cascades of 1024, camera-centred and cached. The map settings are hidden in this mode.

## Spatial shadow filter

The world-space penumbra width is converted to pixels by depth. On a surface tilted towards the camera, a screen-space step covers a large distance along the slope, and the penumbra got blurred. Now the neighbour weight depends on its world-space distance along the surface relative to the penumbra width. The kernel narrows along the slope and keeps its width across it, and neighbours across a depth discontinuity are discarded. The rule applies to PCSS, SMRT and Ray Traced.

## Profiler and verification

Passes: **GRRP Ray Tracing Build**, **GRRP Global Illumination Ray Traced**, **GRRP Ray Traced Shadow Samples**. The test `GRRP.Editor.GRRPRayTracingTest.Run` in batchmode bakes the test scene forest, saves frames and debug views into `Logs/grrp_ray_tracing`, and compares modes with interleaved measurements.

Limitations: vertex deformation (future wind) will require updatable BLAS. Local light shadows in Hardware GI mode are not traced through distance fields.
