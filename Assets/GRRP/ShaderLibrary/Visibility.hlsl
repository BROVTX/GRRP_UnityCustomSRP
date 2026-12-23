#ifndef GRRP_VISIBILITY_INCLUDED
#define GRRP_VISIBILITY_INCLUDED

#include "Geometry/GeometryFetch.hlsl"
#include "Geometry/ImpostorData.hlsl"
#include "Geometry/TessellationData.hlsl"
#include "Wind.hlsl"

#define GRRP_TILE_SIZE 8
#define GRRP_NO_MATERIAL 0xFFFFu

float4x4 _GRRPViewProj;
float4 _GRRPViewPosition;
float4 _GRRPRasterParams;

Texture2D<uint> _GRRPVisibility;
Texture2D<uint2> _GRRPTessVisibilityData;
uint _GRRPTessVisibleBase;
Texture2D<uint> _GRRPMaterialMap;
Texture2D<float> _GRRPDepth;
StructuredBuffer<uint> _GRRPTileList;
StructuredBuffer<uint2> _GRRPMaterialTiles;
uint _GRRPMaterialIndex;

struct GRRPBarycentrics
{
    float3 lambda;
    float3 ddx;
    float3 ddy;
};

GRRPBarycentrics GRRPComputeBarycentrics(float4 c0, float4 c1, float4 c2, float2 ndc, float2 screenSize)
{
    GRRPBarycentrics b;
    float3 invW = rcp(float3(c0.w, c1.w, c2.w));
    float2 p0 = c0.xy * invW.x;
    float2 p1 = c1.xy * invW.y;
    float2 p2 = c2.xy * invW.z;
    float2 e0 = p2 - p1;
    float2 e1 = p0 - p1;
    float det = e0.x * e1.y - e0.y * e1.x;
    float invDet = abs(det) > 1e-20 ? rcp(det) : 0.0;

    float3 dx = float3(p1.y - p2.y, p2.y - p0.y, p0.y - p1.y) * invDet * invW;
    float3 dy = float3(p2.x - p1.x, p0.x - p2.x, p1.x - p0.x) * invDet * invW;
    float dxSum = dx.x + dx.y + dx.z;
    float dySum = dy.x + dy.y + dy.z;

    float2 delta = ndc - p0;
    float interpInvW = invW.x + delta.x * dxSum + delta.y * dySum;
    float interpW = rcp(interpInvW);
    b.lambda.x = interpW * (invW.x + delta.x * dx.x + delta.y * dy.x);
    b.lambda.y = interpW * (delta.x * dx.y + delta.y * dy.y);
    b.lambda.z = interpW * (delta.x * dx.z + delta.y * dy.z);

    float2 pixelToNdc = 2.0 / screenSize;
    dx *= pixelToNdc.x;
    dy *= -pixelToNdc.y;
    dxSum *= pixelToNdc.x;
    dySum *= -pixelToNdc.y;

    float interpWx = rcp(interpInvW + dxSum);
    float interpWy = rcp(interpInvW + dySum);
    b.ddx = interpWx * (b.lambda * interpInvW + dx) - b.lambda;
    b.ddy = interpWy * (b.lambda * interpInvW + dy) - b.lambda;
    return b;
}

float2 GRRPPixelToNdc(float2 pixel)
{
    float2 ndc = pixel * _GRRPScreenSize.zw * 2.0 - 1.0;
    return float2(ndc.x, -ndc.y);
}

float3 GRRPRayTriangle(float3 origin, float3 direction, float3 a, float3 b, float3 c)
{
    float3 e1 = b - a;
    float3 e2 = c - a;
    float3 p = cross(direction, e2);
    float det = dot(e1, p);
    float inv = abs(det) > 1e-20 ? rcp(det) : 0.0;
    float3 t = origin - a;
    float u = dot(t, p) * inv;
    float v = dot(direction, cross(t, e1)) * inv;
    return float3(1.0 - u - v, u, v);
}

void GRRPPixelRay(float2 pixel, out float3 origin, out float3 direction)
{
    float2 ndc = GRRPPixelToNdc(pixel);
    float4 nearPoint = mul(_GRRPRelativeInvViewProj, float4(ndc, UNITY_NEAR_CLIP_VALUE, 1.0));
    float4 farPoint = mul(_GRRPRelativeInvViewProj, float4(ndc, 0.5, 1.0));
    origin = nearPoint.xyz / nearPoint.w;
    direction = farPoint.xyz / farPoint.w - origin;
}

GRRPBarycentrics GRRPCameraRelativeBarycentrics(float3 w0, float3 w1, float3 w2, float2 pixel)
{
    float3 o, d;
    GRRPBarycentrics b;
    GRRPPixelRay(pixel, o, d);
    b.lambda = GRRPRayTriangle(o, d, w0, w1, w2);
    GRRPPixelRay(pixel + float2(1, 0), o, d);
    b.ddx = GRRPRayTriangle(o, d, w0, w1, w2) - b.lambda;
    GRRPPixelRay(pixel + float2(0, 1), o, d);
    b.ddy = GRRPRayTriangle(o, d, w0, w1, w2) - b.lambda;
    return b;
}

float GRRPInterpolate(GRRPBarycentrics b, float a0, float a1, float a2) { return dot(b.lambda, float3(a0, a1, a2)); }
float2 GRRPInterpolate(GRRPBarycentrics b, float2 a0, float2 a1, float2 a2) { return b.lambda.x * a0 + b.lambda.y * a1 + b.lambda.z * a2; }
float3 GRRPInterpolate(GRRPBarycentrics b, float3 a0, float3 a1, float3 a2) { return b.lambda.x * a0 + b.lambda.y * a1 + b.lambda.z * a2; }
float4 GRRPInterpolate(GRRPBarycentrics b, float4 a0, float4 a1, float4 a2) { return b.lambda.x * a0 + b.lambda.y * a1 + b.lambda.z * a2; }
float2 GRRPDerivativeX(GRRPBarycentrics b, float2 a0, float2 a1, float2 a2) { return b.ddx.y * (a1 - a0) + b.ddx.z * (a2 - a0); }
float2 GRRPDerivativeY(GRRPBarycentrics b, float2 a0, float2 a1, float2 a2) { return b.ddy.y * (a1 - a0) + b.ddy.z * (a2 - a0); }

uint GRRPQuadNeighborX(uint value, uint2 pixel)
{
    float lo = float(value & 0xFFFFu);
    float hi = float(value >> 16);
    float dlo = ddx_fine(lo);
    float dhi = ddx_fine(hi);
    bool odd = (pixel.x & 1u) != 0;
    return uint(odd ? lo - dlo : lo + dlo) | (uint(odd ? hi - dhi : hi + dhi) << 16);
}

uint GRRPQuadNeighborY(uint value, uint2 pixel)
{
    float lo = float(value & 0xFFFFu);
    float hi = float(value >> 16);
    float dlo = ddy_fine(lo);
    float dhi = ddy_fine(hi);
    bool odd = (pixel.y & 1u) != 0;
    return uint(odd ? lo - dlo : lo + dlo) | (uint(odd ? hi - dhi : hi + dhi) << 16);
}

float4 GRRPResolveTileVertex(uint vertexID, uint instanceID)
{
    uint2 range = _GRRPMaterialTiles[_GRRPMaterialIndex];
    if (instanceID >= range.y)
        return float4(2.0, 2.0, 2.0, 1.0);
    uint tile = _GRRPTileList[range.x + instanceID];
    uint2 tileXY = uint2(tile & 0xFFFFu, tile >> 16);
    uint2 corner = uint2((vertexID == 1 || vertexID == 2 || vertexID == 4) ? 1u : 0u, (vertexID == 2 || vertexID == 4 || vertexID == 5) ? 1u : 0u);
    float2 pixel = min(float2((tileXY + corner) * GRRP_TILE_SIZE), _GRRPScreenSize.xy);
    return float4(GRRPPixelToNdc(pixel), UNITY_NEAR_CLIP_VALUE, 1.0);
}

float2 GRRPCameraRelativeVelocity(float3 current, float3 previous)
{
    return GRRPComputeVelocity(mul(_GRRPRelativeNonJitteredViewProj, float4(current, 1.0)),
        mul(_GRRPRelativePrevViewProj, float4(previous, 1.0)));
}

struct GRRPResolvedPixel
{
    SurfaceInput input;
    float2 velocity;
    uint list;
    uint shadingHint;
};

float3 GRRPTessLocalPosition(GRRPInstance instance, float3 relative, float3 fallback)
{
    float3 a = float3(instance.objectToWorld0.x, instance.objectToWorld1.x, instance.objectToWorld2.x);
    float3 b = float3(instance.objectToWorld0.y, instance.objectToWorld1.y, instance.objectToWorld2.y);
    float3 c = float3(instance.objectToWorld0.z, instance.objectToWorld1.z, instance.objectToWorld2.z);
    float3 bxC = cross(b, c);
    float det = dot(a, bxC);
    if (abs(det) < 1e-12)
        return fallback;
    float3 translation = float3(instance.objectToWorld0.w, instance.objectToWorld1.w, instance.objectToWorld2.w);
    float3 v = relative - (translation - _GRRPCameraOrigin);
    return float3(dot(bxC, v), dot(cross(c, a), v), dot(cross(a, b), v)) / det;
}

void GRRPResolveClusterTriangle(uint visibleIndex, uint triangleIndex, float2 pixel, inout GRRPResolvedPixel r)
{
    uint2 entry = _GRRPVisible[visibleIndex];
    uint instanceIndex = GRRPEntryInstance(entry);
    GRRPInstance instance = _GRRPInstances[instanceIndex];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    GRRPMeshData mesh = _GRRPMeshes[instance.meshIndex];
    uint address = GRRPClusterAddress(cluster, mesh);
    uint vertexCount = GRRPClusterVertexCount(cluster.counts);
    GRRPClusterCodec codec = GRRPLoadCodec(address, vertexCount);
    uint3 tri = min(GRRPLoadTriangle(codec, triangleIndex), vertexCount - 1);

    GRRPVertex v0 = GRRPLoadVertex(codec, tri.x);
    GRRPVertex v1 = GRRPLoadVertex(codec, tri.y);
    GRRPVertex v2 = GRRPLoadVertex(codec, tri.z);

    uint wpoMatSlot = _GRRPInstanceMaterials[instance.materialOffset + GRRPClusterSubmesh(cluster.counts)];
    GRRPMaterialSlot wpoMat = _GRRPMaterials[wpoMatSlot];
    bool hasNativeWpo = (wpoMat.flags & GRRP_MATERIAL_WPO) != 0u && wpoMat.wpoParams0.x * _GRRPWindParams0.x > 1e-5;
    float3 restV0 = v0.position;
    float3 restV1 = v1.position;
    float3 restV2 = v2.position;
    bool wpoIsPart = (instance.flags & GRRP_INSTANCE_PART) != 0u;
    float4 wpoRootM0 = instance.objectToWorld0;
    float4 wpoRootM1 = instance.objectToWorld1;
    float4 wpoRootM2 = instance.objectToWorld2;
    float4 wpoPrevRootM0 = instance.prevObjectToWorld0;
    float4 wpoPrevRootM1 = instance.prevObjectToWorld1;
    float4 wpoPrevRootM2 = instance.prevObjectToWorld2;
    float3 wpoRootMin = mesh.aabbMin;
    float3 wpoRootMax = mesh.aabbMax;
    if (hasNativeWpo)
    {
        if (wpoIsPart)
        {
            GRRPInstance rootInst = _GRRPInstances[asuint(instance.assemblyParams.z)];
            GRRPMeshData rootMesh = _GRRPMeshes[rootInst.meshIndex];
            wpoRootM0 = rootInst.objectToWorld0;
            wpoRootM1 = rootInst.objectToWorld1;
            wpoRootM2 = rootInst.objectToWorld2;
            wpoPrevRootM0 = rootInst.prevObjectToWorld0;
            wpoPrevRootM1 = rootInst.prevObjectToWorld1;
            wpoPrevRootM2 = rootInst.prevObjectToWorld2;
            wpoRootMin = rootMesh.aabbMin;
            wpoRootMax = rootMesh.aabbMax;
        }
        v0.position += GRRPEvaluateMaterialWPOInFrame(restV0, v0.normal, v0.uv, v0.color, wpoRootMin, wpoRootMax, instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, wpoRootM0, wpoRootM1, wpoRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.z, 0.0);
        v1.position += GRRPEvaluateMaterialWPOInFrame(restV1, v1.normal, v1.uv, v1.color, wpoRootMin, wpoRootMax, instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, wpoRootM0, wpoRootM1, wpoRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.z, 0.0);
        v2.position += GRRPEvaluateMaterialWPOInFrame(restV2, v2.normal, v2.uv, v2.color, wpoRootMin, wpoRootMax, instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, wpoRootM0, wpoRootM1, wpoRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.z, 0.0);
    }

    float3 p0 = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, v0.position, _GRRPCameraOrigin);
    float3 p1 = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, v1.position, _GRRPCameraOrigin);
    float3 p2 = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, v2.position, _GRRPCameraOrigin);
    bool displaced = visibleIndex >= _GRRPTessVisibleBase;
    float3 baseFace = cross(p1 - p0, p2 - p0);
    GRRPBarycentrics b;
    float3 position;
    float3 displacedFace = 0;
    bool front;
    [branch]
    if (displaced)
    {
        uint2 data = _GRRPTessVisibilityData.Load(int3(pixel, 0));
        float2 yz, dx, dy;
        GRRPTessUnpackSurface(data, yz, dx, dy, displacedFace, front);
        b.lambda = float3(1.0 - yz.x - yz.y, yz);
        b.ddx = float3(-dx.x - dx.y, dx);
        b.ddy = float3(-dy.x - dy.y, dy);
        float depth = _GRRPDepth.Load(int3(pixel, 0));
        position = GRRPReconstructCameraRelativePosition(pixel * _GRRPScreenSize.zw, depth);
    }
    else
    {
        b = GRRPCameraRelativeBarycentrics(p0, p1, p2, pixel);
        position = GRRPInterpolate(b, p0, p1, p2);
        float mirror = dot(instance.objectToWorld0.xyz, cross(instance.objectToWorld1.xyz, instance.objectToWorld2.xyz)) < 0.0 ? -1.0 : 1.0;
        front = dot(baseFace, -p0) * mirror >= 0.0;
    }

    float3 positionOS = GRRPInterpolate(b, v0.position, v1.position, v2.position);
    if (displaced)
        positionOS = GRRPTessLocalPosition(instance, position, positionOS);
    float3 normalOS = GRRPInterpolate(b, v0.normal, v1.normal, v2.normal);
    float4 tangentOS = GRRPTriangleTangent(v0.position, v1.position, v2.position, v0.uv, v1.uv, v2.uv, normalize(normalOS));
    float3 normalWS = normalize(GRRPTransformNormal(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, normalOS));
    if (displaced && dot(baseFace, baseFace) > 1e-24)
    {
        baseFace = normalize(baseFace);
        displacedFace *= dot(displacedFace, baseFace) < 0.0 ? -1.0 : 1.0;
        float orientation = dot(baseFace, normalWS) < 0.0 ? -1.0 : 1.0;
        float3 corrected = normalWS + orientation * (displacedFace - baseFace);
        if (dot(corrected, corrected) > 1e-8)
            normalWS = normalize(corrected);
    }
    float3 tangentWS = GRRPTransformDirection(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, tangentOS.xyz);
    tangentWS = normalize(tangentWS - normalWS * dot(normalWS, tangentWS) + 1e-6);
    if (!front)
        normalWS = -normalWS;

    r.input.positionWS = position + _GRRPCameraOrigin;
    r.input.positionOS = positionOS;
    r.input.viewDirectionWS = normalize(-position);
    r.input.normalWS = normalWS;
    r.input.tangentWS = float4(tangentWS, tangentOS.w);
    r.input.uv0 = GRRPInterpolate(b, v0.uv, v1.uv, v2.uv);
    r.input.uv0Ddx = GRRPDerivativeX(b, v0.uv, v1.uv, v2.uv) * _GRRPTextureDerivativeScale;
    r.input.uv0Ddy = GRRPDerivativeY(b, v0.uv, v1.uv, v2.uv) * _GRRPTextureDerivativeScale;
    r.input.color = GRRPInterpolate(b, v0.color, v1.color, v2.color);
    r.input.isFrontFace = front;
    r.input.instanceID = instanceIndex;

    float3 prevPositionOS = positionOS;
    if (hasNativeWpo)
    {
        float3 pv0 = restV0 + GRRPEvaluateMaterialWPOInFrame(restV0, v0.normal, v0.uv, v0.color, wpoRootMin, wpoRootMax, instance.prevObjectToWorld0, instance.prevObjectToWorld1, instance.prevObjectToWorld2, wpoPrevRootM0, wpoPrevRootM1, wpoPrevRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.w, 0.0);
        float3 pv1 = restV1 + GRRPEvaluateMaterialWPOInFrame(restV1, v1.normal, v1.uv, v1.color, wpoRootMin, wpoRootMax, instance.prevObjectToWorld0, instance.prevObjectToWorld1, instance.prevObjectToWorld2, wpoPrevRootM0, wpoPrevRootM1, wpoPrevRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.w, 0.0);
        float3 pv2 = restV2 + GRRPEvaluateMaterialWPOInFrame(restV2, v2.normal, v2.uv, v2.color, wpoRootMin, wpoRootMax, instance.prevObjectToWorld0, instance.prevObjectToWorld1, instance.prevObjectToWorld2, wpoPrevRootM0, wpoPrevRootM1, wpoPrevRootM2, wpoIsPart, _GRRPViewPosition.xyz, wpoMat.wpoParams0, wpoMat.wpoParams1, _GRRPWindParams0, _GRRPWindParams1, _GRRPWindParams1.w, 0.0);
        prevPositionOS = GRRPInterpolate(b, pv0, pv1, pv2);
    }
    else if ((instance.flags & GRRP_INSTANCE_SKINNED) != 0u)
    {
        r.shadingHint |= 2u;
        uint prevSlot = _GRRPPageTable[mesh.pageTableOffset + mesh.pageCount + cluster.page];
        if (prevSlot != GRRP_INVALID)
        {
            uint prevAddress = prevSlot * GRRP_PAGE_SIZE + cluster.dataOffset;
            GRRPClusterCodec prevCodec = GRRPLoadCodec(prevAddress, vertexCount);
            float3 pv0 = GRRPLoadPosition(prevCodec, tri.x);
            float3 pv1 = GRRPLoadPosition(prevCodec, tri.y);
            float3 pv2 = GRRPLoadPosition(prevCodec, tri.z);
            prevPositionOS = GRRPInterpolate(b, pv0, pv1, pv2);
        }
    }

    float3 previous = GRRPTransformPointRelative(instance.prevObjectToWorld0, instance.prevObjectToWorld1,
        instance.prevObjectToWorld2, prevPositionOS, _GRRPPrevCameraOrigin);
    r.velocity = GRRPCameraRelativeVelocity(position, previous);
}

void GRRPResolveVoxel(uint visibleIndex, uint triangleIndex, float2 pixel, inout GRRPResolvedPixel r)
{
    uint2 entry = _GRRPVisible[visibleIndex];
    uint instanceIndex = GRRPEntryInstance(entry);
    GRRPInstance instance = _GRRPInstances[instanceIndex];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    GRRPMeshData mesh = _GRRPMeshes[instance.meshIndex];
    uint address = GRRPClusterAddress(cluster, mesh);
    GRRPVoxel voxel = GRRPLoadVoxel(address, triangleIndex >> 2);

    float deviceDepth = _GRRPDepth.Load(int3(pixel, 0));
    // Recover the surface point before its additional raster offset.
    float3 position = GRRPReconstructCameraRelativePosition((pixel - _GRRPVoxelJitter.xy) * _GRRPScreenSize.zw, deviceDepth);
    float3 center = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, voxel.center, _GRRPCameraOrigin);
    float3 normalWS = normalize(GRRPTransformNormal(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, voxel.normal));
    float3 tangentWS = normalize(cross(normalWS, abs(normalWS.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));

    float footprint = voxel.halfSize * 2.0 * GRRPMaxScale(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2);
    r.input.positionWS = position + _GRRPCameraOrigin;
    r.input.positionOS = voxel.center;
    r.input.viewDirectionWS = normalize(-position);
    r.input.normalWS = normalWS;
    r.input.tangentWS = float4(tangentWS, 1.0);
    r.input.uv0 = voxel.uv;
    r.input.uv0Ddx = float2(1.0 / 64.0, 0.0);
    r.input.uv0Ddy = float2(0.0, 1.0 / 64.0);
    r.input.color = 1.0;
    r.input.isFrontFace = true;
    r.input.instanceID = instanceIndex;
    r.shadingHint = footprint > 0.0 ? 1u : 0u;

    float3 previousCenter = GRRPTransformPointRelative(instance.prevObjectToWorld0, instance.prevObjectToWorld1,
        instance.prevObjectToWorld2, voxel.center, _GRRPPrevCameraOrigin);
    r.velocity = GRRPCameraRelativeVelocity(position, previousCenter + (position - center));
}

float3 GRRPTerrainNormal(GRRPTerrain terrain, float2 texel)
{
    float texelSize = terrain.size.x / float(terrain.resolution - 1u);
    float hL = GRRPTerrainHeight(terrain, texel - float2(1, 0), sampler_LinearClamp);
    float hR = GRRPTerrainHeight(terrain, texel + float2(1, 0), sampler_LinearClamp);
    float hD = GRRPTerrainHeight(terrain, texel - float2(0, 1), sampler_LinearClamp);
    float hU = GRRPTerrainHeight(terrain, texel + float2(0, 1), sampler_LinearClamp);
    return normalize(float3(hL - hR, 2.0 * texelSize, hD - hU));
}

void GRRPResolveTerrain(uint visibleIndex, uint triangleIndex, float2 pixel, inout GRRPResolvedPixel r)
{
    uint2 entry = _GRRPVisible[visibleIndex];
    GRRPTerrain terrain = _GRRPTerrains[GRRPEntryInstance(entry)];
    uint2 quad;
    uint3 tri = GRRPTerrainTriangle(triangleIndex, quad);
    uint stride = GRRP_TERRAIN_PATCH_QUADS + 1;
    float3 v0 = GRRPTerrainLocalVertex(terrain, entry.y, uint2(tri.x % stride, tri.x / stride), _GRRPCameraOrigin.xz, sampler_LinearClamp);
    float3 v1 = GRRPTerrainLocalVertex(terrain, entry.y, uint2(tri.y % stride, tri.y / stride), _GRRPCameraOrigin.xz, sampler_LinearClamp);
    float3 v2 = GRRPTerrainLocalVertex(terrain, entry.y, uint2(tri.z % stride, tri.z / stride), _GRRPCameraOrigin.xz, sampler_LinearClamp);
    float3 p0 = GRRPPositionRelative(v0, terrain.origin, _GRRPCameraOrigin);
    float3 p1 = GRRPPositionRelative(v1, terrain.origin, _GRRPCameraOrigin);
    float3 p2 = GRRPPositionRelative(v2, terrain.origin, _GRRPCameraOrigin);
    GRRPBarycentrics b = GRRPCameraRelativeBarycentrics(p0, p1, p2, pixel);

    float3 localPosition = GRRPInterpolate(b, v0, v1, v2);
    float3 position = GRRPPositionRelative(localPosition, terrain.origin, _GRRPCameraOrigin);
    float2 invSize = rcp(terrain.size.xz);
    float2 uv0 = v0.xz * invSize;
    float2 uv1 = v1.xz * invSize;
    float2 uv2 = v2.xz * invSize;
    float2 uv = GRRPInterpolate(b, uv0, uv1, uv2);
    float2 texel = uv * float(terrain.resolution - 1u);
    float3 normalWS = GRRPTerrainNormal(terrain, texel);
    float3 tangentWS = normalize(float3(1, 0, 0) - normalWS * normalWS.x);

    r.input.positionWS = position + _GRRPCameraOrigin;
    r.input.positionOS = localPosition;
    r.input.viewDirectionWS = normalize(-position);
    r.input.normalWS = normalWS;
    r.input.tangentWS = float4(tangentWS, -1.0);
    r.input.uv0 = uv;
    r.input.uv0Ddx = GRRPDerivativeX(b, uv0, uv1, uv2) * _GRRPTextureDerivativeScale;
    r.input.uv0Ddy = GRRPDerivativeY(b, uv0, uv1, uv2) * _GRRPTextureDerivativeScale;
    r.input.color = 1.0;
    r.input.isFrontFace = true;
    r.input.instanceID = GRRPEntryInstance(entry);
    r.velocity = GRRPCameraRelativeVelocity(position, GRRPPositionRelative(localPosition, terrain.origin, _GRRPPrevCameraOrigin));
}

float2 GRRPImpostorDerivative(GRRPImpostorProjection card, uint address, uint view, uint3 texel, float2 pixel)
{
    float2 uv;
    if (!GRRPImpostorPlane(card, GRRPImpostorPixelToNdc(pixel, _GRRPScreenSize.xy), uv))
        return 0.0;
    uint3 neighbor = GRRPImpostorTexel(_GRRPPagePool, address, view, uv);
    if (GRRPImpostorCoverage(neighbor) == 0u || GRRPImpostorMaterial(neighbor) != GRRPImpostorMaterial(texel))
        return 0.0;
    return (GRRPImpostorUV(neighbor) - GRRPImpostorUV(texel)) * _GRRPTextureDerivativeScale;
}

void GRRPResolveImpostor(uint2 entry, float2 pixel, inout GRRPResolvedPixel r)
{
    uint index = GRRPEntryInstance(entry);
    uint view = GRRPEntryLevel(entry);
    GRRPInstance instance = _GRRPInstances[index];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    uint address = GRRPClusterAddress(cluster, _GRRPMeshes[instance.meshIndex]);
    GRRPImpostorProjection card = GRRPProjectImpostor(instance, cluster, view, _GRRPRelativeViewProj, _GRRPCameraOrigin);
    float2 ndc = GRRPImpostorPixelToNdc(pixel, _GRRPScreenSize.xy);
    float2 coord;
    GRRPImpostorPlane(card, ndc, coord);
    uint3 texel = GRRPImpostorTexel(_GRRPPagePool, address, view, clamp(coord, -1.0, 1.0));
    float offset = GRRPImpostorDepth(texel);
    float2 surfaceCoord;
    float4 clip;
    GRRPImpostorSurface(card, ndc, offset, surfaceCoord, clip);
    float3 local = cluster.center + card.rightOS * surfaceCoord.x + card.upOS * surfaceCoord.y + card.forwardOS * offset;
    // Feed one surface point through the current and previous transforms, just like triangles.
    float3 position = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1,
        instance.objectToWorld2, local, _GRRPCameraOrigin);
    float3 normal = normalize(GRRPTransformNormal(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2,
        GRRPDecodeNormal(texel.z)));
    float3 tangent = GRRPTransformDirection(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, card.rightOS);
    tangent -= normal * dot(normal, tangent);
    if (dot(tangent, tangent) < 1e-8)
        tangent = cross(abs(normal.y) < 0.95 ? float3(0, 1, 0) : float3(1, 0, 0), normal);

    r.input.positionWS = position + _GRRPCameraOrigin;
    r.input.positionOS = local;
    r.input.viewDirectionWS = normalize(-position);
    r.input.normalWS = normal;
    r.input.tangentWS = float4(normalize(tangent), 1.0);
    r.input.uv0 = GRRPImpostorUV(texel);
    r.input.uv0Ddx = GRRPImpostorDerivative(card, address, view, texel, pixel + float2(1, 0));
    r.input.uv0Ddy = GRRPImpostorDerivative(card, address, view, texel, pixel + float2(0, 1));
    r.input.color = float4(GRRPImpostorColor(texel), 1.0);
    r.input.isFrontFace = true;
    r.input.instanceID = index;
    float3 previous = GRRPTransformPointRelative(instance.prevObjectToWorld0, instance.prevObjectToWorld1,
        instance.prevObjectToWorld2, local, _GRRPPrevCameraOrigin);
    r.velocity = GRRPCameraRelativeVelocity(position, previous);
}

GRRPResolvedPixel GRRPResolvePixel(uint vis, float2 pixel)
{
    GRRPResolvedPixel r = (GRRPResolvedPixel)0;
    uint visibleIndex = GRRPVisibilityIndex(vis);
    uint triangleIndex = GRRPVisibilityTriangle(vis);
    uint2 entry = _GRRPVisible[visibleIndex];
    r.list = GRRPEntryList(entry);
    [branch]
    if (GRRPEntryImpostor(entry))
        GRRPResolveImpostor(entry, pixel, r);
    else if (r.list == GRRP_LIST_TERRAIN)
        GRRPResolveTerrain(visibleIndex, triangleIndex, pixel, r);
    else if (r.list == GRRP_LIST_VOXEL)
        GRRPResolveVoxel(visibleIndex, triangleIndex, pixel, r);
    else
        GRRPResolveClusterTriangle(visibleIndex, triangleIndex, pixel, r);

    r.input.screenUV = pixel * _GRRPScreenSize.zw;
    return r;
}

bool GRRPSelectResolveVisibility(uint2 pixel, out uint vis, out bool valid, out uint2 sourcePixel)
{
    uint material = _GRRPMaterialMap.Load(int3(pixel, 0));
    uint visibility = _GRRPVisibility.Load(int3(pixel, 0));
    valid = material == _GRRPMaterialIndex;

    float self = valid ? 1.0 : 0.0;
    float dxValid = ddx_fine(self);
    float dyValid = ddy_fine(self);
    float neighborX = (pixel.x & 1u) ? self - dxValid : self + dxValid;
    float neighborY = (pixel.y & 1u) ? self - dyValid : self + dyValid;
    float dxNeighborY = ddx_fine(neighborY);
    float diagonal = (pixel.x & 1u) ? neighborY - dxNeighborY : neighborY + dxNeighborY;

    uint visX = GRRPQuadNeighborX(visibility, pixel);
    uint visY = GRRPQuadNeighborY(visibility, pixel);
    uint visD = GRRPQuadNeighborX(visY, pixel);

    vis = visibility;
    sourcePixel = pixel;
    if (!valid)
    {
        if (neighborX > 0.5)
        {
            vis = visX;
            sourcePixel.x ^= 1u;
        }
        else if (neighborY > 0.5)
        {
            vis = visY;
            sourcePixel.y ^= 1u;
        }
        else if (diagonal > 0.5)
        {
            vis = visD;
            sourcePixel ^= 1u;
        }
    }
    return (self + neighborX + neighborY + diagonal) > 0.5 && vis != 0u;
}

#endif
