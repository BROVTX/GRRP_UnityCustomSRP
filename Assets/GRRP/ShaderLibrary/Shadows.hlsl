#ifndef GRRP_SHADOWS_INCLUDED
#define GRRP_SHADOWS_INCLUDED

#include "VirtualShadowCommon.hlsl"

#define GRRP_MAX_CASCADES 4

Texture2D<float> _GRRPShadowAtlas;

float4x4 _GRRPShadowMatrices[GRRP_MAX_CASCADES];
float4 _GRRPCascadeSpheres[GRRP_MAX_CASCADES];
float4 _GRRPCascadeData[GRRP_MAX_CASCADES];
float4 _GRRPShadowParams;
float4 _GRRPShadowAtlasSize;

StructuredBuffer<uint> _GRRPVsmPageTable;
Texture2D<uint> _GRRPVsmPool;
float4x4 _GRRPVsmMatrices[GRRP_VSM_MAX_LEVELS];
float4 _GRRPVsmLevels[GRRP_VSM_MAX_LEVELS];
float4 _GRRPVsmSelect;
float4 _GRRPVsmCamera;
float4 _GRRPVsmParams;

float GRRPShadowCompare(float reference, float stored)
{
#if UNITY_REVERSED_Z
    return reference >= stored ? 1.0 : 0.0;
#else
    return reference <= stored ? 1.0 : 0.0;
#endif
}

float GRRPSampleShadowBilinear(float2 uv, float reference)
{
    float2 texel = uv * _GRRPShadowAtlasSize.xy - 0.5;
    float2 base = floor(texel);
    float2 f = texel - base;
    float2 gatherUV = (base + 1.0) * _GRRPShadowAtlasSize.zw;
    float4 d = _GRRPShadowAtlas.GatherRed(sampler_PointClamp, gatherUV);
    float4 lit = float4(GRRPShadowCompare(reference, d.x), GRRPShadowCompare(reference, d.y), GRRPShadowCompare(reference, d.z), GRRPShadowCompare(reference, d.w));
    float top = lerp(lit.w, lit.z, f.x);
    float bottom = lerp(lit.x, lit.y, f.x);
    return lerp(top, bottom, f.y);
}

float GRRPSampleShadowPCF(float3 coord)
{
    float2 texel = _GRRPShadowAtlasSize.zw;
    float sum = 0.0;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            float weight = (x == 0 ? 2.0 : 1.0) * (y == 0 ? 2.0 : 1.0);
            sum += weight * GRRPSampleShadowBilinear(coord.xy + float2(x, y) * texel, coord.z);
        }
    }
    return sum / 16.0;
}

int GRRPSelectCascade(float3 positionWS)
{
    int count = (int)_GRRPShadowParams.x;
    for (int i = 0; i < count; i++)
    {
        float3 d = positionWS - _GRRPCascadeSpheres[i].xyz;
        if (dot(d, d) < _GRRPCascadeSpheres[i].w)
            return i;
    }
    return -1;
}

float3 GRRPShadowCoord(float3 positionWS, float3 normalWS, float3 lightDirection, int cascade)
{
    float texelWorld = _GRRPCascadeData[cascade].x;
    float NdotL = saturate(dot(normalWS, lightDirection));
    float normalBias = texelWorld * _GRRPShadowParams.w * (1.0 - NdotL * 0.5);
    float3 biased = positionWS + normalWS * normalBias + lightDirection * texelWorld * _GRRPCascadeData[cascade].y;
    return mul(_GRRPShadowMatrices[cascade], float4(biased, 1.0)).xyz;
}

bool GRRPVsmPhysicalPage(uint level, int2 page, int2 origin, out uint2 physicalOrigin)
{
    physicalOrigin = 0;
    if (!GRRPVsmLocalPage(page))
        return false;
    uint entry = _GRRPVsmPageTable[GRRPVsmEntryIndex(level, page + origin)];
    if ((entry & (GRRP_VSM_VALID | GRRP_VSM_DIRTY)) != GRRP_VSM_VALID)
        return false;
    uint physical = entry & GRRP_VSM_PHYSICAL_MASK;
    uint pagesX = (uint)_GRRPVsmParams.y;
    physicalOrigin = uint2(physical % pagesX, physical / pagesX) * GRRP_VSM_PAGE_SIZE;
    return true;
}

bool GRRPVsmResidentFootprint(uint level, int2 lo, int2 hi, int2 origin,
    out uint2 p00, out uint2 p10, out uint2 p01, out uint2 p11)
{
    p00 = p10 = p01 = p11 = 0;
    if (!GRRPVsmPhysicalPage(level, lo, origin, p00))
        return false;
    p10 = p01 = p11 = p00;
    if (hi.x != lo.x && !GRRPVsmPhysicalPage(level, int2(hi.x, lo.y), origin, p10))
        return false;
    if (hi.y != lo.y && !GRRPVsmPhysicalPage(level, int2(lo.x, hi.y), origin, p01))
        return false;
    if (all(lo != hi))
        return GRRPVsmPhysicalPage(level, hi, origin, p11);
    return true;
}

float GRRPVirtualShadow(float3 positionWS, float3 normalWS, float3 lightDirection, out int usedLevel, bool volume = false)
{
    usedLevel = -1;
    float distance = length(positionWS - _GRRPVsmCamera.xyz);
    if (distance > _GRRPVsmCamera.w)
        return 1.0;

    int count = (int)_GRRPVsmSelect.w;
    for (int level = GRRPVsmSelectLevel(distance, _GRRPVsmSelect); level < count; level++)
    {
        float4 info = _GRRPVsmLevels[level];
        float2 center;
        if (!GRRPVsmReceiverInside(mul(_GRRPVsmMatrices[level], float4(positionWS, 1.0)), info.w, center))
            continue;

        float NdotL = saturate(dot(normalWS, lightDirection));
        float3 biased = positionWS + normalWS * (info.z * _GRRPVsmParams.w * (1.0 - NdotL * 0.5)) + lightDirection * (info.z * _GRRPVsmParams.z);
        float4 clip = mul(_GRRPVsmMatrices[level], float4(biased, 1.0));
        if (clip.z < 0.0 || clip.z > 1.0)
            continue;
        float fade = saturate((_GRRPVsmCamera.w - distance) / (0.1 * _GRRPVsmCamera.w));
        if (volume)
        {
            // Froxels integrate and upsample transmittance. They need one resident tap,
            // so no neighboring-page halo is required in the low-resolution pass.
            int2 t = (int2)floor(GRRPVsmTexelFromClip(clip));
            uint2 physical;
            if (!GRRPVsmPhysicalPage(level, t >> GRRP_VSM_PAGE_SHIFT, int2(info.xy), physical))
                continue;
            float stored = asfloat(_GRRPVsmPool.Load(int3(physical + (uint2(t) & (GRRP_VSM_PAGE_SIZE - 1u)), 0)));
            usedLevel = level;
            return lerp(1.0, GRRPShadowCompare(clip.z, stored), fade);
        }
        float2 texel = GRRPVsmTexelFromClip(clip) - 0.5;
        float2 base = floor(texel);
        float2 f = texel - base;
        int2 first = int2(base) - 1;
        int2 origin = int2(info.xy);
        int2 pageLo = first >> GRRP_VSM_PAGE_SHIFT;
        int2 pageHi = (first + 3) >> GRRP_VSM_PAGE_SHIFT;
        uint2 p00, p10, p01, p11;
        if (!GRRPVsmResidentFootprint(level, pageLo, pageHi, origin, p00, p10, p01, p11))
            continue;

        float reference = saturate(clip.z);
        float4 wx = float4(1.0 - f.x, 2.0 - f.x, 1.0 + f.x, f.x);
        float4 wy = float4(1.0 - f.y, 2.0 - f.y, 1.0 + f.y, f.y);
        float sum = 0.0;
        [unroll]
        for (int y = 0; y < 4; y++)
        {
            [unroll]
            for (int x = 0; x < 4; x++)
            {
                int2 t = first + int2(x, y);
                bool hiX = (t.x >> GRRP_VSM_PAGE_SHIFT) != pageLo.x;
                bool hiY = (t.y >> GRRP_VSM_PAGE_SHIFT) != pageLo.y;
                uint2 physical = hiY ? (hiX ? p11 : p01) : (hiX ? p10 : p00);
                float stored = asfloat(_GRRPVsmPool.Load(int3(physical + (uint2(t) & (GRRP_VSM_PAGE_SIZE - 1u)), 0)));
                sum += wx[x] * wy[y] * GRRPShadowCompare(reference, stored);
            }
        }
        usedLevel = level;
        return lerp(1.0, sum / 16.0, fade);
    }
    return 1.0;
}

// Cascaded shadow of the main light, 1 outside the cascades.
float GRRPCascadeShadow(float3 positionWS, float3 normalWS, float3 lightDirection, out bool covered, bool volume = false)
{
    covered = false;
    if (_GRRPShadowParams.x < 0.5 || _GRRPShadowParams.z <= 0.0)
        return 1.0;
    int cascade = GRRPSelectCascade(positionWS);
    if (cascade < 0)
        return 1.0;
    float3 coord = GRRPShadowCoord(positionWS, normalWS, lightDirection, cascade);
    float shadow = volume ? GRRPSampleShadowBilinear(coord.xy, coord.z) : GRRPSampleShadowPCF(coord);
    float3 d = positionWS - _GRRPCascadeSpheres[cascade].xyz;
    float fade = 1.0;
    if (cascade == (int)_GRRPShadowParams.x - 1)
        fade = saturate((1.0 - dot(d, d) / _GRRPCascadeSpheres[cascade].w) * 5.0);
    covered = fade > 0.0;
    return lerp(1.0, shadow, _GRRPShadowParams.z * fade);
}

// Shadow of the regular Unity renderers that sits next to virtual shadows, which only hold
// cluster casters. 1 when virtual shadows are off or no regular renderer casts.
float GRRPRegularCasterShadow(float3 positionWS, float3 normalWS, float3 lightDirection)
{
    bool covered;
    return _GRRPShadowParams.y > 0.5 ? GRRPCascadeShadow(positionWS, normalWS, lightDirection, covered) : 1.0;
}

float GRRPMainLightShadow(float3 positionWS, float3 normalWS, float3 lightDirection, out bool covered, bool volume = false)
{
    covered = false;
    if (_GRRPShadowParams.z <= 0.0)
        return 1.0;
    // Virtual shadows hold the cluster casters; cascades, when present alongside them, hold only
    // the regular renderers, so the two multiply.
    float virtualShadow = 1.0;
    if (_GRRPShadowParams.y > 0.5)
    {
        int level;
        virtualShadow = lerp(1.0, GRRPVirtualShadow(positionWS, normalWS, lightDirection, level, volume), _GRRPShadowParams.z);
        covered = level >= 0;
    }
    bool cascadeCovered;
    float cascadeShadow = GRRPCascadeShadow(positionWS, normalWS, lightDirection, cascadeCovered, volume);
    covered = covered || cascadeCovered;
    return virtualShadow * cascadeShadow;
}

float GRRPMainLightShadow(float3 positionWS, float3 normalWS, float3 lightDirection)
{
    bool covered;
    return GRRPMainLightShadow(positionWS, normalWS, lightDirection, covered);
}

#endif
