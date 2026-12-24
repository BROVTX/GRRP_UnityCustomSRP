# Cluster Tessellation in the Visibility Buffer

**English** | [Русский](Tessellation.ru.md)

Tessellation applies to opaque and alpha-tested GRRP/Lit materials.
Enable **Tessellation**, pick a **Height Map** and set **Height
Amplitude** in mesh-local units. **Height Center** sets the zero-displacement
point. The map is read via UV0 with its Tiling and Offset. Import the
map in linear space with sRGB disabled.

The path targets the standard GRRP Native cluster backend in D3D12.
The source mesh is registered in the geometry catalog and streamed as regular
GRRP clusters. In the editor, the existing Auto Bake prepares the
missing base clusters. Displaced surfaces and micro-triangles are
built per frame on the GPU. No pre-baking is required.

## Rasterisation and LOD

1. The GPU runs the usual LOD selection and cluster culling. Eligible
   clusters with a height map get their own range in the visibility list.
2. Compute builds a compact indirect patch list. Long edges
   are first split by powers of two. Edge points of nested grids
   snap to a shared edge lattice in both adjacent triangles.
   Degenerate sub-patches are discarded on the GPU before a descriptor is reserved.
   For the rest, an AABB is computed with headroom for displacement and shadow
   raster offset. Sub-patches outside the frustum or fully behind an occluder are
   excluded from the indirect draw. With occlusion culling enabled, patches
   use the intermediate HZB of the current frame. This HZB keeps the
   real gaps in foliage. In shadow maps a frustum test is applied.
3. Hardware hull and domain stages split patches by screen-space edge
   length with fractional_odd factors, filter the height map and displace
   vertices. The factor accounts for world-space edge length and the depth of the nearer
   endpoint, so the base edge keeps its detail at grazing angles. Resolve gets the original base triangle ID
   and extra data to interpolate it on the displaced surface.
4. Rasterisation writes depth and the Visibility Buffer before Classify. GRRPResolve
   reconstructs UVs, their gradients, the normal and the position for motion vectors.
   The extra MRT is R32G32_UInt. It stores two 12-bit barycentrics,
   the normal in oct encoding, gradients with a shared exponent and the
   side flag. At 3840 × 2160 the buffer takes 63.3 MiB. UV interpolation error
   depends on the base triangle length and its UV span.
   Compression does not change depth or base cluster decoding.

The **Geometry → Tessellation Edge Pixels** parameter sets the target edge
length in render pixels. The default is 1. With distance, a smaller
screen size automatically lowers the grid density. Displacement
fades out as its height drops below a pixel. A fully
sub-pixel object returns to the regular cluster raster.

The split factor is capped at 63 segments per hardware patch. Pre-splitting
covers edges larger than that limit. The descriptor budget
limits pre-split density across the view. If the list of
8192 tessellated clusters fills up, the following clusters are drawn with
the regular raster. On UV seams and material boundaries, matching displaced
edges require compatible heights and normals.

Copies of height sources are reused in a shared atlas with mip levels.
The slice size is 512 × 512, at most 128 unique maps per world. When
slices run out, regular geometry is used. The atlas is refreshed when the
source or its revision changes.

## Verification

In Scene or Game View, add a Plane or Quad with a large height map
pattern. Wait for the base clusters to become ready. In the Frame Debugger, the
Visibility draw of material Hidden/GRRP/ClusterTessellation must come before
Classify and GRRPResolve. Zooming out fades the geometric relief
gradually. The GPU Profiler shows GRRP Tessellation Patch Cull and GRRP
Tessellation Raster. In a GPU capture, the GRRP Tessellation Draw Args and
Candidate Count buffer holds the sub-patch count before displacement culling at offset 16
bytes, and the count dispatched to raster after culling at offset 4 bytes.

## Debug and shadows

The parameters live in GRRP Asset → Geometry. Tessellation enables the main
pass and is on by default. Tessellation Debug and Tessellation Shadows
are off by default. The first toggle adds micro-triangles to the
debug views. The second allows shadows from displaced geometry to be cast.
With Tessellation Shadows off, objects cast regular shadows
from base clusters using the shadow technique selected in the asset.


- Triangles, including Lit, shows every micro-triangle in a solid colour from
  the regular triangle palette. In this mode the interpolation buffer expands to
  R32G32B32A32_UInt to store the ID without losing lighting data. For inspection,
  temporarily set Tessellation Edge Pixels to 4–8. Lit colours are stored before
  shadow cluster selection.
- Triangle Density estimates the number of visible micro-triangles in an 8×8 tile.
  A 12-bit hash is used, so rare collisions are possible.
- Raster Path highlights cluster tessellation in cyan. Overdraw includes
  fragments of the hardware tessellation pass.
- Shadows of tessellated clusters are built with displacement in cascades and
  local light maps. Density depends on the shadow texel size.
  Displacement amplitude does not fade when the shadow map resolution drops.
- In Virtual Shadow Maps mode, regular clusters are written to the VSM, while
  tessellated materials are written to cascades. During lighting the contribution of both sets
  is combined. This avoids a double silhouette from the base and displaced
  surfaces. For the sun with DXR and cluster tessellation active,
  the same raster mode is used. DXR geometry and distance fields
  stay as the original.
- On a GRRP Native-supported setup, verify in Scene or Game View.
  The material preview uses a separate pass.
