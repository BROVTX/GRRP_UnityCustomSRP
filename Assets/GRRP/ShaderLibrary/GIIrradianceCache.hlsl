#ifndef GRRP_GI_IRRADIANCE_CACHE_INCLUDED
#define GRRP_GI_IRRADIANCE_CACHE_INCLUDED

// World-space irradiance cache populated from the screen probes in Temporal and read by
// bounce tracing (multi-bounce GI), Temporal cold-start warm-up, and IndirectLighting upsampling.
// Cells double in size with distance from the camera and fall back to the next coarser level on miss.
//
// Entry: x = key check (never 0), yz = f16 radiance, w = frame stamp + 1.
RWStructuredBuffer<uint4> _GIIrradianceCache;
float4 _GIIrradianceCacheConfig; // capacity (0 disables), level 0 cell size, max age in frames, blend

static const uint kGIIrradianceCacheMaxLevel = 12u;

uint GIIrradianceHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

uint GIIrradianceCacheLevel(float3 relativePosition)
{
    float cellSize = _GIIrradianceCacheConfig.y;
    float distance = length(relativePosition);
    return min((uint)max(0.0, ceil(log2(max(distance, 1e-3) / (cellSize * 32.0)))), kGIIrradianceCacheMaxLevel);
}

uint GIIrradianceCacheSlotAtLevel(float3 worldPosition, uint level, float3 normal, bool foliage, out uint check)
{
    float size = _GIIrradianceCacheConfig.y * exp2((float)level);
    int3 cell = (int3)floor(worldPosition / size);
    float3 axis = abs(normal);
    uint face = foliage ? 6u : axis.x >= max(axis.y, axis.z) ? (normal.x < 0.0 ? 0u : 1u) :
        axis.y >= axis.z ? (normal.y < 0.0 ? 2u : 3u) : (normal.z < 0.0 ? 4u : 5u);
    uint key = GIIrradianceHash((uint)cell.x * 0x9e3779b9u ^ GIIrradianceHash((uint)cell.y * 0x85ebca6bu ^
        GIIrradianceHash((uint)cell.z * 0xc2b2ae35u ^ (face | (level << 3)))));
    check = GIIrradianceHash(key ^ 0x68e31da4u) | 1u;
    return key & ((uint)_GIIrradianceCacheConfig.x - 1u);
}

uint GIIrradianceCacheSlot(float3 worldPosition, float3 relativePosition, float3 normal, bool foliage, out uint check)
{
    return GIIrradianceCacheSlotAtLevel(worldPosition, GIIrradianceCacheLevel(relativePosition), normal, foliage, check);
}

bool GIIrradianceCacheEnabled()
{
    return _GIIrradianceCacheConfig.x > 0.0;
}

float3 GIUnpackIrradiance(uint4 entry)
{
    return float3(f16tof32(entry.y), f16tof32(entry.y >> 16), f16tof32(entry.z));
}

bool GIIrradianceCacheFresh(uint4 entry, uint check)
{
    uint age = ((uint)GRRPFrameIndex() + 1u) - entry.w;
    return entry.x == check && entry.w != 0u && age <= (uint)_GIIrradianceCacheConfig.z;
}

void WriteGIIrradianceCacheLevel(float3 worldPosition, uint level, float3 normal, bool foliage, float3 irradiance, float blend)
{
    uint check;
    uint slot = GIIrradianceCacheSlotAtLevel(worldPosition, level, normal, foliage, check);
    uint4 entry = _GIIrradianceCache[slot];
    if (GIIrradianceCacheFresh(entry, check))
        irradiance = lerp(GIUnpackIrradiance(entry), irradiance, blend);
    uint3 packed = f32tof16(clamp(irradiance, 0.0, 65000.0));
    _GIIrradianceCache[slot] = uint4(check, packed.x | (packed.y << 16), packed.z, (uint)GRRPFrameIndex() + 1u);
}

void WriteGIIrradianceCache(float3 worldPosition, float3 relativePosition, float3 normal, bool foliage, float3 irradiance)
{
    if (!GIIrradianceCacheEnabled() || any(!isfinite(irradiance)))
        return;
    uint level = GIIrradianceCacheLevel(relativePosition);
    WriteGIIrradianceCacheLevel(worldPosition, level, normal, foliage, irradiance, _GIIrradianceCacheConfig.w);
    if (level < kGIIrradianceCacheMaxLevel)
        WriteGIIrradianceCacheLevel(worldPosition, level + 1u, normal, foliage, irradiance, _GIIrradianceCacheConfig.w * 0.5);
}

bool TryGIIrradianceCacheLevel(float3 worldPosition, uint level, float3 normal, bool foliage, out float3 irradiance)
{
    uint check;
    uint4 entry = _GIIrradianceCache[GIIrradianceCacheSlotAtLevel(worldPosition, level, normal, foliage, check)];
    if (!GIIrradianceCacheFresh(entry, check))
    {
        irradiance = 0.0;
        return false;
    }
    irradiance = GIUnpackIrradiance(entry);
    return all(isfinite(irradiance));
}

bool TryGIIrradianceCache(float3 worldPosition, float3 relativePosition, float3 normal, bool foliage, out float3 irradiance)
{
    irradiance = 0.0;
    if (!GIIrradianceCacheEnabled())
        return false;
    uint level = GIIrradianceCacheLevel(relativePosition);
    if (TryGIIrradianceCacheLevel(worldPosition, level, normal, foliage, irradiance))
        return true;
    if (level < kGIIrradianceCacheMaxLevel && TryGIIrradianceCacheLevel(worldPosition, level + 1u, normal, foliage, irradiance))
        return true;
    return false;
}

#endif
