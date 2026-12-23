#ifndef GRRP_TERRAIN_TRACE_INCLUDED
#define GRRP_TERRAIN_TRACE_INCLUDED

#include "Assets/GRRP/ShaderLibrary/Geometry/GeometryData.hlsl"
#include "Assets/GRRP/ShaderLibrary/RayMath.hlsl"

StructuredBuffer<GRRPTerrain> _GRRPTerrains;
StructuredBuffer<int> _GITerrainLayers;
Texture2DArray<float> _GRRPHeightAtlas;
Texture2DArray<float> _GITerrainBounds;
Texture2DArray<float4> _GITerrainAlbedo;
uint _GITerrainCount, _GITerrainMask;

#define GRRP_TERRAIN_TRACE_GRID 64
#define GRRP_TERRAIN_TRACE_TOP 6

float2 GRRPTerrainTraceUV(GRRPTerrain terrain, float3 position)
{
    return saturate((position.xz - terrain.origin.xz) / terrain.size.xz);
}

float GRRPTerrainTraceHeight(GRRPTerrain terrain, float2 uv)
{
    float resolution = (float)terrain.resolution;
    float2 texel = (saturate(uv) * (resolution - 1.0) + 0.5) / resolution;
    return terrain.origin.y + _GRRPHeightAtlas.SampleLevel(sampler_LinearClamp, float3(texel, terrain.heightSlice), 0) * terrain.heightScale;
}

float3 GRRPTerrainTraceNormal(GRRPTerrain terrain, float2 uv)
{
    float texel = rcp((float)terrain.resolution - 1.0);
    float2 size = terrain.size.xz * texel;
    float x = GRRPTerrainTraceHeight(terrain, uv + float2(texel, 0)) - GRRPTerrainTraceHeight(terrain, uv - float2(texel, 0));
    float z = GRRPTerrainTraceHeight(terrain, uv + float2(0, texel)) - GRRPTerrainTraceHeight(terrain, uv - float2(0, texel));
    return normalize(float3(-x / size.x, 2.0, -z / size.y));
}

float GRRPTerrainGap(GRRPTerrain terrain, float3 position)
{
    return position.y - GRRPTerrainTraceHeight(terrain, GRRPTerrainTraceUV(terrain, position));
}

bool GRRPTerrainCrossing(GRRPTerrain terrain, float3 origin, float3 direction, float start, float end, out float distance)
{
    distance = end;
    float from = start;
    float gap = GRRPTerrainGap(terrain, origin + direction * from);
    [loop]
    for (int s = 1; s <= 6; s++)
    {
        float to = lerp(start, end, s / 6.0);
        float next = GRRPTerrainGap(terrain, origin + direction * to);

        // Entering the heightfield from above: bisect the exact crossing point.
        if (gap > 0.0 && next <= 0.0)
        {
            [unroll]
            for (int i = 0; i < 6; i++)
            {
                float mid = (from + to) * 0.5;
                float value = GRRPTerrainGap(terrain, origin + direction * mid);
                if (value > 0.0)
                    from = mid;
                else
                    to = mid;
            }
            distance = (from + to) * 0.5;
            return true;
        }

        // Already underground (e.g. ray crossed inside tMin or started under an object base) and
        // staying underground without emerging: treat as an immediate hit so rays never leak
        // underneath the terrain into the lower sky hemisphere. Small upward LOD mismatches
        // (gap > -0.05 && next > gap) are allowed to emerge without self-shadowing.
        if (gap <= 0.0 && next <= 0.0 && (next <= gap + 1e-5 || gap < -0.05))
        {
            distance = from;
            return true;
        }

        gap = next;
        from = to;
    }
    return false;
}

bool GRRPTraceTerrainTile(GRRPTerrain terrain, float3 origin, float3 direction, float2 span, out float distance)
{
    distance = span.y;
    float t = span.x;
    float2 rate = direction.xz / terrain.size.xz;
    float2 inv = InverseDirection(float3(rate, 0)).xy;
    float2 offset = (origin.xz - terrain.origin.xz) / terrain.size.xz;
    int mip = GRRP_TERRAIN_TRACE_TOP;
    [loop]
    for (uint step = 0; step < 72u && t < span.y; step++)
    {
        int cells = GRRP_TERRAIN_TRACE_GRID >> mip;
        float2 uv = offset + rate * t;
        float2 reverseEdge = float2(rate.x < 0.0 ? -0.0001 : 0.0, rate.y < 0.0 ? -0.0001 : 0.0);
        int2 cell = clamp((int2)floor(uv * cells + reverseEdge), 0, cells - 1);
        float2 farEdge = (float2(cell) + float2(rate.x >= 0.0 ? 1.0 : 0.0, rate.y >= 0.0 ? 1.0 : 0.0)) / cells;
        float2 edgeT = (farEdge - offset) * inv;
        // Axis-parallel rays stay inside that slab.
        edgeT.x = abs(rate.x) <= 1e-9 ? span.y : edgeT.x;
        edgeT.y = abs(rate.y) <= 1e-9 ? span.y : edgeT.y;
        float exit = min(span.y, max(t + 0.0001, min(edgeT.x, edgeT.y)));
        float ceiling = terrain.origin.y + _GITerrainBounds.Load(int4(cell, terrain.heightSlice, mip)) * terrain.heightScale;
        if (origin.y + min(direction.y * t, direction.y * exit) <= ceiling + 0.002)
        {
            if (mip > 0)
            {
                mip--;
                continue;
            }
            if (GRRPTerrainCrossing(terrain, origin, direction, t, exit, distance))
                return true;
        }
        t = exit;
        mip = min(mip + 1, GRRP_TERRAIN_TRACE_TOP);
    }
    return false;
}

int GRRPTraceTerrainEx(float3 origin, float3 direction, float tMin, float maxDistance, bool anyHit, out float distance)
{
    distance = maxDistance;
    int result = -1;
    float minStart = max(tMin, 1e-4);
    float3 inverse = InverseDirection(direction);
    [loop]
    for (uint i = 0; i < _GITerrainCount; i++)
    {
        int layer = _GITerrainLayers[i];
        if (layer < 0 || (_GITerrainMask & (1u << (uint)layer)) == 0) continue;
        GRRPTerrain terrain = _GRRPTerrains[i];
        // Generous bottom margin ensures steep downward rays from flat terrain stay inside the
        // tile AABB long enough to register an underground hit instead of leaking sky.
        float2 span = Interval(terrain.origin - float3(0, 0.5, 0), terrain.origin + terrain.size + float3(0, 0.05, 0), origin, inverse);
        span.x = max(span.x, minStart);
        span.y = min(span.y, distance);
        float hit;
        if (span.y > span.x && GRRPTraceTerrainTile(terrain, origin, direction, span, hit))
        {
            distance = hit;
            result = (int)i;
            if (anyHit) return result;
        }
    }
    return result;
}

int GRRPTraceTerrain(float3 origin, float3 direction, float maxDistance, bool anyHit, out float distance)
{
    return GRRPTraceTerrainEx(origin, direction, 0.015, maxDistance, anyHit, distance);
}

#endif
