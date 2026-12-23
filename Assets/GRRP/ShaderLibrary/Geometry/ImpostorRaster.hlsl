#ifndef GRRP_IMPOSTOR_RASTER_INCLUDED
#define GRRP_IMPOSTOR_RASTER_INCLUDED

#include "ImpostorData.hlsl"

#define GRRP_IMPOSTOR_GROUP_WIDTH 8

groupshared GRRPImpostorProjection gsProjection;
groupshared int4 gsRectangle;
groupshared uint gsAddress;
groupshared uint gsView;

void RasterImpostor(uint3 gid, uint2 tid)
{
    uint2 range = _GRRPRasterArgs.Load2(GRRPRasterArgsOffset(_SoftwareRasterPass, GRRP_LIST_IMPOSTOR));
    uint indexInList = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    if (indexInList >= range.y)
        return;
    uint index = range.x + indexInList;
    if (all(tid == 0))
    {
        uint2 entry = _GRRPVisible[index];
        GRRPCluster cluster = _GRRPClusters[entry.y];
        GRRPInstance instance = _GRRPInstances[GRRPEntryInstance(entry)];
        gsView = GRRPEntryLevel(entry);
        gsAddress = GRRPClusterAddress(cluster, _GRRPMeshes[instance.meshIndex]);
        GRRPImpostorProjection p = GRRPProjectImpostor(instance, cluster, gsView, _ViewProj, _RasterOrigin.xyz);
        gsProjection = p;
        float2 lo = _SoftwareViewport.zw;
        float2 hi = 0.0;
        [unroll]
        for (uint corner = 0; corner < 4; ++corner)
        {
            float4 clip = p.center + p.right * ((corner & 1u) ? 1.0 : -1.0) + p.up * ((corner & 2u) ? 1.0 : -1.0);
            float2 pixel = (clip.xy / clip.w * float2(0.5, -0.5) + 0.5) * _SoftwareViewport.zw;
            lo = min(lo, pixel);
            hi = max(hi, pixel);
        }
        gsRectangle = int4(max(0, int2(ceil(lo - 0.5))),
            min(_SoftwareViewport.zw - 1, int2(floor(hi - 0.5))));
    }
    GroupMemoryBarrierWithGroupSync();

    GRRPImpostorProjection p = gsProjection;
    for (int y = gsRectangle.y + int(tid.y); y <= gsRectangle.w; y += GRRP_IMPOSTOR_GROUP_WIDTH)
        for (int x = gsRectangle.x + int(tid.x); x <= gsRectangle.z; x += GRRP_IMPOSTOR_GROUP_WIDTH)
        {
            float2 ndc = GRRPImpostorPixelToNdc(float2(x, y) + 0.5, _SoftwareViewport.zw);
            float2 uv;
            if (!GRRPImpostorPlane(p, ndc, uv))
                continue;
            uint3 texel = GRRPImpostorTexel(_GRRPPagePool, gsAddress, gsView, uv);
            if (GRRPImpostorCoverage(texel) == 0u)
                continue;
            float4 depthClip;
            float2 surfaceCoord;
            if (!GRRPImpostorSurface(p, ndc, GRRPImpostorDepth(texel), surfaceCoord, depthClip))
                continue;
            precise float depth = depthClip.z / depthClip.w;
            int2 pixel = int2(x, y) + _SoftwareViewport.xy;
            if (!(depth > _SoftwareSceneDepth[pixel] && depth <= 1.0))
                continue;

            uint bits = asuint(depth);
#ifdef GRRP_SW_DEPTH
#ifdef GRRP_SW_NATIVE
            StoreSoftwareFragment(pixel, bits, GRRPPackVisibility(index, GRRPImpostorMaterial(texel)));
#else
            InterlockedMax(_SoftwareDepth[pixel], bits);
#endif
            if (_SoftwareCountOverdraw != 0u)
                InterlockedAdd(_SoftwareOverdraw[pixel], 1u);
#else
            if (_SoftwareDepth[pixel] == bits)
                InterlockedMax(_SoftwareVisibility[pixel], GRRPPackVisibility(index, GRRPImpostorMaterial(texel)));
#endif
        }
}

[numthreads(GRRP_IMPOSTOR_GROUP_WIDTH, GRRP_IMPOSTOR_GROUP_WIDTH, 1)]
void ImpostorDepth(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID) { RasterImpostor(gid, tid.xy); }

[numthreads(GRRP_IMPOSTOR_GROUP_WIDTH, GRRP_IMPOSTOR_GROUP_WIDTH, 1)]
void ImpostorVisibility(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID) { RasterImpostor(gid, tid.xy); }

#endif
