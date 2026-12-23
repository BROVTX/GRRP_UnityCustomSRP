#ifndef GRRP_RAY_TRACING_INCLUDED
#define GRRP_RAY_TRACING_INCLUDED

// Inline ray queries against the GRRP scene (DXR 1.1). Instance IDs map through
// _GRRPRtInstanceRecords into _GRRPRtGeometries, one record per traced submesh and material.
// Supports both prebaked fallback proxies and direct source meshes (GRRPRtUsesSourceMeshes()).
// Cutout surfaces are non-opaque and tested against the material alpha atlas, so every GRRP
// shader works without a ray tracing pass.

#include "Assets/GRRP/ShaderLibrary/Geometry/GeometryData.hlsl"

#define GRRP_RT_MASK_GI 1u
#define GRRP_RT_MASK_SHADOW 2u
#define GRRP_RT_MASK_ALL 0xffu

#define GRRP_RT_TWO_SIDED 1u
#define GRRP_RT_FOLIAGE 2u
#define GRRP_RT_MASKED 4u
#define GRRP_RT_GI_TWO_SIDED 8u

struct GRRPRtGeometry
{
    uint indexOffset;
    uint vertexOffset;
    uint materialSlot;
    uint flags;
    float4 albedo;     // linear base color, albedo atlas slice or -1
    float4 emission;   // linear emission, translucency
    float4 albedoST;
    float4 pbr;        // x: metallic, y: perceptual roughness, z: specular, w: reserved
    float4 giDiffuse;  // shared GI bounce tint; w is the diffuse weight (1 - metallic)
    float4 giEmission; // shared GI emission and translucency
};

struct GRRPRtHit
{
    float distance;
    uint geometry;
    uint primitive;
    float2 barycentrics;
    float3x4 worldToObject;
    bool frontFace;
};

struct GRRPRtSurface
{
    float3 normal;
    float3 baseColor;  // linear textured base color (before metallic split)
    float3 albedo;     // diffuse albedo (baseColor * (1 - metallic), or shared GI tint when giBounce=true)
    float3 emission;
    float metallic;
    float roughness;   // perceptual roughness [0..1]
    float specular;    // dielectric specular control [0..1]
    float translucency;
    float2 uv;
    bool twoSided;
    bool foliage;
    bool frontFace;
};

RaytracingAccelerationStructure _GRRPRayTracingScene;
StructuredBuffer<GRRPRtGeometry> _GRRPRtGeometries;
StructuredBuffer<uint> _GRRPRtInstanceRecords;
ByteAddressBuffer _GRRPRtIndices;
ByteAddressBuffer _GRRPRtAttributes;
StructuredBuffer<GRRPMaterialSlot> _GRRPRtMaterials;
Texture2DArray<float> _GRRPRtAlphaAtlas;
Texture2DArray<float4> _GRRPRtAlbedoAtlas;
SamplerState grrp_rt_linear_repeat_sampler;

float4 _GRRPRtParams; // x: min ray start, y: ray start in pixel footprints, z: secondary ray start, w: has masked
float4 _GRRPRtCounts; // x: geometry record count, y: TLAS instance count, z: uses source meshes (1/0), w: reserved

bool GRRPRtHasMaskedGeometry() { return _GRRPRtParams.w >= 0.5; }
bool GRRPRtUsesSourceMeshes() { return _GRRPRtCounts.z >= 0.5; }
uint GRRPRtRecordCount() { return (uint)_GRRPRtCounts.x; }
uint GRRPRtInstanceCount() { return (uint)_GRRPRtCounts.y; }

uint GRRPRtResolveRecord(uint instanceId)
{
    uint instanceCount = GRRPRtInstanceCount();
    uint recordCount = GRRPRtRecordCount();
    if (instanceCount == 0u || recordCount == 0u)
        return 0u;
    uint safeInstance = min(instanceId, instanceCount - 1u);
    return min(_GRRPRtInstanceRecords[safeInstance], recordCount - 1u);
}

float3 GRRPRtSanitizeColor(float3 c)
{
    return isfinite(c) ? max(c, 0.0) : 0.0;
}

// Start distance of a ray leaving a rasterized receiver. Automatically adapts to tight biases in
// SourceMeshes mode and wider simplification-safe biases in Proxies mode.
float GRRPRtRayStart(float pixelFootprint)
{
    return max(_GRRPRtParams.x, _GRRPRtParams.y * pixelFootprint);
}

// Start distance of a ray leaving a traced hit (secondary bounce or shadow ray).
float GRRPRtSecondaryRayStart()
{
    return _GRRPRtParams.z;
}

// Proxy shadow origins use a scaled fraction of the per-mode ray start parameters so shadows
// stay tight while still avoiding simplified proxy self-intersection.
#define GRRP_RT_PROXY_SHADOW_PIXEL_SCALE 0.5
#define GRRP_RT_PROXY_SHADOW_MIN_SCALE 0.2

// Normal-offset origin for rays leaving a rasterized G-buffer surface (shadows, direct lights, PT).
float3 GRRPRtShadowOrigin(float3 position, float3 facingNormal, float pixelFootprint)
{
    float bias = GRRPRtUsesSourceMeshes()
        ? (pixelFootprint * _GRRPRtParams.y + _GRRPRtParams.x)
        : (pixelFootprint * (_GRRPRtParams.y * GRRP_RT_PROXY_SHADOW_PIXEL_SCALE) + _GRRPRtParams.x * GRRP_RT_PROXY_SHADOW_MIN_SCALE);
    return position + facingNormal * bias;
}

float3 GRRPRtHitPosition(float3 origin, float3 direction, GRRPRtHit hit)
{
    return origin + direction * hit.distance;
}

uint3 GRRPRtTriangle(GRRPRtGeometry g, uint primitive)
{
    return _GRRPRtIndices.Load3((g.indexOffset + primitive * 3u) * 4u) + g.vertexOffset;
}

float2 GRRPRtTexcoord(uint vertex)
{
    uint packed = _GRRPRtAttributes.Load(vertex * 8u + 4u);
    return f16tof32(uint2(packed & 0xffffu, packed >> 16));
}

float3 GRRPRtNormal(uint vertex)
{
    uint packed = _GRRPRtAttributes.Load(vertex * 8u);
    float2 e = float2((int)(packed << 16) >> 16, (int)packed >> 16) / 32767.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.xy += float2(n.x >= 0.0 ? -t : t, n.y >= 0.0 ? -t : t);
    return normalize(n);
}

float2 GRRPRtInterpolateTexcoord(uint3 tri, float2 barycentrics)
{
    return GRRPRtTexcoord(tri.x) * (1.0 - barycentrics.x - barycentrics.y) +
        GRRPRtTexcoord(tri.y) * barycentrics.x + GRRPRtTexcoord(tri.z) * barycentrics.y;
}

bool GRRPRtAlphaPass(uint geometry, uint primitive, float2 barycentrics)
{
    GRRPRtGeometry g = _GRRPRtGeometries[geometry];
    float2 uv = GRRPRtInterpolateTexcoord(GRRPRtTriangle(g, primitive), barycentrics);
    GRRPMaterialSlot slot = _GRRPRtMaterials[g.materialSlot];
    float2 atlasUV = uv * slot.alphaST.xy + slot.alphaST.zw;
    // A coarser mip keeps thin cutouts stable between frames, like the raster alpha boost.
    float alpha = _GRRPRtAlphaAtlas.SampleLevel(grrp_rt_linear_repeat_sampler, float3(atlasUV, slot.alphaSlice), 1.0);
    return alpha >= slot.alphaCutoff;
}

RayDesc GRRPRtRay(float3 origin, float3 direction, float tMin, float tMax)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.TMin = tMin;
    ray.Direction = direction;
    ray.TMax = tMax;
    return ray;
}

bool GRRPRtRayValid(float3 origin, float3 direction, float tMin, float tMax)
{
    float dirLenSq = dot(direction, direction);
    return all(isfinite(origin)) && all(isfinite(direction)) &&
        isfinite(tMin) && isfinite(tMax) &&
        tMin >= 0.0 && tMax > tMin &&
        dirLenSq > 1e-10 && isfinite(dirLenSq);
}

bool GRRPRtTraceClosestEx(float3 origin, float3 direction, float tMin, float tMax, uint mask, uint extraRayFlags, out GRRPRtHit hit)
{
    hit = (GRRPRtHit)0;
    if (!GRRPRtRayValid(origin, direction, tMin, tMax))
        return false;
    uint rayFlags = RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | extraRayFlags |
        (GRRPRtHasMaskedGeometry() ? 0u : RAY_FLAG_FORCE_OPAQUE);
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_GRRPRayTracingScene, rayFlags, mask, GRRPRtRay(origin, direction, tMin, tMax));
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
            GRRPRtAlphaPass(GRRPRtResolveRecord(query.CandidateInstanceID()), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    hit.distance = query.CommittedRayT();
    hit.geometry = GRRPRtResolveRecord(query.CommittedInstanceID());
    hit.primitive = query.CommittedPrimitiveIndex();
    hit.barycentrics = query.CommittedTriangleBarycentrics();
    hit.worldToObject = query.CommittedWorldToObject3x4();
    hit.frontFace = query.CommittedTriangleFrontFace();
    return true;
}

bool GRRPRtTraceClosest(float3 origin, float3 direction, float tMin, float tMax, uint mask, out GRRPRtHit hit)
{
    return GRRPRtTraceClosestEx(origin, direction, tMin, tMax, mask, 0u, hit);
}

// Any hit ends the search. The distance of that hit estimates the blocker for soft shadows.
bool GRRPRtTraceOcclusion(float3 origin, float3 direction, float tMin, float tMax, uint mask, out float blocker)
{
    blocker = 0.0;
    if (!GRRPRtRayValid(origin, direction, tMin, tMax))
        return false;
    uint rayFlags = RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES |
        (GRRPRtHasMaskedGeometry() ? 0u : RAY_FLAG_FORCE_OPAQUE);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_GRRPRayTracingScene, rayFlags, mask, GRRPRtRay(origin, direction, tMin, tMax));
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
            GRRPRtAlphaPass(GRRPRtResolveRecord(query.CandidateInstanceID()), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    blocker = query.CommittedRayT();
    return true;
}

bool GRRPRtTraceAnyHit(float3 origin, float3 direction, float tMin, float tMax, uint mask)
{
    float blocker;
    return GRRPRtTraceOcclusion(origin, direction, tMin, tMax, mask, blocker);
}

float3 GRRPRtHitNormal(GRRPRtHit hit, uint3 tri)
{
    float3 b = float3(1.0 - hit.barycentrics.x - hit.barycentrics.y, hit.barycentrics);
    float3 normalOS = GRRPRtNormal(tri.x) * b.x + GRRPRtNormal(tri.y) * b.y + GRRPRtNormal(tri.z) * b.z;
    // Normals use the inverse transpose under non-uniform instance transforms.
    float3 normalWS = mul(normalOS, (float3x3)hit.worldToObject);
    float lenSq = dot(normalWS, normalWS);
    return (lenSq > 1e-8 && isfinite(lenSq)) ? normalWS * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
}

float3 GRRPRtHitBaseColor(GRRPRtGeometry g, float2 uv)
{
    float3 albedo = g.albedo.rgb;
    if (g.albedo.w >= 0.0)
    {
        float2 atlasUV = uv * g.albedoST.xy + g.albedoST.zw;
        albedo *= _GRRPRtAlbedoAtlas.SampleLevel(grrp_rt_linear_repeat_sampler, float3(atlasUV, g.albedo.w), 1.0).rgb;
    }
    return GRRPRtSanitizeColor(albedo);
}

float3 GRRPRtHitBaseColor(GRRPRtGeometry g, GRRPRtHit hit, uint3 tri)
{
    return GRRPRtHitBaseColor(g, GRRPRtInterpolateTexcoord(tri, hit.barycentrics));
}

GRRPRtSurface GRRPRtHitSurface(GRRPRtHit hit, bool giBounce = false)
{
    GRRPRtGeometry g = _GRRPRtGeometries[hit.geometry];
    uint3 tri = GRRPRtTriangle(g, hit.primitive);
    float2 uv = GRRPRtInterpolateTexcoord(tri, hit.barycentrics);
    float3 baseColor = GRRPRtHitBaseColor(g, uv);

    GRRPRtSurface s;
    s.normal = GRRPRtHitNormal(hit, tri);
    s.baseColor = baseColor;
    s.albedo = GRRPRtSanitizeColor(giBounce ? g.giDiffuse.rgb : baseColor * g.giDiffuse.w);
    float4 emission = giBounce ? g.giEmission : g.emission;
    s.emission = GRRPRtSanitizeColor(emission.rgb);
    s.metallic = saturate(g.pbr.x);
    s.roughness = saturate(g.pbr.y);
    s.specular = saturate(g.pbr.z);
    s.translucency = isfinite(emission.w) ? saturate(emission.w) : 0.0;
    s.uv = uv;
    s.twoSided = (g.flags & (GRRP_RT_TWO_SIDED | (giBounce ? GRRP_RT_GI_TWO_SIDED : 0u))) != 0u;
    s.foliage = (g.flags & GRRP_RT_FOLIAGE) != 0u;
    s.frontFace = hit.frontFace;
    return s;
}

float3 GRRPRtDebugColor(GRRPRtHit hit, bool normals)
{
    GRRPRtGeometry g = _GRRPRtGeometries[hit.geometry];
    uint3 tri = GRRPRtTriangle(g, hit.primitive);
    return normals ? GRRPRtHitNormal(hit, tri) * 0.5 + 0.5 : GRRPRtHitBaseColor(g, hit, tri);
}

#endif
