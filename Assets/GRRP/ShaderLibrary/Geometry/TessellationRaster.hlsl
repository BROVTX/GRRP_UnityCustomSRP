#ifndef GRRP_TESSELLATION_RASTER_INCLUDED
#define GRRP_TESSELLATION_RASTER_INCLUDED

#include "ViewData.hlsl"
#include "ClusterTransform.hlsl"
#include "TessellationData.hlsl"

StructuredBuffer<uint2> _GRRPTessPatches;
StructuredBuffer<GRRPTessMaterial> _GRRPTessMaterials;
Texture2DArray<float> _GRRPTessHeightAtlas;
SamplerState sampler_GRRPTessHeightAtlas;
SamplerState sampler_GRRPAlphaAtlas;

struct GRRPTessControl
{
    float3 local : INTERNALTESSPOS;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float2 parent : TEXCOORD1;
    float3 lodPoint : TEXCOORD2;
    uint instance : TEXCOORD3;
    uint material : TEXCOORD4;
    uint visibility : TEXCOORD5;
};

struct GRRPTessFactors
{
    float edges[3] : SV_TessFactor;
    float inner : SV_InsideTessFactor;
    float3 mips : TEXCOORD0;
};

struct GRRPTessPixel
{
#if defined(GRRP_TESS_SHADOW)
    linear noperspective centroid
#endif
    float4 clip : SV_POSITION;
    float3 relative : TEXCOORD0;
    float2 uv : TEXCOORD1;
    float2 parent : TEXCOORD2;
    nointerpolation uint material : TEXCOORD3;
    nointerpolation uint visibility : TEXCOORD4;
    nointerpolation uint mirrored : TEXCOORD5;
#if defined(GRRP_TESS_WIRE_DEBUG)
    nointerpolation uint microID : TEXCOORD7;
#endif
};

GRRPTessControl TessVert(uint vertex : SV_VertexID, uint patch : SV_InstanceID)
{
    uint2 item = _GRRPTessPatches[patch];
    uint2 entry = _GRRPVisible[item.x];
    uint instanceIndex = GRRPEntryInstance(entry);
    GRRPInstance instance = _GRRPInstances[instanceIndex];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    uint triangleIndex = item.y & 127u;
    uint subpatch = (item.y >> 7u) & 4095u;
    uint3 levels = (item.y >> uint3(19, 22, 25)) & 7u;
    uint level = GRRPTessGridLevel(levels);
    uint grid = 1u << level;
    uint3 numerator = GRRPTessSnapBoundary(GRRPTessGridVertex(subpatch, vertex, grid), level, levels);
    float3 bary = (float3)numerator / grid;

    uint count = GRRPClusterVertexCount(cluster.counts);
    GRRPClusterCodec codec = GRRPLoadCodec(GRRPClusterAddress(cluster, _GRRPMeshes[instance.meshIndex]), count);
    uint3 tri = min(GRRPLoadTriangle(codec, triangleIndex), count - 1u);
    GRRPTessControl o;
    if (level == 0u)
    {
        // Most visible clusters fit the hardware factor with one patch per
        // source triangle. Its control points can fetch the original vertex directly.
        GRRPVertex source = GRRPLoadVertex(codec, tri[vertex]);
        o.local = source.position;
        o.normal = source.normal;
        o.uv = source.uv;
    }
    else
    {
        GRRPVertex a = GRRPLoadVertex(codec, tri.x);
        GRRPVertex b = GRRPLoadVertex(codec, tri.y);
        GRRPVertex c = GRRPLoadVertex(codec, tri.z);
        precise float3 local = bary.x * a.position + bary.y * b.position + bary.z * c.position;
        o.local = local;
        o.normal = bary.x * a.normal + bary.y * b.normal + bary.z * c.normal;
        o.uv = bary.x * a.uv + bary.y * b.uv + bary.z * c.uv;
    }
    o.parent = bary.yz;
    o.lodPoint = GRRPTessLodPoint(instance, o.local);
    o.instance = instanceIndex;
    o.material = GRRPRasterMaterial(instance, cluster);
    o.visibility = GRRPPackVisibility(item.x, triangleIndex);
    return o;
}

float TessFactor(float3 a, float3 b)
{
    return clamp(GRRPTessEdgePixels(a, b) / _GRRPTessLodScreen.z, 1.0, GRRP_TESS_MAX_FACTOR);
}

float TessMip(float2 a, float2 b, float factor, float2 scale)
{
    return clamp(log2(max(1.0, length((a - b) * scale) * 512.0 / factor)), 0.0, 9.0);
}

GRRPTessFactors TessPatch(InputPatch<GRRPTessControl, 3> patch)
{
    GRRPTessFactors o = (GRRPTessFactors)0;
    o.edges[0] = TessFactor(patch[1].lodPoint, patch[2].lodPoint);
    o.edges[1] = TessFactor(patch[2].lodPoint, patch[0].lodPoint);
    o.edges[2] = TessFactor(patch[0].lodPoint, patch[1].lodPoint);
    o.inner = (o.edges[0] + o.edges[1] + o.edges[2]) / 3.0;
    float3 ab = patch[1].lodPoint - patch[0].lodPoint;
    float3 ac = patch[2].lodPoint - patch[0].lodPoint;
    float longest = max(length(ab), max(length(ac), length(ac - ab)));
    float altitude = length(cross(ab, ac)) / max(longest, 1e-8);
    float w = max(_GRRPTessLodOrigin.w, min(GRRPTessClipW(patch[0].lodPoint),
        min(GRRPTessClipW(patch[1].lodPoint), GRRPTessClipW(patch[2].lodPoint))));
    o.inner = min(o.inner, max(1.0, 2.0 * altitude * _GRRPTessLodScreen.w / (w * _GRRPTessLodScreen.z)));

    float2 scale = _GRRPTessMaterials[patch[0].material].uvST.xy;
    o.mips = float3(TessMip(patch[1].uv, patch[2].uv, o.edges[0], scale),
        TessMip(patch[2].uv, patch[0].uv, o.edges[1], scale),
        TessMip(patch[0].uv, patch[1].uv, o.edges[2], scale));
    return o;
}

[domain("tri")]
[partitioning("fractional_odd")]
[outputtopology("triangle_cw")]
[outputcontrolpoints(3)]
[patchconstantfunc("TessPatch")]
[maxtessfactor(GRRP_TESS_MAX_FACTOR)]
GRRPTessControl TessHull(InputPatch<GRRPTessControl, 3> patch, uint id : SV_OutputControlPointID)
{
    return patch[id];
}

float TessWrap(float coord, uint mode, float border)
{
    if (mode == 0u)
        return coord;
    if (mode == 2u)
        coord = 1.0 - abs(frac(coord * 0.5) * 2.0 - 1.0);
    if (mode == 3u)
        coord = abs(coord);
    return clamp(coord, border, 1.0 - border);
}

#define GRRP_TESS_LERP(field) (patch[0].field * bary.x + patch[1].field * bary.y + patch[2].field * bary.z)

[domain("tri")]
GRRPTessPixel TessDomain(GRRPTessFactors factors, const OutputPatch<GRRPTessControl, 3> patch,
    float3 bary : SV_DomainLocation)
{
    GRRPTessMaterial material = _GRRPTessMaterials[patch[0].material];
    GRRPInstance instance = _GRRPInstances[patch[0].instance];
    float3 patchLocal = GRRP_TESS_LERP(local);
    float3 normal = GRRP_TESS_LERP(normal);
    normal *= rsqrt(max(dot(normal, normal), 1e-12));
    float2 uv = GRRP_TESS_LERP(uv);
    float2 heightUV = uv * material.uvST.xy + material.uvST.zw;
    float3 weights = bary.yzx * bary.zxy;
    float weightSum = weights.x + weights.y + weights.z;
    // The shared edge contributes its own mip. Shared control vertices use
    // mip zero so their position is independent of all incident patches.
    float fadeCorner = saturate(8.0 * (1.0 - max(bary.x, max(bary.y, bary.z))));
    float mip = fadeCorner * dot(weights, factors.mips) / max(weightSum, 1e-8);
    float border = min(0.5, exp2(ceil(mip)) / 1024.0);
    heightUV = float2(TessWrap(heightUV.x, material.wrap & 3u, border),
        TessWrap(heightUV.y, (material.wrap >> 2u) & 3u, border));
    float height = _GRRPTessHeightAtlas.SampleLevel(sampler_GRRPTessHeightAtlas, float3(heightUV, material.slice), mip);
#if defined(GRRP_TESS_SHADOW)
    // Shadow density follows the light but caster displacement is independent
    // of cascade resolution, so the silhouette survives changes of tier.
    float distanceFade = 1.0;
#else
    float lodW = max(_GRRPTessLodOrigin.w, GRRPTessClipW(GRRP_TESS_LERP(lodPoint)));
    float radius = abs(material.amplitude) * max(material.center, 1.0 - material.center);
    float projectedAmplitude = radius * GRRPMaxScale(
        instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2) * _GRRPTessLodScreen.w / lodW;
    float distanceFade = smoothstep(0.25, 1.0, projectedAmplitude);
#endif
    float3 local = patchLocal + normal * ((height - material.center) * material.amplitude * distanceFade);
    float3 position = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1,
        instance.objectToWorld2, local, _RasterOrigin.xyz);
#if defined(GRRP_TESS_SHADOW)
    if (_RasterParams.y != 0.0)
    {
        float3 n = normalize(GRRPTransformNormal(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, normal));
        position -= n * _RasterParams.y;
    }
#endif

    GRRPTessPixel o;
    o.clip = mul(_ViewProj, float4(position, 1.0));
    o.relative = position;
    o.uv = uv;
    o.parent = GRRP_TESS_LERP(parent);
    o.material = patch[0].material;
    o.visibility = patch[0].visibility;
    o.mirrored = GRRPRasterWinding(instance) != _RasterParams.w;
#if defined(GRRP_TESS_WIRE_DEBUG)
    o.microID = 0u;
#endif
    return o;
}

#undef GRRP_TESS_LERP

#if defined(GRRP_TESS_WIRE_DEBUG)
uint _GRRPTessDebugMode;

uint TessDebugHash(uint v)
{
    v = (v ^ (v >> 16u)) * 0x7feb352du;
    v = (v ^ (v >> 15u)) * 0x846ca68bu;
    return v ^ (v >> 16u);
}

[maxvertexcount(3)]
void TessWire(triangle GRRPTessPixel vertices[3], inout TriangleStream<GRRPTessPixel> stream)
{
    uint microID = 0u;
    [unroll]
    for (uint j = 0u; j < 3u; ++j)
    {
        uint2 parent = asuint(vertices[j].parent);
        microID = TessDebugHash(microID ^ parent.x ^ TessDebugHash(parent.y));
    }
    [unroll]
    for (uint i = 0; i < 3u; ++i)
    {
        GRRPTessPixel v = vertices[i];
        v.microID = microID;
        stream.Append(v);
    }
    stream.RestartStrip();
}
#endif

bool TessAccept(GRRPTessPixel i, bool front)
{
    GRRPMaterialSlot material = _GRRPMaterials[i.material];
    if (!front && (material.flags & GRRP_MATERIAL_TWO_SIDED) == 0u)
        return false;
    if ((material.flags & GRRP_MATERIAL_MASKED) == 0u)
        return true;

    float2 uv = i.uv * material.alphaST.xy + material.alphaST.zw;
    float2 dx = ddx_fine(uv);
    float2 dy = ddy_fine(uv);
    float alpha = _GRRPAlphaAtlas.SampleGrad(sampler_GRRPAlphaAtlas, float3(uv, material.alphaSlice), dx, dy);
    return GRRPRasterAlphaTest(material, alpha, dx, dy);
}

#if defined(GRRP_TESS_SHADOW)
float TessDepth(GRRPTessPixel i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC)
#if UNITY_REVERSED_Z
    : SV_DepthLessEqual
#else
    : SV_DepthGreaterEqual
#endif
{
    bool front = IS_FRONT_VFACE(face, true, false) != (i.mirrored != 0u);
    if (!TessAccept(i, front))
        discard;
    // Keep the interpolated hardware depth and allow conservative early Z.
    return i.clip.z;
}
#else
#if defined(GRRP_TESS_OVERDRAW)
RWTexture2D<uint> _GRRPTessOverdraw : register(u2);
#endif

struct TessVisibilityOutput
{
    uint visibility : SV_Target0;
#if defined(GRRP_TESS_WIRE_DEBUG)
    uint4 interpolation : SV_Target1;
#else
    uint2 interpolation : SV_Target1;
#endif
};

TessVisibilityOutput TessVisibility(GRRPTessPixel i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC)
{
    bool front = IS_FRONT_VFACE(face, true, false) != (i.mirrored != 0u);
    float2 dx = ddx_fine(i.parent);
    float2 dy = ddy_fine(i.parent);
    float3 n = cross(ddx_fine(i.relative), ddy_fine(i.relative));
#if defined(GRRP_TESS_OVERDRAW)
    InterlockedAdd(_GRRPTessOverdraw[uint2(i.clip.xy)], 1u);
#endif
    if (!TessAccept(i, front))
        discard;
    TessVisibilityOutput o;
    o.visibility = i.visibility;
    uint2 surface = GRRPTessPackSurface(i.parent, dx, dy, n, front);
#if defined(GRRP_TESS_WIRE_DEBUG)
    if (_GRRPTessDebugMode == 2u)
        surface.y = (surface.y & 0xfffffu) | ((i.microID & 4095u) << 20u);
    o.interpolation = uint4(surface, i.microID, 0u);
#else
    o.interpolation = surface;
#endif
    return o;
}
#endif

#endif
