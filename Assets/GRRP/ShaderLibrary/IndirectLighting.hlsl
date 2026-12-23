#ifndef GRRP_INDIRECT_LIGHTING_INCLUDED
#define GRRP_INDIRECT_LIGHTING_INCLUDED

#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"
#include "Assets/GRRP/ShaderLibrary/GIIrradianceCache.hlsl"

float4 _GIConfig; // pixel spacing, bounce distance, BVH node count, intensity
float4 _GISize;
float4 _GIView; // perspective pixel footprint, orthographic pixel footprint, debug mode
Texture2D<float4> _GIGuide;
Texture2D<float4> _GIResult;
Texture2D<float4> _GISHResult;
Texture2D<uint> _GRRPInstanceMap;
int _GRRPInstanceMapValid;
int _GIDirectionalSH;
int _GIUpsampled;

// Classify resolves camera-local cluster indices before the shadow passes reuse them.
uint GIScreenOwner(uint2 pixel, float marker)
{
    if (_GRRPInstanceMapValid == 0 || marker <= 0.1)
        return 0xffffffffu;
    uint owner = _GRRPInstanceMap.Load(int3(pixel, 0));
    return (owner & 0x80000000u) != 0 && owner != 0xffffffffu ? (0x01000000u | (owner & 0x7fffffffu)) : owner;
}

uint2 GISourcePixel(uint2 id, float packed)
{
    return id * (uint)_GIConfig.x + GRRPScreenGuideOffset(packed);
}

float2 GIGridCoord(float2 pixel)
{
    return GRRPScreenGridCoord(pixel, _GISize.xy, _GIConfig.x);
}

int2 GILayerOffset(bool foliage)
{
    return int2(0, foliage ? (int)_GISize.y : 0);
}

float GIPixelFootprint(float3 relativePosition)
{
    return max(0.002, _GIView.y + length(relativePosition) * _GIView.x);
}

float3 GIApplyDirectionalSH(float3 irradiance, float3 shDir, float3 probeNormal, float3 pixelNormal, bool foliage)
{
    if (_GIDirectionalSH == 0 || foliage)
        return irradiance;
    if (_GIView.z != 0.0 && _GIView.z != 2.0 && _GIView.z != 4.0)
        return irradiance;
    float pLenSq = dot(probeNormal, probeNormal);
    if (pLenSq < 1e-4)
        return irradiance;
    float3 pN = probeNormal * rsqrt(pLenSq);
    float num = 0.5 + 0.75 * dot(shDir, pixelNormal);
    float den = max(0.25, 0.5 + 0.75 * dot(shDir, pN));
    return irradiance * clamp(num / den, 0.35, 1.85);
}

float4 GRRPIndirectSample(uint2 pixel, float3 n, float3 position, uint shadingModel, bool dynamicSurface = false)
{
    if (_GIUpsampled != 0)
        return _GIResult.Load(int3(pixel, 0));
    bool foliage = shadingModel == GRRP_SHADING_FOLIAGE;
    int2 layer = GILayerOffset(foliage);
    float3 worldPosition = position;
    position -= _GRRPCameraOrigin;
    float2 coord = GIGridCoord(pixel);
    int2 base = (int2)floor(coord);
    float2 f = frac(coord);
    float4 sum = 0;
    float3 shSum = 0;
    float3 probeNormalSum = 0;
    float weights = 0;
    float tolerance = GIPixelFootprint(position) * max(_GIConfig.x, 2.0) * 0.9;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        int2 offset = int2(i & 1, i >> 1);
        int2 p = min(base + offset, (int2)_GISize.xy - 1) + layer;
        float2 w = lerp(1.0 - f, f, float2(offset));
        float4 guide = _GIGuide[p];
        float weight = w.x * w.y * (dynamicSurface && !foliage
            ? GRRPDynamicGeometryWeight(n, position, guide, tolerance)
            : GRRPScreenGeometryWeight(n, position, guide, tolerance, foliage));
        if (weight > 0.0)
        {
            sum += weight * _GIResult[p];
            shSum += weight * _GISHResult[p].xyz;
            probeNormalSum += weight * GRRPUnpackScreenNormal(guide.w);
            weights += weight;
        }
    }
    // A thin receiver can sit outside the bilinear footprint of a matching probe.
    if (weights < 0.08)
    {
        int2 center = (int2)floor((float2(pixel) + 0.5) / _GIConfig.x);
        float4 recovered = 0.0;
        float3 recoveredSH = 0.0;
        float3 recoveredNormal = 0.0;
        float recoveryWeight = 0.0;
        [unroll]
        for (int y = -1; y <= 1; y++)
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                int2 grid = center + int2(x, y);
                if (any(grid < 0) || any(grid >= (int2)_GISize.xy)) continue;
                int2 p = grid + layer;
                float4 guide = _GIGuide[p];
                float weight = (dynamicSurface && !foliage
                    ? GRRPDynamicGeometryWeight(n, position, guide, tolerance)
                    : GRRPScreenHistoryGeometry(n, position, guide, tolerance, foliage)) *
                    GRRPScreenHistorySpatial(grid, guide.w, pixel, _GIConfig.x);
                if (weight > 0.0)
                {
                    recovered += weight * _GIResult[p];
                    recoveredSH += weight * _GISHResult[p].xyz;
                    recoveredNormal += weight * GRRPUnpackScreenNormal(guide.w);
                    recoveryWeight += weight;
                }
            }
        if (recoveryWeight > 1e-5)
        {
            float invRW = rcp(recoveryWeight);
            float4 res = recovered * invRW;
            res.rgb = GIApplyDirectionalSH(res.rgb, recoveredSH * invRW, recoveredNormal, n, foliage);
            return res;
        }
        // No screen probe matches this pixel: fall back to the world-space irradiance cache.
        float3 cached;
        if (weights <= 0.0 && TryGIIrradianceCache(worldPosition, position, n, foliage, cached))
            return float4(cached, 0.0);
    }
    if (weights > 0.0)
    {
        float invW = rcp(weights);
        float4 res = sum * invW;
        res.rgb = GIApplyDirectionalSH(res.rgb, shSum * invW, probeNormalSum, n, foliage);
        return res;
    }
    return 0.0;
}

#endif
