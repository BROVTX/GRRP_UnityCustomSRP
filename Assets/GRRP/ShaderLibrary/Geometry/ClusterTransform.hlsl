#ifndef GRRP_CLUSTER_TRANSFORM_INCLUDED
#define GRRP_CLUSTER_TRANSFORM_INCLUDED

#include "GeometryFetch.hlsl"
#include "../Wind.hlsl"

#ifndef GRRP_VIEW_FLAGS
#define GRRP_VIEW_FLAGS _ViewFlags
#endif

float GRRPRasterWinding(GRRPInstance instance)
{
    float3 c0 = float3(instance.objectToWorld0.x, instance.objectToWorld1.x, instance.objectToWorld2.x);
    float3 c1 = float3(instance.objectToWorld0.y, instance.objectToWorld1.y, instance.objectToWorld2.y);
    float3 c2 = float3(instance.objectToWorld0.z, instance.objectToWorld1.z, instance.objectToWorld2.z);
    return dot(cross(c0, c1), c2) < 0.0 ? -_RasterParams.w : _RasterParams.w;
}

uint GRRPRasterMaterial(GRRPInstance instance, GRRPCluster cluster)
{
    return _GRRPInstanceMaterials[instance.materialOffset + GRRPClusterSubmesh(cluster.counts)];
}

float3 GRRPRasterPosition(GRRPInstance instance, GRRPCluster cluster, GRRPMeshData mesh, GRRPClusterCodec codec, uint index, float normalBias)
{
    float3 posOS;
    uint matSlot = GRRPRasterMaterial(instance, cluster);
    GRRPMaterialSlot mat = _GRRPMaterials[matSlot];

    // Evaluate world-space WPO directly inside the native Mesh Shader / Software Rasterizer on post-culled LOD clusters.
    // In shadow/VSM views, _LodParams.w carries VSM WPO Distance (0 = static cached VSM shadows) and
    // _LodOrigin.xyz carries the main camera position.
    bool isShadow = (GRRP_VIEW_FLAGS & GRRP_VIEW_SHADOW) != 0u;
    float shadowWpoDist = _LodParams.w;
    if ((mat.flags & GRRP_MATERIAL_WPO) != 0u && mat.wpoParams0.x * _WindParams0.x > 1e-5 && (!isShadow || shadowWpoDist > 0.0))
    {
        GRRPVertex v = GRRPLoadVertex(codec, index);
        float3 refCam = isShadow ? _LodOrigin.xyz : _ViewPosition.xyz;
        bool isPart = (instance.flags & GRRP_INSTANCE_PART) != 0u;
        float4 rootM0 = instance.objectToWorld0;
        float4 rootM1 = instance.objectToWorld1;
        float4 rootM2 = instance.objectToWorld2;
        float3 rootMin = mesh.aabbMin;
        float3 rootMax = mesh.aabbMax;
        if (isPart)
        {
            GRRPInstance rootInst = _GRRPInstances[asuint(instance.assemblyParams.z)];
            GRRPMeshData rootMesh = _GRRPMeshes[rootInst.meshIndex];
            rootM0 = rootInst.objectToWorld0;
            rootM1 = rootInst.objectToWorld1;
            rootM2 = rootInst.objectToWorld2;
            rootMin = rootMesh.aabbMin;
            rootMax = rootMesh.aabbMax;
        }
        posOS = v.position + GRRPEvaluateMaterialWPOInFrame(
            v.position, v.normal, v.uv, v.color,
            rootMin, rootMax,
            instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2,
            rootM0, rootM1, rootM2, isPart,
            refCam,
            mat.wpoParams0, mat.wpoParams1,
            _WindParams0, _WindParams1,
            _WindParams1.z,
            isShadow ? shadowWpoDist : 0.0);
    }
    else
    {
        posOS = GRRPLoadPosition(codec, index);
    }

    float3 world = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2,
        posOS, _RasterOrigin.xyz);
    if (normalBias != 0.0)
    {
        float3 n = normalize(GRRPTransformNormal(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, GRRPLoadNormal(codec, index)));
        world -= n * normalBias;
    }
    return world;
}

bool GRRPRasterAlphaTest(GRRPMaterialSlot material, float alpha, float2 dx, float2 dy)
{
    float2 footprint = max(abs(dx), abs(dy)) * 512.0;
    float mip = max(0.0, log2(max(footprint.x, footprint.y)));
    return alpha * (1.0 + mip * 0.25) >= material.alphaCutoff;
}

// The camera projection already contains the camera's temporal jitter. _VoxelJitter.xy is
// used only by voxel splats and must never be applied to the triangle paths.
float4 GRRPRasterClip(GRRPInstance instance, GRRPCluster cluster, GRRPMeshData mesh, GRRPClusterCodec codec, uint vertex,
    float4x4 viewProj, float normalBias)
{
    return mul(viewProj, float4(GRRPRasterPosition(instance, cluster, mesh, codec, vertex, normalBias), 1.0));
}

bool GRRPCullRasterTriangle(float4 a, float4 b, float4 c, bool twoSided, float winding)
{
    if (a.w <= 0.0 || b.w <= 0.0 || c.w <= 0.0)
    {
        if (a.x > a.w && b.x > b.w && c.x > c.w) return true;
        if (a.x < -a.w && b.x < -b.w && c.x < -c.w) return true;
        if (a.y > a.w && b.y > b.w && c.y > c.w) return true;
        if (a.y < -a.w && b.y < -b.w && c.y < -c.w) return true;
        return a.w <= 0.0 && b.w <= 0.0 && c.w <= 0.0;
    }

    float2 pa = a.xy / a.w;
    float2 pb = b.xy / b.w;
    float2 pc = c.xy / c.w;
    float area = (pb.x - pa.x) * (pc.y - pa.y) - (pb.y - pa.y) * (pc.x - pa.x);
    if (area == 0.0)
        return true;
    if (!twoSided && area * winding < 0.0)
        return true;

    float2 sa = (pa * 0.5 + 0.5) * _ViewportSize.xy;
    float2 sb = (pb * 0.5 + 0.5) * _ViewportSize.xy;
    float2 sc = (pc * 0.5 + 0.5) * _ViewportSize.xy;
    float2 lo = min(sa, min(sb, sc));
    float2 hi = max(sa, max(sb, sc));
    if (hi.x < 0.0 || hi.y < 0.0 || lo.x > _ViewportSize.x || lo.y > _ViewportSize.y)
        return true;
    return any(floor(lo - 0.5) == floor(hi - 0.5));
}

#endif
