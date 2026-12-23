#ifndef GRRP_SOFT_SHADOW_INCLUDED
#define GRRP_SOFT_SHADOW_INCLUDED

#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"

float4 _SoftShadowParams; // spacing, filter mode, sun angular radius tangent, max blur in pixels
float4 _SoftShadowSize;
float4 _SoftShadowProjection; // world units per pixel at unit depth, orthographic flag
Texture2D<float4> _SoftShadowGuide;
Texture2D<float4> _SoftShadowResult;

float SoftShadowFootprint(float3 relative)
{
    float depth = _SoftShadowProjection.y > 0.5 ? 1.0 : abs(dot(UNITY_MATRIX_V[2].xyz, relative));
    return max(0.0005, depth * _SoftShadowProjection.x);
}

bool SoftShadowFoliage(float packed)
{
    return (uint)max(0.0, packed - 1.0) >= (1u << 22);
}

float SoftShadowWeight(float3 n, float3 relative, float4 guide, float tolerance, bool foliage)
{
    if (guide.w <= 0.0 || foliage != SoftShadowFoliage(guide.w)) return 0.0;
    return GRRPScreenGeometryWeight(n, relative, guide, tolerance, foliage);
}

bool GRRPTrySoftShadow(uint2 pixel, float3 position, float3 n, uint shading, out float shadow)
{
    shadow = 1.0;
    if (_SoftShadowParams.x <= 0.0) return false;
    if (_SoftShadowParams.x == 1.0)
    {
        if (_SoftShadowGuide[pixel].w <= 0.0) return false;
        shadow = _SoftShadowResult[pixel].x;
        return true;
    }
    float3 relative = position - _WorldSpaceCameraPos;
    float tolerance = 2.5 * SoftShadowFootprint(relative);
    float2 grid = GRRPScreenGridCoord(pixel, _SoftShadowSize.xy, _SoftShadowParams.x);
    int2 base = (int2)floor(grid);
    float2 f = frac(grid);
    bool foliage = shading == GRRP_SHADING_FOLIAGE;
    float sum = 0.0, weights = 0.0;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        int2 offset = int2(i & 1, i >> 1);
        int2 p = min(base + offset, (int2)_SoftShadowSize.xy - 1);
        float2 b = lerp(1.0 - f, f, float2(offset));
        float w = b.x * b.y * SoftShadowWeight(n, relative, _SoftShadowGuide[p], tolerance, foliage);
        sum += w * _SoftShadowResult[p].x;
        weights += w;
    }
    if (weights <= 1e-3)
    {
        int2 center = clamp((int2)floor((float2(pixel) + 0.5) / _SoftShadowParams.x), 0, (int2)_SoftShadowSize.xy - 1);
        float recSum = 0.0, recW = 0.0;
        [unroll]
        for (int y = -1; y <= 1; y++)
        {
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                int2 p = center + int2(x, y);
                if (any(p < 0) || any(p >= (int2)_SoftShadowSize.xy)) continue;
                float4 guide = _SoftShadowGuide[p];
                uint offsetBits = ((uint)max(guide.w - 1.0, 0.0)) >> 16u;
                float2 subOffset = float2(offsetBits & 3u, (offsetBits >> 4u) & 3u);
                float2 delta = (float2(p) * _SoftShadowParams.x + subOffset - float2(pixel)) / _SoftShadowParams.x;
                float w = SoftShadowWeight(n, relative, guide, tolerance * 2.0, foliage) * exp2(-4.0 * dot(delta, delta));
                if (w > 0.0)
                {
                    recSum += w * _SoftShadowResult[p].x;
                    recW += w;
                }
            }
        }
        if (recW <= 1e-4) return false;
        shadow = recSum / recW;
        return true;
    }
    shadow = sum / weights;
    return true;
}

#endif
