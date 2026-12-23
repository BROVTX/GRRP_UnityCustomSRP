#ifndef GRRP_LOCAL_LIGHTS_RAY_TRACED_INCLUDED
#define GRRP_LOCAL_LIGHTS_RAY_TRACED_INCLUDED

#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"

float4 _LocalRtParams;
float4 _LocalRtSize;
float4 _LocalRtProjection;
Texture2D<float4> _LocalRtGuide;
Texture2D<float4> _LocalRtVisibility;
Texture2D<float4> _LocalRtSpecVisibility;

#define LOCAL_RT_MAX_RATIO 2.0
#define LOCAL_RT_MAX_PENUMBRA 32.0
#define LOCAL_RT_MAX_HISTORY 64.0
#define LOCAL_RT_FOLIAGE_BIT (1u << 22)

bool LocalRtIsFinite(float3 c)
{
    return !(any(isnan(c)) || any(isinf(c)));
}

float3 LocalRtSanitizeRatio(float3 c)
{
    return LocalRtIsFinite(c) ? clamp(c, 0.0, LOCAL_RT_MAX_RATIO) : 1.0;
}

float LocalRtSanitizePenumbra(float p)
{
    return (isnan(p) || isinf(p)) ? -1.0 : min(p, LOCAL_RT_MAX_PENUMBRA);
}

float LocalRtPackGuide(float2 encoded, uint2 offset, bool foliage)
{
    float packed = GRRPPackScreenGuide(encoded, offset);
    return foliage ? packed + (float)LOCAL_RT_FOLIAGE_BIT : packed;
}

float LocalRtFootprint(float3 relative)
{
    float depth = _LocalRtProjection.y > 0.5 ? 1.0 : abs(dot(UNITY_MATRIX_V[2].xyz, relative));
    return max(0.0005, depth * _LocalRtProjection.x);
}

bool LocalRtFoliage(float packed)
{
    return (uint)max(0.0, packed - 1.0) >= LOCAL_RT_FOLIAGE_BIT;
}

float LocalRtWeight(float3 n, float3 relative, float4 guide, float tolerance, bool foliage)
{
    if (guide.w <= 0.0 || foliage != LocalRtFoliage(guide.w)) return 0.0;
    return GRRPScreenGeometryWeight(n, relative, guide, tolerance, foliage);
}

float3 GRRPSampleLocalRtVisibility(uint2 pixel)
{
    if (_LocalRtParams.x <= 0.0) return 1.0;
    return saturate(LocalRtSanitizeRatio(_LocalRtVisibility.Load(int3(pixel, 0)).rgb));
}

float3 GRRPSampleLocalRtSpecVisibility(uint2 pixel)
{
    if (_LocalRtParams.x <= 0.0) return 1.0;
    return saturate(LocalRtSanitizeRatio(_LocalRtSpecVisibility.Load(int3(pixel, 0)).rgb));
}

#endif
