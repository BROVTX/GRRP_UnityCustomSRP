#ifndef GRRP_VIEW_DATA_INCLUDED
#define GRRP_VIEW_DATA_INCLUDED

// Per-view constants of cluster culling and rasterization (ClusterRenderer.ViewConstants).
#ifdef GRRP_SW_NATIVE
cbuffer GRRPView : register(b0)
#else
cbuffer GRRPView
#endif
{
    float4x4 _ViewProj;
    float4 _ViewPosition;
    float4 _ViewportSize;
    float4 _RasterParams;
    float4x4 _PrevViewProj;
    float4 _Planes[6];
    float4 _LodParams;
    float4 _HiZParams;
    uint _ViewFlags;
    uint _CullingMask;
    uint _CullPass;
    uint _ViewIndex;
    float4 _LodOrigin;
    int4 _VsmView;
    float4 _VsmCull;
    float4 _RasterOrigin;
    float4 _PrevRasterOrigin;
    float4 _OrthographicDirection;
    float4 _VoxelJitter;
    float4 _WindParams0;
    float4 _WindParams1;
};

#endif
