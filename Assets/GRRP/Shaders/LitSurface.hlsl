#ifndef GRRP_LIT_SURFACE_INCLUDED
#define GRRP_LIT_SURFACE_INCLUDED

#include "Assets/GRRP/ShaderLibrary/Surface.hlsl"

TEXTURE2D(_BaseMap);
TEXTURE2D(_NormalMap);
TEXTURE2D(_MaskMap);
TEXTURE2D(_EmissionMap);
SAMPLER(sampler_BaseMap);

CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    float4 _BaseColor;
    float4 _EmissionColor;
    float _NormalScale;
    float _Metallic;
    float _Smoothness;
    float _OcclusionStrength;
    float _Specular;
    float _Cutoff;
    float _Foliage;
    float _Translucency;
    float _VoxelResolution;
    float _VoxelDistance;
    float _VertexColor;
CBUFFER_END

float GRRPAlphaCutoff() { return _Cutoff; }

void GRRPSurface(SurfaceInput input, inout SurfaceData s)
{
    float4 base = GRRP_SAMPLE_UV0(_BaseMap, sampler_BaseMap, _BaseMap_ST, input) * _BaseColor;
    s.albedo = base.rgb * lerp(1.0, input.color.rgb, _VertexColor);
    s.alpha = base.a;

#if defined(_MASKMAP)
    float4 mask = GRRP_SAMPLE_UV0(_MaskMap, sampler_BaseMap, _BaseMap_ST, input);
    s.metallic = mask.r * _Metallic;
    s.occlusion = lerp(1.0, mask.g, _OcclusionStrength);
    s.smoothness = mask.a * _Smoothness;
#else
    s.metallic = _Metallic;
    s.occlusion = 1.0;
    s.smoothness = _Smoothness;
#endif

#if defined(_NORMALMAP)
    float4 packedNormal = GRRP_SAMPLE_UV0(_NormalMap, sampler_BaseMap, _BaseMap_ST, input);
    float3 normalTS = UnpackNormalScale(packedNormal, _NormalScale);
    if (!input.isFrontFace)
        normalTS.z = -normalTS.z;
    s.normalWS = GRRPTangentToWorld(normalTS, input);
#else
    s.normalWS = input.normalWS;
#endif

#if defined(_EMISSION)
    s.emission = GRRP_SAMPLE_UV0(_EmissionMap, sampler_BaseMap, _BaseMap_ST, input).rgb * _EmissionColor.rgb;
#else
    s.emission = 0.0;
#endif

    s.specular = _Specular;
    s.translucency = _Translucency;
    s.shadingModel = _Foliage > 0.5 ? GRRP_SHADING_FOLIAGE : GRRP_SHADING_LIT;
}

#endif
