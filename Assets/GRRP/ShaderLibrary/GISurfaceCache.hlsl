#ifndef GRRP_GI_SURFACE_CACHE_INCLUDED
#define GRRP_GI_SURFACE_CACHE_INCLUDED

struct GISurfaceTexel
{
    float3 position;
    uint stamp;
    uint normal;
    uint radianceRG;
    uint radianceB;
    uint owner;
};

StructuredBuffer<GISurfaceTexel> _GISurfaceCache;
RWStructuredBuffer<GISurfaceTexel> _GISurfaceCacheWrite;
float4 _GISurfaceCacheConfig; // capacity, sun bounce scale
static const uint kGIUnknownOwner = 0xffffffffu;
static const uint kGISurfaceCacheMaxAge = 256u;
static const uint kGISurfaceCacheMaxLevel = 8u;
static const float kGISurfaceCacheBaseCell = 0.25;

uint GISurfaceFace(float3 normal)
{
    float3 a = abs(normal);
    if (a.x >= a.y && a.x >= a.z) return normal.x >= 0.0 ? 0u : 1u;
    if (a.y >= a.z) return normal.y >= 0.0 ? 2u : 3u;
    return normal.z >= 0.0 ? 4u : 5u;
}

uint GISurfaceCacheLevel(float3 position)
{
    float dist = length(position - _GRRPCameraOrigin);
    return min((uint)max(0.0, ceil(log2(max(dist, 1e-3) / (kGISurfaceCacheBaseCell * 32.0)))), kGISurfaceCacheMaxLevel);
}

float GISurfaceCacheCellSize(uint level)
{
    return kGISurfaceCacheBaseCell * exp2((float)level);
}

uint GISurfaceCellAtLevel(float3 position, uint level, float3 normal)
{
    float size = GISurfaceCacheCellSize(level);
    uint3 cell = asuint((int3)floor(position / size));
    uint face = GISurfaceFace(normal) | (level << 3);
    uint key = cell.x * 0x9e3779b9u ^ cell.y * 0x85ebca6bu ^ cell.z * 0xc2b2ae35u ^ face * 0x27d4eb2du;
    key ^= key >> 16;
    key *= 0x7feb352du;
    key ^= key >> 15;
    return key & ((uint)_GISurfaceCacheConfig.x - 1u);
}

uint GISurfaceCell(float3 position, float3 normal)
{
    return GISurfaceCellAtLevel(position, GISurfaceCacheLevel(position), normal);
}

uint GIPackNormal(float3 normal)
{
    float2 encoded = GRRPEncodeNormal(normal);
    return f32tof16(encoded.x) | (f32tof16(encoded.y) << 16);
}

float3 GIUnpackNormal(uint packed)
{
    return GRRPDecodeNormal(float2(f16tof32(packed), f16tof32(packed >> 16)));
}

bool TryGISurfaceCacheLevel(float3 position, uint level, float3 normal, uint owner, out float3 radiance)
{
    radiance = 0.0;
    GISurfaceTexel entry = _GISurfaceCache[GISurfaceCellAtLevel(position, level, normal)];
    uint age = ((uint)GRRPFrameIndex() + 1u) - entry.stamp;
    if (entry.stamp == 0u || age == 0u || age > kGISurfaceCacheMaxAge)
        return false;
    // Enforce exact owner match when both are known, while allowing off-screen SDF/clipmap hits
    // (kGIUnknownOwner) to match by world-space cell, normal, and plane agreement.
    if (owner != kGIUnknownOwner && entry.owner != kGIUnknownOwner && entry.owner != owner)
        return false;
    float3 previousNormal = GIUnpackNormal(entry.normal);
    if (dot(normal, previousNormal) < 0.85)
        return false;
    float cellSize = GISurfaceCacheCellSize(level);
    float3 delta = position - entry.position;
    float maxDist = cellSize * 0.9;
    if (abs(dot(delta, normal)) > cellSize * 0.22 || dot(delta, delta) > maxDist * maxDist)
        return false;
    radiance = float3(f16tof32(entry.radianceRG), f16tof32(entry.radianceRG >> 16), f16tof32(entry.radianceB));
    return all(isfinite(radiance));
}

bool TryGISurfaceCache(float3 position, float3 normal, uint owner, out float3 radiance)
{
    radiance = 0.0;
    if (_GISurfaceCacheConfig.x <= 0.0)
        return false;
    uint level = GISurfaceCacheLevel(position);
    if (TryGISurfaceCacheLevel(position, level, normal, owner, radiance))
        return true;
    if (level < kGISurfaceCacheMaxLevel && TryGISurfaceCacheLevel(position, level + 1u, normal, owner, radiance))
        return true;
    return false;
}

bool GISurfaceCachePixel(uint2 pixel)
{
    // Populate 1/4 of visible screen pixels per frame (full coverage every 4 frames).
    uint phase = (uint)GRRPFrameIndex() & 3u;
    return _GISurfaceCacheConfig.x > 0.0 && all((pixel & 1u) == uint2(phase & 1u, phase >> 1));
}

void WriteGISurfaceCacheLevel(float3 position, uint level, float3 normal, uint owner, float3 radiance, float blend)
{
    uint slot = GISurfaceCellAtLevel(position, level, normal);
    uint stamp = (uint)GRRPFrameIndex() + 1u;
    uint locked;
    InterlockedExchange(_GISurfaceCacheWrite[slot].stamp, stamp, locked);
    if (locked == stamp)
        return;

    if (locked != 0u)
    {
        uint age = stamp - locked;
        if (age <= kGISurfaceCacheMaxAge)
        {
            GISurfaceTexel prev = _GISurfaceCacheWrite[slot];
            float3 prevNormal = GIUnpackNormal(prev.normal);
            float cellSize = GISurfaceCacheCellSize(level);
            float3 delta = position - prev.position;
            float maxDist = cellSize * 0.9;
            bool ownerCompatible = owner == kGIUnknownOwner || prev.owner == kGIUnknownOwner || prev.owner == owner;
            if (ownerCompatible && dot(normal, prevNormal) >= 0.85 &&
                abs(dot(delta, normal)) <= cellSize * 0.22 && dot(delta, delta) <= maxDist * maxDist)
            {
                float3 oldRadiance = float3(f16tof32(prev.radianceRG), f16tof32(prev.radianceRG >> 16), f16tof32(prev.radianceB));
                if (all(isfinite(oldRadiance)))
                    radiance = lerp(oldRadiance, radiance, blend);
            }
        }
    }

    uint3 packed = f32tof16(clamp(radiance, 0.0, 65000.0));
    GISurfaceTexel entry;
    entry.position = position;
    entry.stamp = stamp;
    entry.normal = GIPackNormal(normal);
    entry.radianceRG = packed.x | (packed.y << 16);
    entry.radianceB = packed.z;
    entry.owner = owner;
    _GISurfaceCacheWrite[slot] = entry;
}

void WriteGISurfaceCache(float3 position, float3 normal, uint owner, float3 radiance)
{
    if (_GISurfaceCacheConfig.x <= 0.0 || any(!isfinite(radiance)))
        return;
    uint level = GISurfaceCacheLevel(position);
    WriteGISurfaceCacheLevel(position, level, normal, owner, radiance, 0.25);
    if (level < kGISurfaceCacheMaxLevel && (((uint)GRRPFrameIndex()) & 3u) == 0u)
        WriteGISurfaceCacheLevel(position, level + 1u, normal, owner, radiance, 0.15);
}

#endif
