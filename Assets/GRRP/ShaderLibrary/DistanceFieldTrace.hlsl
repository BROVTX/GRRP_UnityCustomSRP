#ifndef GRRP_DISTANCE_FIELD_TRACE_INCLUDED
#define GRRP_DISTANCE_FIELD_TRACE_INCLUDED

#include "Assets/GRRP/ShaderLibrary/RayMath.hlsl"

#define SDF_PAGE_SIZE 8
#define SDF_PAGES_PER_AXIS 8
#define SDF_CLIPMAP_SIZE (SDF_PAGE_SIZE * SDF_PAGES_PER_AXIS)
#define SDF_CLIPMAP_COUNT 6
#define SDF_OWNER_MASK 0xffffffu

struct SdfNode { float4 lo, hi; };
struct SdfSurface
{
    float4 row0, row1, row2;
    float4 size, atlas; // voxel dimensions and world cell size; atlas offset, slice, columns
    int owner;
    uint fallbackMaterial, materialOffset, materialCount;
    uint materialAtlasX, materialAtlasY, materialAtlasSlice, geometryTwoSided; // slice + 1, or zero when absent
};
struct SdfMaterial
{
    float4 albedo, emission, bounceAlbedo; // RGB and foliage flag; RGB and translucency; GI tint
};
StructuredBuffer<SdfNode> _SdfNodes;
StructuredBuffer<SdfSurface> _SdfSurfaces;
Texture2DArray<float> _SdfFields, _SdfMaterialIds;
StructuredBuffer<SdfMaterial> _SdfMaterials;
StructuredBuffer<uint> _SdfMaterialSlots;
int _SdfNodeCount;
float3 _SdfSceneOrigin;
float4 _SdfTraversal; // detailed distance, inverse atlas width, detailed distance of coarse visibility rays
StructuredBuffer<uint> _SdfPages, _SdfVoxels;
float4 _SdfClipmaps[SDF_CLIPMAP_COUNT]; // minimum corner, voxel size
int _SdfClipmapCount;
uint _SdfDebugMask;

float2 FieldUV(float2 xy, uint z, SdfSurface s)
{
    uint columns = (uint)s.atlas.w;
    return (s.atlas.xy + xy + 0.5 + float2(z % columns, z / columns) * s.size.xy) * _SdfTraversal.y;
}

SdfMaterial SdfMaterialAtHit(SdfSurface s, float3 grid)
{
    if (s.materialCount == 0u || s.materialAtlasSlice == 0u)
        return _SdfMaterials[s.fallbackMaterial];
    uint3 p = (uint3)clamp(round(grid), 0.0, s.size.xyz - 1.0);
    uint columns = (uint)s.atlas.w;
    uint2 xy = uint2(s.materialAtlasX, s.materialAtlasY) + p.xy + uint2(p.z % columns, p.z / columns) * (uint2)s.size.xy;
    // R16 UNorm stores the submesh ID as an unsigned 16-bit value.
    uint slot = (uint)round(_SdfMaterialIds.Load(int4(xy, (int)s.materialAtlasSlice - 1, 0)) * 65535.0);
    return _SdfMaterials[_SdfMaterialSlots[s.materialOffset + min(slot, s.materialCount - 1u)]];
}

float3 SdfDiffuse(SdfSurface s, float3 grid)
{
    return SdfMaterialAtHit(s, grid).albedo.rgb;
}

float Field(float3 p, SdfSurface s)
{
    p = clamp(p, 0.0, s.size.xyz - 1.0);
    uint z = (uint)p.z;
    float a = _SdfFields.SampleLevel(sampler_LinearClamp, float3(FieldUV(p.xy, z, s), s.atlas.z), 0);
    float b = _SdfFields.SampleLevel(sampler_LinearClamp, float3(FieldUV(p.xy, min(z + 1u, (uint)s.size.z - 1u), s), s.atlas.z), 0);
    return (lerp(a, b, frac(p.z)) * 255.0 - 128.0) * 0.125;
}

float3 SdfWorldToGrid(SdfSurface s, float3 p)
{
    return mul(float3x3(s.row0.xyz, s.row1.xyz, s.row2.xyz), p) +
        float3(s.row0.w, s.row1.w, s.row2.w) + (s.size.xyz - 1.0) * 0.5;
}

uint SdfPageIndex(int3 page, uint level)
{
    uint3 local = (uint3)page & (SDF_PAGES_PER_AXIS - 1);
    return ((level * SDF_PAGES_PER_AXIS + local.z) * SDF_PAGES_PER_AXIS + local.y) * SDF_PAGES_PER_AXIS + local.x;
}

uint SdfVoxelIndex(uint page, uint3 voxel)
{
    return ((page * SDF_PAGE_SIZE + voxel.z) * SDF_PAGE_SIZE + voxel.y) * SDF_PAGE_SIZE + voxel.x;
}

int SdfCoverageAtPosition(float3 position, int owner)
{
    int coverage = 0;
    uint index = 0;
    [loop]
    while (index < (uint)_SdfNodeCount)
    {
        SdfNode node = _SdfNodes[index];
        if (any(position < node.lo.xyz) || any(position > node.hi.xyz))
        {
            index = (uint)node.lo.w;
            continue;
        }
        index++;
        int leaf = (int)node.hi.w;
        if (leaf < 0)
            continue;
        SdfSurface surface = _SdfSurfaces[leaf];
        float3 grid = SdfWorldToGrid(surface, position);
        bool matches = owner < 0 || surface.owner == owner;
        bool nearField = all(grid >= 0.0) && all(grid <= surface.size.xyz - 1.0) && abs(Field(grid, surface)) <= 1.35;
        if (matches && nearField)
            return 2;
        if (matches || nearField)
            coverage = 1;
    }
    return coverage;
}

int TraceMeshDistanceFields(float3 origin, float3 direction, float maxDistance, bool anyHit,
                            out float closest, out float3 hitGrid, out float footprint)
{
    closest = maxDistance;
    float3 inv = InverseDirection(direction);
    int hit = -1;
    hitGrid = 0;
    footprint = 0;
    uint index = 0;
    [loop]
    while (index < (uint)_SdfNodeCount)
    {
        SdfNode node = _SdfNodes[index];
        float2 box = Interval(node.lo.xyz, node.hi.xyz, origin, inv);
        if (box.y < box.x || box.x >= closest)
        {
            index = (uint)node.lo.w;
            continue;
        }
        index++;
        int leaf = (int)node.hi.w;
        if (leaf < 0 || (_SdfDebugMask & 1u))
            continue;
        SdfSurface s = _SdfSurfaces[leaf];
        float3 o = SdfWorldToGrid(s, origin);
        float3 d = mul(float3x3(s.row0.xyz, s.row1.xyz, s.row2.xyz), direction);
        float2 span = Interval(0, s.size.xyz - 1.0, o, InverseDirection(d));
        float t = max(box.x, span.x);
        float cell = rcp(max(length(d), 1e-6));
        float end = min(min(span.y, box.y), closest);
        bool armed = t > max(0.012, cell * 0.25);
        float previous = 1e3;
        uint steps = (uint)(4.0 * Max3(s.size.x, s.size.y, s.size.z) + 12.0);
        [loop]
        for (uint step = 0; step < steps && t < end; step++)
        {
            float3 p = o + t * d;
            float sdf = Field(p, s);
            if (s.geometryTwoSided != 0u)
                sdf = abs(sdf);
            float expansion = lerp(0.48, 0.96, saturate(t / (3.0 * cell)));
            bool inside = !armed && (sdf < -0.90 || (step > 0u && sdf < -0.40 && previous - sdf > 0.075));
            bool approaching = step > 0u && (previous - sdf) > 0.075;
            bool entering = (armed || (approaching && t > min(0.045, cell * 0.45))) && sdf < expansion;
            if (inside || entering)
            {
                closest = t;
                hitGrid = p;
                hit = leaf;
                footprint = inside ? -cell : cell;
                if (anyHit)
                    return hit;
                break;
            }
            armed = armed || sdf >= 1.05;
            previous = sdf;
            t += max(0.22, (abs(sdf) - 0.45) * 0.70) * cell;
        }
    }
    return hit;
}

int TraceGlobalDistanceField(float3 origin, float3 direction, float start, float maxDistance, out float closest, out float3 hitGrid, out float footprint,
                             uint maxSteps = 384u)
{
    closest = maxDistance;
    hitGrid = 0;
    footprint = 0;
    float3 inv = InverseDirection(direction);
    float2 spans[SDF_CLIPMAP_COUNT];
    [unroll]
    for (int spanIndex = 0; spanIndex < SDF_CLIPMAP_COUNT; spanIndex++)
    {
        float4 clipmap = _SdfClipmaps[spanIndex];
        spans[spanIndex] = Interval(clipmap.xyz, clipmap.xyz + clipmap.w * SDF_CLIPMAP_SIZE, origin, inv);
    }
    float2 outer = spans[SDF_CLIPMAP_COUNT - 1];
    float end = min(maxDistance, outer.y);
    float t = max(start, outer.x) + 1e-4;
    float boundary = t;
    uint activeClipmap = SDF_CLIPMAP_COUNT - 1;
    float cell = 0.0, pageSize = 0.0;
    float3 clipMin = 0.0;
    int3 startPage = 0;
    uint cachedPage = 0xffffffffu;
    bool resident = false;
    [loop]
    for (uint step = 0; step < maxSteps && t < end; step++)
    {
        // Between clipmap entries and exits, the finest covering level is constant.
        // Reuse its addressing until the existing march actually crosses a boundary.
        [branch]
        if (t >= boundary)
        {
            activeClipmap = SDF_CLIPMAP_COUNT - 1;
            boundary = end;
            [unroll]
            for (uint i = 0; i < SDF_CLIPMAP_COUNT - 1; i++)
            {
                float2 span = spans[i];
                if (span.y <= max(span.x, t))
                    continue;
                if (span.x <= t)
                {
                    activeClipmap = i;
                    boundary = min(boundary, span.y);
                    break;
                }
                boundary = min(boundary, span.x);
            }
            clipMin = _SdfClipmaps[activeClipmap].xyz;
            cell = _SdfClipmaps[activeClipmap].w;
            pageSize = cell * SDF_PAGE_SIZE;
            // Use the same integer lattice on both sides of a wrapped page.
            startPage = (int3)round(clipMin / pageSize);
        }

        float3 position = origin + t * direction;
        int3 voxel = clamp((int3)floor((position - clipMin) / cell), 0, SDF_CLIPMAP_SIZE - 1);
        int3 pageCoordinate = startPage + voxel / SDF_PAGE_SIZE;
        uint page = SdfPageIndex(pageCoordinate, activeClipmap);
        [branch]
        if (page != cachedPage)
        {
            cachedPage = page;
            resident = _SdfPages[page] != 0;
        }
        if (!resident)
        {
            float3 pageMin = (float3)pageCoordinate * pageSize;
            float exit = Interval(pageMin, pageMin + pageSize, origin, inv).y;
            t = min(boundary, max(t + 1e-4, exit)) + max(1e-4, cell * 1e-4);
            continue;
        }

        uint packed = _SdfVoxels[SdfVoxelIndex(page, (uint3)voxel & (SDF_PAGE_SIZE - 1))];
        float d = (packed >> 24) * (2.0 / 255.0);
        uint owner = packed & SDF_OWNER_MASK;
        if (owner != SDF_OWNER_MASK && d < 0.62)
        {
            closest = t;
            footprint = cell;
            hitGrid = SdfWorldToGrid(_SdfSurfaces[owner], position);
            return (int)owner;
        }
        t = min(boundary, t + max(0.35, d - 0.87) * cell) + max(1e-4, cell * 1e-4);
    }
    return -1;
}

int GRRPTraceDistanceField(float3 origin, float3 direction, float maxDistance, bool anyHit,
                           out float closest, out float3 hitGrid, out float footprint,
                           float detailDistance, uint globalSteps)
{
    float3 relative = origin - _SdfSceneOrigin;
    bool clipmaps = _SdfClipmapCount > 0 && _SdfNodeCount > 0;
    float detailed = clipmaps ? min(maxDistance, detailDistance) : maxDistance;
    int hit = TraceMeshDistanceFields(relative, direction, detailed, anyHit, closest, hitGrid, footprint);
    if (hit >= 0 || !clipmaps || detailed >= maxDistance)
        return hit;
    return TraceGlobalDistanceField(relative, direction, detailed, maxDistance, closest, hitGrid, footprint, globalSteps);
}

int GRRPTraceDistanceField(float3 origin, float3 direction, float maxDistance, bool anyHit,
                           out float closest, out float3 hitGrid, out float footprint)
{
    return GRRPTraceDistanceField(origin, direction, maxDistance, anyHit, closest, hitGrid, footprint, _SdfTraversal.x, 384u);
}

bool GRRPDistanceFieldOccluded(float3 origin, float3 direction, float maxDistance)
{
    float distance, footprint;
    float3 grid;
    return GRRPTraceDistanceField(origin, direction, maxDistance, true, distance, grid, footprint) >= 0;
}

// Visibility from secondary hit points, where lighting only feeds a diffuse bounce:
// a short exact section near the origin, then the merged clipmaps with a fixed step budget.
bool GRRPDistanceFieldOccludedCoarse(float3 origin, float3 direction, float maxDistance)
{
    float distance, footprint;
    float3 grid;
    return GRRPTraceDistanceField(origin, direction, maxDistance, true, distance, grid, footprint, _SdfTraversal.z, 160u) >= 0;
}

float3 GRRPDistanceFieldNormal(SdfSurface s, float3 hitGrid, float3 direction)
{
    float3 grad = float3(
        Field(hitGrid + float3(1,0,0), s) - Field(hitGrid - float3(1,0,0), s),
        Field(hitGrid + float3(0,1,0), s) - Field(hitGrid - float3(0,1,0), s),
        Field(hitGrid + float3(0,0,1), s) - Field(hitGrid - float3(0,0,1), s));
    float3 n = grad.x * s.row0.xyz + grad.y * s.row1.xyz + grad.z * s.row2.xyz;
    return dot(n,n) > 1e-12 ? normalize(n) : -direction;
}

#endif
