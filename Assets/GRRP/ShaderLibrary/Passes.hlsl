#ifndef GRRP_PASSES_INCLUDED
#define GRRP_PASSES_INCLUDED

#include "Surface.hlsl"

#if defined(GRRP_PASS_RESOLVE)

#include "Visibility.hlsl"

struct GRRPResolveVaryings
{
    float4 positionCS : SV_POSITION;
};

GRRPResolveVaryings GRRPResolveVert(uint vertexID : SV_VertexID, uint instanceID : SV_InstanceID)
{
    GRRPResolveVaryings o;
    o.positionCS = GRRPResolveTileVertex(vertexID, instanceID);
    return o;
}

GBufferOutput GRRPResolveFrag(GRRPResolveVaryings i)
{
    uint2 pixel = uint2(i.positionCS.xy);
    uint vis;
    bool valid;
    uint2 sourcePixel;
    if (!GRRPSelectResolveVisibility(pixel, vis, valid, sourcePixel))
        discard;

    // Displaced depth and interpolation belong to the same pixel as its visibility ID.
    // Preserve the ordinary resolve's existing helper-lane extrapolation.
    float2 resolvePixel = GRRPVisibilityIndex(vis) >= _GRRPTessVisibleBase ? float2(sourcePixel) + 0.5 : i.positionCS.xy;
    GRRPResolvedPixel resolved = GRRPResolvePixel(vis, resolvePixel);
    SurfaceData surface = GRRPDefaultSurface(resolved.input);
    GRRPSurface(resolved.input, surface);
    if (resolved.list == GRRP_LIST_VOXEL && surface.shadingModel == GRRP_SHADING_LIT)
        surface.shadingModel = GRRP_SHADING_FOLIAGE;

    if (!valid)
        discard;
    GBufferOutput output = GRRPEncodeGBuffer(surface, resolved.velocity);
#if defined(GRRP_TERRAIN_SURFACE_INCLUDED)
    output.gbuffer1.a = 1.0;
#else
    if ((resolved.shadingHint & 2u) != 0u)
        output.gbuffer1.a = 0.0;
    else
        output.gbuffer1.a = resolved.list == GRRP_LIST_VOXEL ? GRRP_VOXEL_GBUFFER_MARKER : GRRP_CLUSTER_GBUFFER_MARKER;
#endif
    return output;
}

#else

#if defined(GRRP_PASS_GBUFFER) || defined(GRRP_PASS_FORWARD)
#include "Geometry/GeometryData.hlsl"
#define GRRP_PASS_CAMERA_RELATIVE
#endif

struct GRRPAttributes
{
    float4 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float4 tangentOS : TANGENT;
    float2 uv0 : TEXCOORD0;
    float4 color : COLOR;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct GRRPVaryings
{
    float4 positionCS : SV_POSITION;
    float3 position : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float2 uv0 : TEXCOORD3;
    float4 color : TEXCOORD4;
    float3 positionOS : TEXCOORD5;
#if defined(GRRP_PASS_GBUFFER)
    float4 currentClip : TEXCOORD6;
    float4 previousClip : TEXCOORD7;
#endif
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

float4 _GRRPShadowBias;
float4 _GRRPShadowLightDirection;

#if defined(GRRP_PASS_CAMERA_RELATIVE)
float3 GRRPObjectRelativePosition(float4x4 model, float3 positionOS, float3 origin)
{
    return GRRPTransformPointRelative(model[0], model[1], model[2], positionOS, origin);
}
#endif

GRRPVaryings GRRPVert(GRRPAttributes v)
{
    GRRPVaryings o = (GRRPVaryings)0;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_TRANSFER_INSTANCE_ID(v, o);

    float3 posOS = v.positionOS.xyz;
#if defined(GRRP_WPO)
    GRRPWPOInput wpo;
    wpo.positionOS = posOS;
    wpo.normalOS = v.normalOS;
    wpo.uv0 = v.uv0;
    wpo.color = v.color;
    wpo.bakedData = float4(0.0, 0.0, 0.0, 0.0);
    wpo.boundsMin = float3(0.0, 0.0, 0.0);
    wpo.boundsSize = float3(1.0, 1.0, 1.0);
    wpo.objectToWorld0 = UNITY_MATRIX_M[0];
    wpo.objectToWorld1 = UNITY_MATRIX_M[1];
    wpo.objectToWorld2 = UNITY_MATRIX_M[2];
    wpo.time = _GRRPWindParams1.z;
    wpo.phase = 0.0;
    posOS += GRRPWorldPositionOffset(wpo);
#endif
#if defined(GRRP_PASS_CAMERA_RELATIVE)
    o.position = GRRPObjectRelativePosition(UNITY_MATRIX_M, posOS, _GRRPCameraOrigin);
#else
    o.position = TransformObjectToWorld(posOS);
#endif
    float3 normalWS = TransformObjectToWorldNormal(v.normalOS);
    o.positionOS = posOS;
    o.normalWS = normalWS;
    o.tangentWS = float4(TransformObjectToWorldDir(v.tangentOS.xyz), v.tangentOS.w * GetOddNegativeScale());
    o.uv0 = v.uv0;
    o.color = v.color;

#if defined(GRRP_PASS_SHADOW)
    float NdotL = saturate(dot(normalWS, _GRRPShadowLightDirection.xyz));
    float3 biased = o.position + normalWS * _GRRPShadowBias.y * (1.0 - NdotL * 0.5);
    o.positionCS = TransformWorldToHClip(biased);
#if UNITY_REVERSED_Z
    o.positionCS.z = min(o.positionCS.z, UNITY_NEAR_CLIP_VALUE);
#else
    o.positionCS.z = max(o.positionCS.z, UNITY_NEAR_CLIP_VALUE);
#endif
#elif defined(GRRP_PASS_CAMERA_RELATIVE)
    o.positionCS = mul(_GRRPRelativeViewProj, float4(o.position, 1.0));
#else
    o.positionCS = TransformWorldToHClip(o.position);
#endif

#if defined(GRRP_PASS_GBUFFER)
    o.currentClip = mul(_GRRPRelativeNonJitteredViewProj, float4(o.position, 1.0));
    float4x4 previousModel = unity_MotionVectorsParams.y == 0.0 ? UNITY_MATRIX_M : unity_MatrixPreviousM;
    float3 prevPosOS = v.positionOS.xyz;
#if defined(GRRP_WPO)
    GRRPWPOInput prevWpo;
    prevWpo.positionOS = prevPosOS;
    prevWpo.normalOS = v.normalOS;
    prevWpo.uv0 = v.uv0;
    prevWpo.color = v.color;
    prevWpo.bakedData = float4(0.0, 0.0, 0.0, 0.0);
    prevWpo.boundsMin = float3(0.0, 0.0, 0.0);
    prevWpo.boundsSize = float3(1.0, 1.0, 1.0);
    prevWpo.objectToWorld0 = previousModel[0];
    prevWpo.objectToWorld1 = previousModel[1];
    prevWpo.objectToWorld2 = previousModel[2];
    prevWpo.time = _GRRPWindParams1.w;
    prevWpo.phase = 0.0;
    prevPosOS += GRRPWorldPositionOffset(prevWpo);
#endif
    float3 previous = GRRPObjectRelativePosition(previousModel, prevPosOS, _GRRPPrevCameraOrigin);
    o.previousClip = mul(_GRRPRelativePrevViewProj, float4(previous, 1.0));
#endif
    return o;
}

SurfaceInput GRRPBuildSurfaceInput(GRRPVaryings i, bool frontFace)
{
    SurfaceInput input;
#if defined(GRRP_PASS_CAMERA_RELATIVE)
    input.positionWS = i.position + _GRRPCameraOrigin;
    input.viewDirectionWS = normalize(-i.position);
#else
    input.positionWS = i.position;
    input.viewDirectionWS = normalize(_WorldSpaceCameraPos - i.position);
#endif
    input.positionOS = i.positionOS;
    float3 normalWS = normalize(i.normalWS);
    input.normalWS = frontFace ? normalWS : -normalWS;
    input.tangentWS = float4(normalize(i.tangentWS.xyz + 1e-6), i.tangentWS.w);
    input.uv0 = i.uv0;
    input.uv0Ddx = ddx(i.uv0);
    input.uv0Ddy = ddy(i.uv0);
    input.color = i.color;
    input.screenUV = i.positionCS.xy * _GRRPScreenSize.zw;
    input.isFrontFace = frontFace;
    input.instanceID = 0;
    return input;
}

#if defined(GRRP_PASS_GBUFFER)

GBufferOutput GRRPGBufferFrag(GRRPVaryings i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC)
{
    UNITY_SETUP_INSTANCE_ID(i);
    SurfaceInput input = GRRPBuildSurfaceInput(i, IS_FRONT_VFACE(face, true, false));
    SurfaceData surface = GRRPDefaultSurface(input);
    GRRPSurface(input, surface);
#if defined(_ALPHATEST_ON)
    clip(surface.alpha - GRRPAlphaCutoff());
#endif
    return GRRPEncodeGBuffer(surface, GRRPComputeVelocity(i.currentClip, i.previousClip));
}

#elif defined(GRRP_PASS_SHADOW)

void GRRPShadowFrag(GRRPVaryings i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC)
{
    UNITY_SETUP_INSTANCE_ID(i);
#if defined(_ALPHATEST_ON)
    SurfaceInput input = GRRPBuildSurfaceInput(i, IS_FRONT_VFACE(face, true, false));
    SurfaceData surface = GRRPDefaultSurface(input);
    GRRPSurface(input, surface);
    clip(surface.alpha - GRRPAlphaCutoff());
#endif
}

#elif defined(GRRP_PASS_PREVIEW)

float4 _GRRPPreviewParams;

float4 GRRPPreviewFrag(GRRPVaryings i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(i);
    SurfaceInput input = GRRPBuildSurfaceInput(i, IS_FRONT_VFACE(face, true, false));
    SurfaceData surface = GRRPDefaultSurface(input);
    GRRPSurface(input, surface);
#if defined(_ALPHATEST_ON)
    clip(surface.alpha - GRRPAlphaCutoff());
#endif
    float3 color = surface.albedo;
    if (surface.shadingModel != GRRP_SHADING_UNLIT)
    {
        float NdotL = dot(surface.normalWS, _GRRPPreviewParams.xyz);
        float diffuse = surface.shadingModel == GRRP_SHADING_FOLIAGE ? NdotL * 0.5 + 0.5 : saturate(NdotL);
        color *= (0.3 + 0.9 * diffuse) * lerp(1.0, surface.occlusion, 0.5);
    }
    color += surface.emission;
    if (_GRRPPreviewParams.w > 0.5)
        color = LinearToSRGB(saturate(color));
    return float4(color, 1.0);
}

#elif defined(GRRP_PASS_FORWARD)

#include "Lighting.hlsl"
#include "VolumetricFog.hlsl"

float4 GRRPForwardFrag(GRRPVaryings i, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(i);
    SurfaceInput input = GRRPBuildSurfaceInput(i, IS_FRONT_VFACE(face, true, false));
    SurfaceData surface = GRRPDefaultSurface(input);
    GRRPSurface(input, surface);
#if defined(_ALPHATEST_ON)
    clip(surface.alpha - GRRPAlphaCutoff());
#endif

    float3 N = surface.normalWS;
    float3 V = input.viewDirectionWS;
    BRDFData brdf = GRRPBRDFData(surface.albedo, surface.metallic, surface.smoothness, surface.specular);
#if defined(_ALPHAPREMULTIPLY_ON)
    brdf.diffuse *= surface.alpha;
#endif
    float3 color = surface.emission;
    if (surface.shadingModel != GRRP_SHADING_UNLIT)
    {
        float3 L = _GRRPMainLightDirection.xyz;
        float shadow = GRRPMainLightShadow(input.positionWS, N, L);
        color += GRRPDirectLighting(brdf, N, V, L, _GRRPMainLightColor.rgb * shadow, surface.shadingModel, surface.translucency);
        color += GRRPAmbientLighting(brdf, N, V, surface.occlusion, surface.shadingModel, surface.translucency);
        uint count = min((uint)_GRRPLightCounts.x, 16u);
        for (uint l = 0; l < count; l++)
            color += GRRPPunctualLighting(_GRRPPunctualLights[l], brdf, input.positionWS, N, V, surface.shadingModel, surface.translucency);
    }
    else
    {
        color += surface.albedo;
    }
#if defined(_ALPHAPREMULTIPLY_ON)
    color = GRRPApplyFog(color, input.positionWS, input.screenUV, false, surface.alpha);
#else
    color = GRRPApplyFog(color, input.positionWS, input.screenUV, false);
#endif
    return float4(color, surface.alpha);
}

#endif

#endif

#endif
