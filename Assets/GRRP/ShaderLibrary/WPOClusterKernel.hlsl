#ifndef GRRP_WPO_CLUSTER_KERNEL_INCLUDED
#define GRRP_WPO_CLUSTER_KERNEL_INCLUDED

// Reusable GPU cluster deformation kernel for GRRP Mesh Shaders.
// To implement a custom Mesh-Shader WPO effect:
//   1. #pragma kernel UpdateWPOClusters
//   2. #include "Assets/GRRP/ShaderLibrary/WorldPositionOffset.hlsl"
//   3. Implement: float3 GRRPWorldPositionOffset(GRRPWPOInput input)
//   4. #include "Assets/GRRP/ShaderLibrary/WPOClusterKernel.hlsl"

#include "Assets/GRRP/ShaderLibrary/Geometry/GeometryData.hlsl"
#include "Assets/GRRP/ShaderLibrary/WorldPositionOffset.hlsl"

struct GRRPWPORestVertex
{
    float3 position;
    uint color;
    float3 normal;
    float uvX;
    float uvY;
    uint wpoData;
    float2 pad;
};

struct GRRPWPOClusterMeta
{
    uint dataOffset;
    uint page;
    uint vertexStart;
    uint counts;
    int2 uvBase;
    uint colorBase;
    uint uvExpAndColorFlags;
};

StructuredBuffer<GRRPWPORestVertex> _GRRPWPORestVertices;
StructuredBuffer<GRRPWPOClusterMeta> _GRRPWPOClusterMetas;
StructuredBuffer<uint2> _GRRPWPOClusterVerts;
StructuredBuffer<uint> _GRRPPageTable;
RWByteAddressBuffer _GRRPPagePool;
RWStructuredBuffer<GRRPCluster> _GRRPClusters;

uint _ClusterCount;
uint _ClusterOffset;
uint _PageTableOffset;
uint _PageCount;
int _PositionExp;
uint _WriteBothSlots;
float4 _WPOBoundsMin;  // xyz = boundsMin, w = time
float4 _WPOBoundsSize; // xyz = boundsSize, w = phase

groupshared float3 gsWPOMin[GRRP_MAX_CLUSTER_VERTICES];
groupshared float3 gsWPOMax[GRRP_MAX_CLUSTER_VERTICES];

uint GRRPWPOEncodeOct22(float3 n)
{
    float l = abs(n.x) + abs(n.y) + abs(n.z);
    float2 oct = l > 1e-20 ? n.xy / l : float2(0.0, 0.0);
    if (n.z < 0.0)
        oct = (1.0 - abs(oct.yx)) * float2(oct.x >= 0.0 ? 1.0 : -1.0, oct.y >= 0.0 ? 1.0 : -1.0);
    uint qx = (uint)round(saturate(oct.x * 0.5 + 0.5) * 2047.0);
    uint qy = (uint)round(saturate(oct.y * 0.5 + 0.5) * 2047.0);
    return (qx & 2047u) | ((qy & 2047u) << 11);
}

[numthreads(GRRP_MAX_CLUSTER_VERTICES, 1, 1)]
void UpdateWPOClusters(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint clusterIdx = gid.x;
    if (clusterIdx >= _ClusterCount)
        return;

    GRRPWPOClusterMeta meta = _GRRPWPOClusterMetas[clusterIdx];
    uint vertexCount = min(GRRPClusterVertexCount(meta.counts), GRRP_MAX_CLUSTER_VERTICES);
    uint curSlot = _GRRPPageTable[_PageTableOffset + meta.page];
    if (curSlot == GRRP_INVALID)
        return;

    float3 displacedPos = 0.0;
    float3 displacedNormal = float3(0.0, 1.0, 0.0);
    uint uvPacked = 0u;
    uint vertColor = 0xFFFFFFFFu;
    bool valid = gtid < vertexCount;

    if (valid)
    {
        uint2 cv = _GRRPWPOClusterVerts[meta.vertexStart + gtid];
        uvPacked = cv.y;
        GRRPWPORestVertex rest = _GRRPWPORestVertices[cv.x];
        vertColor = rest.color;

        GRRPWPOInput wpo;
        wpo.positionOS = rest.position;
        wpo.normalOS = rest.normal;
        wpo.uv0 = float2(rest.uvX, rest.uvY);
        wpo.color = GRRPUnpackColor(rest.color);
        wpo.bakedData = GRRPUnpackColor(rest.wpoData);
        wpo.boundsMin = _WPOBoundsMin.xyz;
        wpo.boundsSize = _WPOBoundsSize.xyz;
        wpo.objectToWorld0 = float4(1.0, 0.0, 0.0, 0.0);
        wpo.objectToWorld1 = float4(0.0, 1.0, 0.0, 0.0);
        wpo.objectToWorld2 = float4(0.0, 0.0, 1.0, 0.0);
        wpo.time = _WPOBoundsMin.w;
        wpo.phase = _WPOBoundsSize.w;

        float3 offset = GRRPWorldPositionOffset(wpo);
        displacedPos = rest.position + offset;
        float3 tilted = rest.normal + float3(offset.x, 0.0, offset.z) * 0.35;
        float nLen = length(tilted);
        displacedNormal = nLen > 1e-8 ? tilted / nLen : rest.normal;
    }

    gsWPOMin[gtid] = valid ? displacedPos : float3(1e30, 1e30, 1e30);
    gsWPOMax[gtid] = valid ? displacedPos : float3(-1e30, -1e30, -1e30);
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint stride = GRRP_MAX_CLUSTER_VERTICES / 2u; stride > 0u; stride >>= 1u)
    {
        if (gtid < stride)
        {
            gsWPOMin[gtid] = min(gsWPOMin[gtid], gsWPOMin[gtid + stride]);
            gsWPOMax[gtid] = max(gsWPOMax[gtid], gsWPOMax[gtid + stride]);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    float3 clusterMin = gsWPOMin[0];
    float3 clusterMax = gsWPOMax[0];
    float positionStep = exp2(float(_PositionExp));
    float invStep = rcp(positionStep);
    int3 qMin = int3(round(clusterMin * invStep));

    bool hasColors = (meta.uvExpAndColorFlags & 0x100u) != 0u;
    uint curAddr = curSlot * GRRP_PAGE_SIZE + meta.dataOffset;
    uint prevSlot = _WriteBothSlots != 0u ? _GRRPPageTable[_PageTableOffset + _PageCount + meta.page] : GRRP_INVALID;
    bool writePrev = _WriteBothSlots != 0u && prevSlot != GRRP_INVALID;
    uint prevAddr = prevSlot * GRRP_PAGE_SIZE + meta.dataOffset;

    if (gtid == 0u)
    {
        uint fieldBits = 16u | (16u << 5) | (16u << 10) | (13u << 15) | (13u << 20);
        uint colorBitsLow = hasColors ? 0x8888u : 0u;
        uint posExpBiased = (uint)(_PositionExp + 128) & 0xFFu;
        uint uvExpBiased = meta.uvExpAndColorFlags & 0xFFu;
        uint headerWord7 = colorBitsLow | (posExpBiased << 16) | (uvExpBiased << 24);

        uint4 h0 = uint4(asuint(qMin.x), asuint(qMin.y), asuint(qMin.z), asuint(meta.uvBase.x));
        uint4 h1 = uint4(asuint(meta.uvBase.y), meta.colorBase, fieldBits, headerWord7);
        _GRRPPagePool.Store4(curAddr, h0);
        _GRRPPagePool.Store4(curAddr + 16u, h1);
        if (writePrev)
        {
            _GRRPPagePool.Store4(prevAddr, h0);
            _GRRPPagePool.Store4(prevAddr + 16u, h1);
        }

        GRRPCluster c = _GRRPClusters[_ClusterOffset + clusterIdx];
        c.center = 0.5 * (clusterMin + clusterMax);
        c.radius = max(0.5 * length(clusterMax - clusterMin), 1e-4);
        _GRRPClusters[_ClusterOffset + clusterIdx] = c;
    }

    if (valid)
    {
        int3 q = int3(round(displacedPos * invStep)) - qMin;
        uint3 qp = uint3(clamp(q, 0, 65535));
        uint norm22 = GRRPWPOEncodeOct22(displacedNormal);
        uint qu = uvPacked & 0x1FFFu;
        uint qv = (uvPacked >> 13) & 0x1FFFu;

        uint w0 = (qp.x & 0xFFFFu) | ((qp.y & 0xFFFFu) << 16);
        uint w1 = (qp.z & 0xFFFFu) | ((norm22 & 0xFFFFu) << 16);
        uint w2 = ((norm22 >> 16) & 0x3Fu) | (qu << 6) | (qv << 19);

        uint vertBytes = hasColors ? 16u : 12u;
        uint curVertAddr = curAddr + GRRP_CLUSTER_HEADER_SIZE + gtid * vertBytes;
        if (hasColors)
        {
            uint4 v = uint4(w0, w1, w2, vertColor);
            _GRRPPagePool.Store4(curVertAddr, v);
            if (writePrev)
                _GRRPPagePool.Store4(prevAddr + GRRP_CLUSTER_HEADER_SIZE + gtid * vertBytes, v);
        }
        else
        {
            uint3 v = uint3(w0, w1, w2);
            _GRRPPagePool.Store3(curVertAddr, v);
            if (writePrev)
                _GRRPPagePool.Store3(prevAddr + GRRP_CLUSTER_HEADER_SIZE + gtid * vertBytes, v);
        }
    }
}

#endif
