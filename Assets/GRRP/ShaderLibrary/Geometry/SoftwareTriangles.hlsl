#ifndef GRRP_SOFTWARE_TRIANGLES_INCLUDED
#define GRRP_SOFTWARE_TRIANGLES_INCLUDED

#include "ClusterTransform.hlsl"

#define GRRP_SUBPIXEL_BITS 8
#define GRRP_SUBPIXELS (1 << GRRP_SUBPIXEL_BITS)
#define GRRP_HALF_PIXEL (GRRP_SUBPIXELS / 2)
#define GRRP_MAX_SW_EXTENT 8

#ifdef GRRP_SW_DEPTH
RWStructuredBuffer<uint2> _GRRPVisibleOut GRRP_SW_REGISTER(u9);
groupshared uint gsNeedsHardware;
#endif

groupshared float4 gsClip[GRRP_MAX_CLUSTER_VERTICES];
#ifdef GRRP_SW_MASKED
SamplerState sampler_GRRPAlphaAtlas GRRP_SW_REGISTER(s0);
groupshared float2 gsUV[GRRP_MAX_CLUSTER_VERTICES];
#endif

int Edge(int2 a, int2 b)
{
    return a.x * b.y - a.y * b.x;
}

// Positive signed area is clockwise in the render target's downward Y coordinates.
int EdgeBias(int2 e)
{
    return e.y < 0 || (e.y == 0 && e.x > 0) ? 0 : -1;
}

#ifdef GRRP_SW_MASKED
float2 AtlasUV(float3 bary, float3 invW, float2 uv0, float2 uv1, float2 uv2)
{
    float3 weights = bary * invW;
    return (weights.x * uv0 + weights.y * uv1 + weights.z * uv2) / (weights.x + weights.y + weights.z);
}
#endif

int2 FirstSample(int2 p0, int2 p1, int2 p2)
{
    return (min(p0, min(p1, p2)) + GRRP_HALF_PIXEL - 1) >> GRRP_SUBPIXEL_BITS;
}

int2 LastSample(int2 p0, int2 p1, int2 p2)
{
    return (max(p0, max(p1, p2)) - GRRP_HALF_PIXEL) >> GRRP_SUBPIXEL_BITS;
}

bool SetupTriangle(float4 a, float4 b, float4 c, bool twoSided, float winding,
    out int2 p0, out int2 p1, out int2 p2, out bool fallback)
{
    p0 = p1 = p2 = 0;
    // The native rasterizer clips against the D3D depth range, including the near plane.
    fallback = any(float3(a.w, b.w, c.w) <= 1e-6) || any(float3(a.z, b.z, c.z) <= 0.0) ||
        any(float3(a.w - a.z, b.w - b.z, c.w - c.z) < 0.0);
    if (fallback || GRRPCullRasterTriangle(a, b, c, twoSided, winding))
        return false;

    float2 scale = float2(0.5, -0.5) * _ViewportSize.xy;
    float2 bias = 0.5 * _ViewportSize.xy;
    float2 pa = a.xy / a.w * scale + bias;
    float2 pb = b.xy / b.w * scale + bias;
    float2 pc = c.xy / c.w * scale + bias;
    float2 lo = min(pa, min(pb, pc));
    float2 hi = max(pa, max(pb, pc));
    fallback = !all(isfinite(float4(lo, hi))) || any(hi - lo > GRRP_MAX_SW_EXTENT);
    if (fallback)
        return false;

    p0 = int2(round(pa * GRRP_SUBPIXELS));
    p1 = int2(round(pb * GRRP_SUBPIXELS));
    p2 = int2(round(pc * GRRP_SUBPIXELS));
    fallback = any(LastSample(p0, p1, p2) - FirstSample(p0, p1, p2) >= GRRP_MAX_SW_EXTENT);
    return !fallback;
}

void RasterTriangle(int2 p0, int2 p1, int2 p2, float4 a, float4 b, float4 c, uint vis, uint3 tri,
    GRRPMaterialSlot material)
{
    int2 lo = max(FirstSample(p0, p1, p2), 0);
    int2 hi = min(LastSample(p0, p1, p2), _SoftwareViewport.zw - 1);
    if (any(lo > hi))
        return;

    int area = Edge(p1 - p0, p2 - p0);
    if (area == 0)
        return;

    int direction = area > 0 ? 1 : -1;
    int2 e0 = (p2 - p1) * direction;
    int2 e1 = (p0 - p2) * direction;
    int2 e2 = (p1 - p0) * direction;
    int3 bias = int3(EdgeBias(e0), EdgeBias(e1), EdgeBias(e2));
    int2 start = lo * GRRP_SUBPIXELS + GRRP_HALF_PIXEL;
    int3 row = int3(Edge(e0, start - p1), Edge(e1, start - p2), Edge(e2, start - p0));
    int3 stepX = -int3(e0.y, e1.y, e2.y) * GRRP_SUBPIXELS;
    int3 stepY = int3(e0.x, e1.x, e2.x) * GRRP_SUBPIXELS;
    float invArea = rcp((float)abs(area));
    float3 invW = rcp(float3(a.w, b.w, c.w));
    float3 z = float3(a.z, b.z, c.z) * invW;
#ifdef GRRP_SW_MASKED
    float2 uv0 = gsUV[tri.x] * material.alphaST.xy + material.alphaST.zw;
    float2 uv1 = gsUV[tri.y] * material.alphaST.xy + material.alphaST.zw;
    float2 uv2 = gsUV[tri.z] * material.alphaST.xy + material.alphaST.zw;
#endif

    for (int y = lo.y; y <= hi.y; y++, row += stepY)
    {
        int3 edges = row;
        for (int x = lo.x; x <= hi.x; x++, edges += stepX)
        {
            if (any(edges + bias < 0))
                continue;

            int2 pixel = int2(x, y) + _SoftwareViewport.xy;
#ifdef GRRP_SW_DEPTH
            if (_SoftwareCountOverdraw != 0)
                InterlockedAdd(_SoftwareOverdraw[pixel], 1u);
#endif
            float3 bary = float3(edges) * invArea;
            // D3D12 uses reversed Z. The scene depth is the exact per-pixel occluder,
            // including the current hardware pass and any earlier merged software pass.
            precise float depth = saturate(dot(bary, z));
            uint bits = asuint(depth);
#ifdef GRRP_SW_DEPTH
            if (SoftwareDepthIsBehind(bits, pixel) || depth <= _SoftwareSceneDepth[pixel])
                continue;
#else
            // The depth pass already accepted only samples ahead of hardware. Only a positive
            // elected depth can win here, so the hardware depth read is redundant.
            if (bits == 0u || bits != SoftwareDepthBits(pixel))
                continue;
#endif

#ifdef GRRP_SW_MASKED
            // Match the coarse gradients of the native alpha test using the target's 2x2 quad.
            int3 quad = edges - (pixel.x & 1) * stepX - (pixel.y & 1) * stepY;
            float2 uv = AtlasUV(bary, invW, uv0, uv1, uv2);
            float2 uvBase = AtlasUV(float3(quad) * invArea, invW, uv0, uv1, uv2);
            float2 dx = AtlasUV(float3(quad + stepX) * invArea, invW, uv0, uv1, uv2) - uvBase;
            float2 dy = AtlasUV(float3(quad + stepY) * invArea, invW, uv0, uv1, uv2) - uvBase;
            float alpha = _GRRPAlphaAtlas.SampleGrad(sampler_GRRPAlphaAtlas, float3(uv, material.alphaSlice), dx, dy);
            if (!GRRPRasterAlphaTest(material, alpha, dx, dy))
                continue;
#endif

#ifdef GRRP_SW_DEPTH
#ifdef GRRP_SW_NATIVE
            StoreSoftwareFragment(pixel, bits, vis);
#else
            InterlockedMax(_SoftwareDepth[pixel], bits);
#endif
#else
            InterlockedMax(_SoftwareVisibility[pixel], vis);
#endif
        }
    }
}

void RasterCluster(uint3 gid, uint tid)
{
#ifdef GRRP_SW_MASKED
    const uint list = GRRP_LIST_SW_MASKED;
#else
    const uint list = GRRP_LIST_SW_OPAQUE;
#endif
    uint2 range = _GRRPRasterArgs.Load2(GRRPRasterArgsOffset(_SoftwareRasterPass, list));
    uint linearIndex = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    // Every thread must reach the group barriers below, and the compiler cannot prove that
    // buffer data is uniform across the group. Groups without work therefore continue with no
    // vertices and triangles instead of returning early.
    bool valid = linearIndex < range.y;
    uint visibleIndex = range.x + linearIndex;
#ifdef GRRP_SW_DEPTH
    uint2 entry = valid ? _GRRPVisibleOut[visibleIndex] : uint2(0, 0);
    if (tid == 0)
        gsNeedsHardware = 0;
#else
    uint2 entry = valid ? _GRRPVisible[visibleIndex] : uint2(0, 0);
    valid = valid && GRRPEntrySoftwareTriangle(entry);
#endif
    GRRPInstance instance = _GRRPInstances[GRRPEntryInstance(entry)];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    GRRPMeshData mesh = _GRRPMeshes[instance.meshIndex];
    uint vertexCount = valid ? min(GRRPClusterVertexCount(cluster.counts), GRRP_MAX_CLUSTER_VERTICES) : 0;
    uint triangleCount = vertexCount > 0 ? min(GRRPClusterTriangleCount(cluster.counts), GRRP_MAX_CLUSTER_TRIANGLES) : 0;
    GRRPClusterCodec codec = GRRPLoadCodec(GRRPClusterAddress(cluster, mesh), vertexCount);
    if (tid < vertexCount)
    {
        gsClip[tid] = GRRPRasterClip(instance, cluster, mesh, codec, tid, _ViewProj, _RasterParams.y);
#ifdef GRRP_SW_MASKED
        gsUV[tid] = GRRPLoadUV(codec, tid);
#endif
    }
    GroupMemoryBarrierWithGroupSync();

    GRRPMaterialSlot material = _GRRPMaterials[GRRPRasterMaterial(instance, cluster)];
    bool twoSided = (material.flags & GRRP_MATERIAL_TWO_SIDED) != 0;
    uint3 tri = 0;
    float4 a = 0, b = 0, c = 0;
    int2 p0 = 0, p1 = 0, p2 = 0;
    bool active = false;
    if (tid < triangleCount)
    {
        tri = min(GRRPLoadTriangle(codec, tid), vertexCount - 1);
        a = gsClip[tri.x];
        b = gsClip[tri.y];
        c = gsClip[tri.z];
        bool fallback;
        active = SetupTriangle(a, b, c, twoSided, GRRPRasterWinding(instance), p0, p1, p2, fallback);
#ifdef GRRP_SW_DEPTH
        if (fallback)
            InterlockedOr(gsNeedsHardware, 1u);
#endif
    }
#ifdef GRRP_SW_DEPTH
    GroupMemoryBarrierWithGroupSync();
    if (gsNeedsHardware != 0u)
    {
        if (tid == 0)
        {
            uint materialList = list - GRRP_LIST_SW_OPAQUE;
            uint slot;
            _GRRPCounters.InterlockedAdd((C_VISIBLE + materialList) * 4, 1u, slot);
            entry.x &= ~GRRP_ENTRY_SOFTWARE_TRIANGLE;
            _GRRPVisibleOut[visibleIndex] = entry;
            _GRRPVisibleOut[materialList * _SoftwareListCapacity + slot] = entry;
        }
        return;
    }
#endif
    if (active)
        RasterTriangle(p0, p1, p2, a, b, c, GRRPPackVisibility(visibleIndex, tid), tri, material);
}

[numthreads(GRRP_MAX_CLUSTER_TRIANGLES, 1, 1)]
void OpaqueDepth(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
{
    RasterCluster(gid, tid);
}

[numthreads(GRRP_MAX_CLUSTER_TRIANGLES, 1, 1)]
void OpaqueVisibility(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
{
    RasterCluster(gid, tid);
}

[numthreads(GRRP_MAX_CLUSTER_TRIANGLES, 1, 1)]
void MaskedDepth(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
{
    RasterCluster(gid, tid);
}

[numthreads(GRRP_MAX_CLUSTER_TRIANGLES, 1, 1)]
void MaskedVisibility(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
{
    RasterCluster(gid, tid);
}

#endif
