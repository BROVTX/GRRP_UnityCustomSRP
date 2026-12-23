#ifndef GRRP_TERRAIN_SURFACE_INCLUDED
#define GRRP_TERRAIN_SURFACE_INCLUDED

#include "Assets/GRRP/ShaderLibrary/Surface.hlsl"

TEXTURE2D(_Control0);
TEXTURE2D(_Control1);
SAMPLER(sampler_Control0);
TEXTURE2D(_Splat0); TEXTURE2D(_Splat1); TEXTURE2D(_Splat2); TEXTURE2D(_Splat3);
TEXTURE2D(_Splat4); TEXTURE2D(_Splat5); TEXTURE2D(_Splat6); TEXTURE2D(_Splat7);
TEXTURE2D(_Normal0); TEXTURE2D(_Normal1); TEXTURE2D(_Normal2); TEXTURE2D(_Normal3);
TEXTURE2D(_Normal4); TEXTURE2D(_Normal5); TEXTURE2D(_Normal6); TEXTURE2D(_Normal7);
SAMPLER(sampler_Splat0);

CBUFFER_START(UnityPerMaterial)
    float4 _LayerST0; float4 _LayerST1; float4 _LayerST2; float4 _LayerST3;
    float4 _LayerST4; float4 _LayerST5; float4 _LayerST6; float4 _LayerST7;
    float4 _LayerParams0; float4 _LayerParams1; float4 _LayerParams2; float4 _LayerParams3;
    float4 _LayerParams4; float4 _LayerParams5; float4 _LayerParams6; float4 _LayerParams7;
    float4 _LayerColorMin0; float4 _LayerColorMin1; float4 _LayerColorMin2; float4 _LayerColorMin3;
    float4 _LayerColorMin4; float4 _LayerColorMin5; float4 _LayerColorMin6; float4 _LayerColorMin7;
    float4 _LayerColorRange0; float4 _LayerColorRange1; float4 _LayerColorRange2; float4 _LayerColorRange3;
    float4 _LayerColorRange4; float4 _LayerColorRange5; float4 _LayerColorRange6; float4 _LayerColorRange7;
    float4 _ControlSize0;
    float4 _ControlSize1;
    float _LayerCount;
    float _BlendSharpness;
CBUFFER_END

float GRRPAlphaCutoff() { return 0.0; }

#define GRRP_TERRAIN_LAYER(i, weight) \
    if (weight > 0.004) \
    { \
        float4 albedo##i = GRRP_SAMPLE_UV0(_Splat##i, sampler_Splat0, _LayerST##i, input); \
        float3 normal##i = float3(0, 0, 1); \
        if (_LayerParams##i.w > 0.5) \
            normal##i = UnpackNormalScale(GRRP_SAMPLE_UV0(_Normal##i, sampler_Splat0, _LayerST##i, input), _LayerParams##i.z); \
        albedo += (_LayerColorMin##i.rgb + albedo##i.rgb * _LayerColorRange##i.rgb) * weight; \
        normalTS += normal##i * weight; \
        metallic += _LayerParams##i.x * weight; \
        smoothness += _LayerParams##i.y * weight; \
    }

void GRRPSurface(SurfaceInput input, inout SurfaceData s)
{
    float2 scale0 = 1.0 - _ControlSize0.xy;
    float2 scale1 = 1.0 - _ControlSize1.xy;
    float4 control0 = SAMPLE_TEXTURE2D_GRAD(_Control0, sampler_Control0, input.uv0 * scale0 + 0.5 * _ControlSize0.xy, input.uv0Ddx * scale0, input.uv0Ddy * scale0);
    float4 control1 = _LayerCount > 4.5 ? SAMPLE_TEXTURE2D_GRAD(_Control1, sampler_Control0,
        input.uv0 * scale1 + 0.5 * _ControlSize1.xy, input.uv0Ddx * scale1, input.uv0Ddy * scale1) : 0.0;
    float total = dot(control0, 1.0) + dot(control1, 1.0);
    if (total < 1e-4)
    {
        control0 = float4(1, 0, 0, 0);
        total = 1.0;
    }
    control0 /= total;
    control1 /= total;

    float3 albedo = 0.0;
    float3 normalTS = 0.0;
    float metallic = 0.0;
    float smoothness = 0.0;
    GRRP_TERRAIN_LAYER(0, control0.r)
    GRRP_TERRAIN_LAYER(1, control0.g)
    GRRP_TERRAIN_LAYER(2, control0.b)
    GRRP_TERRAIN_LAYER(3, control0.a)
    GRRP_TERRAIN_LAYER(4, control1.r)
    GRRP_TERRAIN_LAYER(5, control1.g)
    GRRP_TERRAIN_LAYER(6, control1.b)
    GRRP_TERRAIN_LAYER(7, control1.a)

    s.albedo = albedo;
    s.normalWS = GRRPTangentToWorld(normalize(normalTS + float3(0, 0, 1e-4)), input);
    s.metallic = metallic;
    s.smoothness = smoothness;
    s.occlusion = 1.0;
    s.specular = 0.5;
    s.shadingModel = GRRP_SHADING_LIT;
}

#endif
