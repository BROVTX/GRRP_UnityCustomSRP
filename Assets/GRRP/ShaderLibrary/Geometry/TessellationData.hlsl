#ifndef GRRP_TESSELLATION_DATA_INCLUDED
#define GRRP_TESSELLATION_DATA_INCLUDED

#include "GeometryData.hlsl"

#define GRRP_TESS_CLUSTER_CAPACITY 8192u
#define GRRP_TESS_PATCH_CAPACITY 1048576u
#define GRRP_TESS_MAX_COARSE_LEVEL 6u
#define GRRP_TESS_MAX_FACTOR 63.0

struct GRRPTessMaterial
{
    float4 uvST;
    float amplitude;
    float center;
    uint slice;
    uint wrap;
};

float4x4 _GRRPTessLodViewProj;
float4 _GRRPTessLodOrigin;
float4 _GRRPTessLodScreen;

float3 GRRPTessLodPoint(GRRPInstance instance, float3 local)
{
    return GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1,
        instance.objectToWorld2, local, _GRRPTessLodOrigin.xyz);
}

float GRRPTessClipW(float3 relative)
{
    return dot(_GRRPTessLodViewProj[3], float4(relative, 1.0));
}

float GRRPTessEdgePixels(float3 a, float3 b)
{
    // Project the world-space length as a camera-facing edge. Foreshortening
    // the base edge would undersample displacement at grazing angles.
    float w = max(_GRRPTessLodOrigin.w, min(GRRPTessClipW(a), GRRPTessClipW(b)));
    return length(b - a) * _GRRPTessLodScreen.w / w;
}

uint GRRPTessCoarseLevel(float3 a, float3 b, uint maxLevel)
{
    float ratio = GRRPTessEdgePixels(a, b) / (GRRP_TESS_MAX_FACTOR * _GRRPTessLodScreen.z);
    return min(maxLevel, (uint)ceil(log2(max(1.0, ratio))));
}

uint GRRPTessGridLevel(uint3 levels)
{
    return max(levels.x, max(levels.y, levels.z));
}

// Triangular grid rows have 2*n-1, 2*n-3, ... patches. Consecutive pairs
// alternate upward/downward, preserving the original winding.
uint3 GRRPTessGridVertex(uint patch, uint corner, uint grid)
{
    uint row = grid - 1u - (uint)sqrt((float)(grid * grid - 1u - patch));
    uint rowStart = row * (2u * grid - row);
    uint relative = patch - rowStart;
    uint column = relative >> 1u;
    uint2 offset = corner == 0u ? uint2(0, 0) : corner == 1u ? uint2(1, 0) : uint2(0, 1);
    if ((relative & 1u) != 0u)
        offset = 1u - offset;
    uint2 yz = uint2(column, row) + offset;
    return uint3(grid - yz.x - yz.y, yz);
}

uint GRRPTessRoundEdge(uint t, uint step)
{
    // Ties may go either way: the set of surviving segments on the edge is identical.
    return ((t + step / 2u) / step) * step;
}

uint3 GRRPTessSnapBoundary(uint3 p, uint level, uint3 edges)
{
    uint grid = 1u << level;
    if (p.x == 0u)
    {
        p.y = GRRPTessRoundEdge(p.y, 1u << (level - edges.x));
        p.z = grid - p.y;
    }
    else if (p.y == 0u)
    {
        p.z = GRRPTessRoundEdge(p.z, 1u << (level - edges.y));
        p.x = grid - p.z;
    }
    else if (p.z == 0u)
    {
        p.x = GRRPTessRoundEdge(p.x, 1u << (level - edges.z));
        p.y = grid - p.x;
    }
    return p;
}

uint GRRPTessPackPatch(uint triangleIndex, uint patch, uint3 edges)
{
    return triangleIndex | (patch << 7u) | (edges.x << 19u) | (edges.y << 22u) | (edges.z << 25u);
}

bool GRRPTessPositiveArea(int2 a, int2 b, int2 c)
{
    int2 ab = b - a;
    int2 ac = c - a;
    return ab.x * ac.y - ab.y * ac.x > 0;
}

// Eight bytes per pixel: two UNORM12 barycentrics, a face bit, a shared
// exponent, four signed 5-bit gradient mantissas and two 7-bit oct coordinates.
uint2 GRRPTessPackSurface(float2 bary, float2 dx, float2 dy, float3 normal, bool front)
{
    uint2 uv = (uint2)round(saturate(bary) * 4095.0);
    uv.y = min(uv.y, 4095u - uv.x);
    float4 derivatives = float4(dx, dy);
    if (!all(isfinite(derivatives)))
        derivatives = 0.0;
    float4 magnitudes = abs(derivatives);
    float peak = max(max(magnitudes.x, magnitudes.y), max(magnitudes.z, magnitudes.w));
    int exponent = (int)ceil(log2(clamp(peak, exp2(-24.0), exp2(7.0))));
    // Square-root companding preserves a small derivative alongside a large
    // one, which is common on a grazing surface.
    int4 q = (int4)round(sign(derivatives) * sqrt(saturate(magnitudes * exp2(float(-exponent)))) * 15.0);
    uint4 bits = (uint4)q & 31u;
    uint gradient = bits.x | (bits.y << 5u) | (bits.z << 10u) | (bits.w << 15u);
    float2 oct = normal.xy / max(dot(abs(normal), 1.0), 1e-12);
    if (normal.z < 0.0)
        oct = GRRPOctWrap(oct);
    uint2 n = (uint2)round(saturate(oct * 0.5 + 0.5) * 127.0);
    uint packedNormal = n.x | (n.y << 7u);
    return uint2(uv.x | (uv.y << 12u) | (uint(front) << 24u) |
        (uint(exponent + 24) << 25u) | ((packedNormal & 3u) << 30u),
        gradient | ((packedNormal >> 2u) << 20u));
}

void GRRPTessUnpackSurface(uint2 data, out float2 bary, out float2 dx, out float2 dy,
    out float3 normal, out bool front)
{
    bary = float2(data.x & 4095u, (data.x >> 12u) & 4095u) * (1.0 / 4095.0);
    front = (data.x & (1u << 24u)) != 0u;
    int exponent = int((data.x >> 25u) & 31u) - 24;
    int4 q = (int4)(data.y << uint4(27u, 22u, 17u, 12u)) >> 27;
    float4 signedMantissa = (float4)q;
    float4 gradients = signedMantissa * abs(signedMantissa) * (exp2((float)exponent) / 225.0);
    dx = gradients.xy;
    dy = gradients.zw;
    uint packedNormal = (data.x >> 30u) | ((data.y >> 20u) << 2u);
    float2 oct = float2(packedNormal & 127u, packedNormal >> 7u) * (2.0 / 127.0) - 1.0;
    normal = GRRPDecodeOct(oct);
}

#endif
