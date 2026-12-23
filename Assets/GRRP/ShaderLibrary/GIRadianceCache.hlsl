#ifndef GRRP_GI_RADIANCE_CACHE_INCLUDED
#define GRRP_GI_RADIANCE_CACHE_INCLUDED

#include "Assets/GRRP/ShaderLibrary/GIOctahedral.hlsl"

// Lumen-style World-Space Radiance Cache:
// 4 camera-centered clipmaps of 3D world probes stored in a hash-mapped pool of 4096 active probes.
// Each probe stores an 8x8 world-space octahedral radiance + hit-distance map in a 512x512 RGBA16F atlas.
// Screen probes mark needed cells during PlaceProbes, TraceRadianceCache updates new/stale probes
// within a per-frame ray budget, and TraceScreenProbes hands off long rays to the cache with parallax correction.

static const uint kGIRadCacheCapacity = 4096u;
static const uint kGIRadCacheMask = kGIRadCacheCapacity - 1u;
static const uint kGIRadCacheAtlasProbesX = 64u;
static const uint kGIRadCacheOctRes = 8u;
static const uint kGIRadCacheClipmaps = 4u;
static const float kGIRadCacheHalfGrid = 7.5;

struct GIRadCacheProbe
{
    float3 worldPos;
    float cellSize;
    uint key;
    uint lastUsedFrame;
    uint lastTracedFrame;
    uint sampleCount;
};

RWStructuredBuffer<GIRadCacheProbe> _GIRadianceCacheMeta;
StructuredBuffer<GIRadCacheProbe> _GIRadianceCacheMetaRead;
RWStructuredBuffer<uint> _GIRadianceCacheCounter;
StructuredBuffer<uint> _GIRadianceCacheCounterRead;
RWStructuredBuffer<uint> _GIRadianceCacheJobs;
StructuredBuffer<uint> _GIRadianceCacheJobsRead;
RWByteAddressBuffer _GIRadianceCacheArgs;
RWTexture2D<float4> _GIRadianceCacheAtlasWrite;
Texture2D<float4> _GIRadianceCacheAtlas;

// x: capacity (4096 when active, 0 when disabled), y: baseCellSize (m), z: startDistance (m), w: updateBudget
float4 _GIRadianceCacheConfig;
uint _GIRadianceCacheFrame;

bool GIRadianceCacheEnabled()
{
    return _GIRadianceCacheConfig.x > 0.5;
}

uint2 GIRadCacheProbeOrigin(uint slot)
{
    return uint2((slot & (kGIRadCacheAtlasProbesX - 1u)) * kGIRadCacheOctRes,
                 (slot / kGIRadCacheAtlasProbesX) * kGIRadCacheOctRes);
}

uint GIRadCacheHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

uint GIRadCacheMakeKey(int3 cell, uint clipmap, out uint baseSlot)
{
    uint h = GIRadCacheHash((uint)cell.x * 0x9e3779b9u ^
             GIRadCacheHash((uint)cell.y * 0x85ebca6bu ^
             GIRadCacheHash((uint)cell.z * 0xc2b2ae35u ^ (clipmap * 0x27d4eb2du))));
    baseSlot = h & kGIRadCacheMask;
    uint key = GIRadCacheHash(h ^ 0x517cc1b7u) | 1u;
    return key;
}

uint GIRadCacheSelectClipmap(float3 worldPos, out int3 cell, out float cellSize)
{
    float baseSize = max(_GIRadianceCacheConfig.y, 0.5);
    float3 delta = abs(worldPos - _GRRPCameraOrigin);
    float maxAxis = max(delta.x, max(delta.y, delta.z));
    [unroll]
    for (uint c = 0u; c < kGIRadCacheClipmaps; c++)
    {
        float size = baseSize * exp2((float)c);
        if (maxAxis < size * kGIRadCacheHalfGrid)
        {
            cell = (int3)floor(worldPos / size);
            cellSize = size;
            return c;
        }
    }
    cell = 0;
    cellSize = baseSize * exp2((float)(kGIRadCacheClipmaps - 1u));
    return 0xffffffffu;
}

void GIRadianceCacheMarkCell(int3 cell, uint clipmap, float cellSize, uint frame)
{
    uint baseSlot;
    uint key = GIRadCacheMakeKey(cell, clipmap, baseSlot);
    float3 probePos = (float3(cell) + 0.5) * cellSize;
    [unroll]
    for (uint step = 0u; step < 4u; step++)
    {
        uint slot = (baseSlot + step) & kGIRadCacheMask;
        uint existing = _GIRadianceCacheMeta[slot].key;
        if (existing == key)
        {
            _GIRadianceCacheMeta[slot].lastUsedFrame = frame;
            return;
        }
        bool stale = existing == 0u || (frame - _GIRadianceCacheMeta[slot].lastUsedFrame) > 16u;
        if (stale)
        {
            uint prevKey;
            InterlockedCompareExchange(_GIRadianceCacheMeta[slot].key, existing, key, prevKey);
            if (prevKey == existing)
            {
                _GIRadianceCacheMeta[slot].worldPos = probePos;
                _GIRadianceCacheMeta[slot].cellSize = cellSize;
                _GIRadianceCacheMeta[slot].lastUsedFrame = frame;
                _GIRadianceCacheMeta[slot].lastTracedFrame = 0u;
                _GIRadianceCacheMeta[slot].sampleCount = 0u;
                return;
            }
        }
    }
}

void GIRadianceCacheMark(float3 worldPos, uint frame)
{
    if (!GIRadianceCacheEnabled())
        return;
    int3 cell;
    float cellSize;
    uint c = GIRadCacheSelectClipmap(worldPos, cell, cellSize);
    if (c >= kGIRadCacheClipmaps)
        return;
    GIRadianceCacheMarkCell(cell, c, cellSize, frame);
    // Also keep the next coarser clipmap warm for seamless fallback.
    if (c + 1u < kGIRadCacheClipmaps)
    {
        float coarseSize = cellSize * 2.0;
        int3 coarseCell = (int3)floor(worldPos / coarseSize);
        GIRadianceCacheMarkCell(coarseCell, c + 1u, coarseSize, frame);
    }
}

bool GIRadCacheFindRead(int3 cell, uint clipmap, out uint outSlot, out GIRadCacheProbe outProbe)
{
    outSlot = 0u;
    outProbe = (GIRadCacheProbe)0;
    uint baseSlot;
    uint key = GIRadCacheMakeKey(cell, clipmap, baseSlot);
    [unroll]
    for (uint step = 0u; step < 4u; step++)
    {
        uint slot = (baseSlot + step) & kGIRadCacheMask;
        GIRadCacheProbe p = _GIRadianceCacheMetaRead[slot];
        if (p.key == key && p.sampleCount > 0u)
        {
            outSlot = slot;
            outProbe = p;
            return true;
        }
    }
    return false;
}

// Bilinearly samples inside a single 8x8 octahedral tile without bleeding across atlas neighbors.
float4 GIRadCacheSampleOct(uint slot, float3 dir)
{
    uint2 origin = GIRadCacheProbeOrigin(slot);
    float2 uv = GIOctEncode(dir);
    float2 coord = uv * (float)kGIRadCacheOctRes - 0.5;
    int2 base = (int2)floor(coord);
    float2 f = frac(coord);
    int2 c0 = clamp(base, 0, (int)kGIRadCacheOctRes - 1);
    int2 c1 = clamp(base + 1, 0, (int)kGIRadCacheOctRes - 1);
    float4 t00 = _GIRadianceCacheAtlas.Load(int3(origin + (uint2)c0, 0));
    float4 t10 = _GIRadianceCacheAtlas.Load(int3(origin + uint2((uint)c1.x, (uint)c0.y), 0));
    float4 t01 = _GIRadianceCacheAtlas.Load(int3(origin + uint2((uint)c0.x, (uint)c1.y), 0));
    float4 t11 = _GIRadianceCacheAtlas.Load(int3(origin + (uint2)c1, 0));
    return lerp(lerp(t00, t10, f.x), lerp(t01, t11, f.x), f.y);
}

// Returns true if a valid world-space Radiance Cache probe covers worldPos and gives the
// handoff distance at which screen probe rays should terminate and sample the cache.
bool GIRadianceCacheQueryCoverage(float3 worldPos, out float handoffDistance)
{
    handoffDistance = 1e6;
    if (!GIRadianceCacheEnabled())
        return false;
    int3 cell;
    float cellSize;
    uint c = GIRadCacheSelectClipmap(worldPos, cell, cellSize);
    if (c >= kGIRadCacheClipmaps)
        return false;
    uint slot;
    GIRadCacheProbe probe;
    [unroll]
    for (uint level = 0u; level < kGIRadCacheClipmaps; level++)
    {
        if (level < c)
            continue;
        float size = max(_GIRadianceCacheConfig.y, 0.5) * exp2((float)level);
        int3 lvCell = (int3)floor(worldPos / size);
        if (GIRadCacheFindRead(lvCell, level, slot, probe))
        {
            handoffDistance = max(_GIRadianceCacheConfig.z, size * 1.5);
            return true;
        }
    }
    return false;
}

// Samples the parallax-corrected world-space Radiance Cache along direction `dir` from `origin`.
bool GIRadianceCacheSample(float3 origin, float3 surfaceNormal, bool foliage, float3 dir, out float3 radiance)
{
    radiance = 0.0;
    if (!GIRadianceCacheEnabled())
        return false;
    int3 cell;
    float cellSize;
    uint c = GIRadCacheSelectClipmap(origin, cell, cellSize);
    if (c >= kGIRadCacheClipmaps)
        return false;
    uint slot;
    GIRadCacheProbe probe;
    bool found = false;
    [unroll]
    for (uint level = 0u; level < kGIRadCacheClipmaps; level++)
    {
        if (found || level < c)
            continue;
        float size = max(_GIRadianceCacheConfig.y, 0.5) * exp2((float)level);
        int3 lvCell = (int3)floor(origin / size);
        if (GIRadCacheFindRead(lvCell, level, slot, probe))
        {
            // Prevent light leaking from a world probe sitting behind an opaque wall.
            if (foliage || dot(probe.worldPos - origin, surfaceNormal) >= -size * 0.25)
                found = true;
        }
    }
    if (!found)
        return false;

    float4 initial = GIRadCacheSampleOct(slot, dir);
    float hitDist = max(isfinite(initial.a) ? initial.a : probe.cellSize, probe.cellSize * 0.75);
    float3 hitPos = probe.worldPos + dir * hitDist;
    float3 toHit = hitPos - origin;
    float toHitLenSq = dot(toHit, toHit);
    if (toHitLenSq > 1e-4)
    {
        float3 pDir = toHit * rsqrt(toHitLenSq);
        if (dot(pDir, dir) > 0.25)
            radiance = GIRadCacheSampleOct(slot, pDir).rgb;
        else
            radiance = initial.rgb;
    }
    else
    {
        radiance = initial.rgb;
    }
    if (!all(isfinite(radiance)))
        return false;
    radiance = max(radiance, 0.0);
    return true;
}

#endif
