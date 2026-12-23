#ifndef GRRP_AMBIENT_OCCLUSION_INCLUDED
#define GRRP_AMBIENT_OCCLUSION_INCLUDED

#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"

#define GRRP_AO_GI_INJECTION 1.0

float4 _AOConfig; // pixel spacing, intensity, composition mode, debug view
float4 _AOSize;
float4 _AOProjection; // world per pixel at unit depth, orthographic flag
Texture2D<float4> _AOGuide;
Texture2D<float4> _AOResult;

float GRRPAmbientVisibility(float visibility)
{
    return saturate(1.0 - (1.0 - visibility) * _AOConfig.y);
}

bool AOGuideIsFoliage(float packed)
{
    return (uint)max(packed - 1.0, 0.0) >= (1u << 22);
}

float AOPixelFootprint(float3 relativePosition)
{
    float depth = _AOProjection.y > 0.5 ? 1.0 : abs(dot(UNITY_MATRIX_V[2].xyz, relativePosition));
    return max(0.0005, depth * _AOProjection.x);
}

float AOGeometryWeight(float3 n, float3 position, float4 guide, float tolerance, bool foliage)
{
    if (guide.w <= 0.0 || foliage != AOGuideIsFoliage(guide.w))
        return 0.0;
    return GRRPScreenGeometryWeight(n, position, guide, tolerance, foliage);
}

float2 GRRPAmbientOcclusion(uint2 pixel, float3 normal, float3 positionWS, uint shadingModel)
{
    if (_AOConfig.x <= 0.0)
        return float2(1.0, 0.0);

    if (_AOConfig.x == 1.0)
        return _AOResult[pixel].xw;

    float3 position = positionWS - _GRRPCameraOrigin;
    bool foliage = shadingModel == GRRP_SHADING_FOLIAGE;
    float tolerance = AOPixelFootprint(position) * _AOConfig.x * 1.25;
    float2 coord = GRRPScreenGridCoord(pixel, _AOSize.xy, _AOConfig.x);
    int2 base = (int2)floor(coord);
    float2 fraction = frac(coord);
    float2 result = 0.0;
    float total = 0.0;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        int2 offset = int2(i & 1, i >> 1);
        int2 p = min(base + offset, (int2)_AOSize.xy - 1);
        float2 b = lerp(1.0 - fraction, fraction, float2(offset));
        float weight = b.x * b.y * AOGeometryWeight(normal, position, _AOGuide[p], tolerance, foliage);
        result += weight * _AOResult[p].xw;
        total += weight;
    }
    // A foreground probe can displace the center of a cell. Search nearby valid surfaces,
    // while still keeping foreground vegetation and its background separate.
    if (total < 0.04)
    {
        int2 center = (int2)floor((float2(pixel) + 0.5) / _AOConfig.x);
        float2 recovered = 0.0;
        float recoveryWeight = 0.0;
        [unroll]
        for (int y = -1; y <= 1; y++)
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                int2 p = center + int2(x, y);
                if (any(p < 0) || any(p >= (int2)_AOSize.xy)) continue;
                float4 guide = _AOGuide[p];
                if (guide.w <= 0.0 || foliage != AOGuideIsFoliage(guide.w)) continue;
                uint offsetBits = ((uint)max(guide.w - 1.0, 0.0)) >> 16u;
                float2 subOffset = float2(offsetBits & 3u, (offsetBits >> 4u) & 3u);
                float2 delta = (float2(p) * _AOConfig.x + subOffset - float2(pixel)) / _AOConfig.x;
                float weight = GRRPScreenHistoryGeometry(normal, position, guide, tolerance, foliage) *
                    exp2(-4.0 * dot(delta, delta));
                recovered += weight * _AOResult[p].xw;
                recoveryWeight += weight;
            }
        if (recoveryWeight > 1e-5)
            return recovered / recoveryWeight;
    }
    return total > 1e-3 ? result / total : float2(1.0, 0.0);
}

#endif
