#ifndef GRRP_LIGHTING_INCLUDED
#define GRRP_LIGHTING_INCLUDED

#include "Surface.hlsl"
#include "Shadows.hlsl"

#define GRRP_MAX_PUNCTUAL_LIGHTS 1024
#define GRRP_LIGHT_TILE_SIZE 16
#define GRRP_MAX_LIGHTS_PER_TILE 128

struct GRRPPunctualLight
{
    float3 position;
    float range;
    float3 color;
    float invRangeSquared;
    float3 direction;
    float spotScale;
    float spotOffset;
    float sourceRadius;
    uint flags;
    uint shadowFaceBase;
    float3 areaRight;
    float areaHalfWidth;
    float3 areaUp;
    float areaHalfHeight;
};

#define GRRP_LIGHT_RECTANGLE 1u
#define GRRP_LIGHT_DISC 2u
#define GRRP_LIGHT_SHAPE_MASK 3u
#define GRRP_LIGHT_RT_LOCAL 4u
#define GRRP_LIGHT_RT_GLOBAL 8u
#define GRRP_LIGHT_RT_MASK 12u
#define GRRP_LIGHT_SHADOW_STRENGTH_SHIFT 8u
#define GRRP_LIGHT_SHADOW_STRENGTH_MASK 255u
float GRRPLightShadowStrength(GRRPPunctualLight light) { return ((light.flags >> GRRP_LIGHT_SHADOW_STRENGTH_SHIFT) & GRRP_LIGHT_SHADOW_STRENGTH_MASK) / (float)GRRP_LIGHT_SHADOW_STRENGTH_MASK; }
#include "LocalShadows.hlsl"

float4 _GRRPMainLightDirection;
float4 _GRRPMainLightColor;
StructuredBuffer<float4> _GRRPAmbientSH;
float4 _GRRPEnvironmentParams;
float4 _GRRPEnvironmentDecode;
float4 _GRRPLightCounts;
TEXTURECUBE(_GRRPEnvironmentCube);
SAMPLER(sampler_GRRPEnvironmentCube);
StructuredBuffer<GRRPPunctualLight> _GRRPPunctualLights;

struct BRDFData
{
    float3 diffuse;
    float3 f0;
    float roughness;
    float perceptualRoughness;
};

BRDFData GRRPBRDFData(float3 albedo, float metallic, float smoothness, float specular)
{
    BRDFData b;
    float dielectricF0 = 0.16 * specular * specular;
    b.f0 = lerp(dielectricF0.xxx, albedo, metallic);
    b.diffuse = albedo * (1.0 - metallic);
    b.perceptualRoughness = max(1.0 - smoothness, 0.045);
    b.roughness = b.perceptualRoughness * b.perceptualRoughness;
    return b;
}

float GRRPDistributionGGX(float NdotH, float a2)
{
    float d = (NdotH * a2 - NdotH) * NdotH + 1.0;
    return a2 / (PI * d * d + 1e-7);
}

float GRRPVisibilitySmithGGXCorrelated(float NdotV, float NdotL, float a2)
{
    float lambdaV = NdotL * sqrt((NdotV - a2 * NdotV) * NdotV + a2);
    float lambdaL = NdotV * sqrt((NdotL - a2 * NdotL) * NdotL + a2);
    return 0.5 / (lambdaV + lambdaL + 1e-7);
}

float GRRPVisibilitySmithGGXFast(float NdotV, float NdotL, float roughness)
{
    return 0.5 / (lerp(2.0 * NdotL * NdotV, NdotL + NdotV, roughness) + 1e-7);
}

float GRRPPow5(float x)
{
    float x2 = x * x;
    return x2 * x2 * x;
}

float3 GRRPFresnelSchlick(float3 f0, float VdotH)
{
    float f = GRRPPow5(1.0 - VdotH);
    return f0 + (1.0 - f0) * f;
}

float GRRPDiffuseBurley(float NdotV, float NdotL, float LdotH, float perceptualRoughness)
{
    float fd90 = 0.5 + 2.0 * LdotH * LdotH * perceptualRoughness;
    float lightScatter = 1.0 + (fd90 - 1.0) * GRRPPow5(1.0 - NdotL);
    float viewScatter = 1.0 + (fd90 - 1.0) * GRRPPow5(1.0 - NdotV);
    return lightScatter * viewScatter / PI;
}

float3 GRRPEnvironmentBRDFApprox(float3 f0, float perceptualRoughness, float NdotV)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = perceptualRoughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
    float2 ab = float2(-1.04, 1.04) * a004 + r.zw;
    return f0 * ab.x + ab.y;
}

// NVIDIA DLSS Ray Reconstruction & NRD Specular Albedo approximation (Ray Tracing Gems Ch. 32).
float3 GRRPEnvBRDFApprox2(float3 specularColor, float alpha, float NdotV)
{
    NdotV = abs(NdotV);
    float4 X;
    X.x = 1.0;
    X.y = NdotV;
    X.z = NdotV * NdotV;
    X.w = NdotV * X.z;

    float4 Y;
    Y.x = 1.0;
    Y.y = alpha;
    Y.z = alpha * alpha;
    Y.w = alpha * Y.z;

    float2x2 M1 = float2x2(0.99044, -1.28514, 1.29678, -0.755907);
    float3x3 M2 = float3x3(1.0, 2.92338, 59.4188, 20.3225, -27.0302, 222.592, 121.563, 626.13, 316.627);
    float2x2 M3 = float2x2(0.0365463, 3.32707, 9.0632, -9.04756);
    float3x3 M4 = float3x3(1.0, 3.59685, -1.36772, 9.04401, -16.3174, 9.22949, 5.56589, 19.7886, -20.2123);

    float bias = dot(mul(M1, X.xy), Y.xy) * rcp(dot(mul(M2, X.xyw), Y.xyw));
    float scale = dot(mul(M3, X.xy), Y.xy) * rcp(dot(mul(M4, X.xzw), Y.xyw));

    // Correct near-black dielectric specular reflectance.
    bias *= saturate(specularColor.g * 50.0);
    return saturate(specularColor * max(0.0, scale) + max(0.0, bias));
}

float3 GRRPDirectLightingFast(BRDFData brdf, float3 diffuseOverPi, float NdotV, float a2, float3 N, float3 V, float3 L, float NdotL, float3 radiance, bool foliage, float translucency)
{
    float clampedNdotL = saturate(NdotL);
    float3 result;
    if (foliage)
    {
        float wrap = 0.5;
        float wrapped = saturate((NdotL + wrap) / ((1.0 + wrap) * (1.0 + wrap)));
        float back = saturate(dot(V, -L));
        float back2 = back * back;
        float3 transmission = brdf.diffuse * translucency * (back2 * back2) * 2.0;
        result = (diffuseOverPi * wrapped + transmission * saturate(-NdotL + 0.3)) * radiance;
        if (clampedNdotL <= 0.0)
            return result;
    }
    else
    {
        result = diffuseOverPi * (clampedNdotL * radiance);
    }
    float3 halfSum = L + V;
    float halfLenSq = dot(halfSum, halfSum);
    float3 H = halfLenSq > 1e-8 ? halfSum * rsqrt(halfLenSq) : N;
    float NdotH = saturate(dot(N, H));
    float LdotH = saturate(dot(L, H));
    float D = GRRPDistributionGGX(NdotH, a2);
    float Vis = GRRPVisibilitySmithGGXFast(NdotV, clampedNdotL, brdf.roughness);
    float3 F = GRRPFresnelSchlick(brdf.f0, LdotH);
    return result + D * Vis * F * (clampedNdotL * radiance);
}

float3 GRRPDirectLighting(BRDFData brdf, float3 N, float3 V, float3 L, float3 radiance, uint shadingModel, float translucency)
{
    float NdotL = dot(N, L);
    if (shadingModel != GRRP_SHADING_FOLIAGE && NdotL <= 0.0)
        return 0.0;
    float clampedNdotL = saturate(NdotL);
    float3 result = 0.0;
    if (shadingModel == GRRP_SHADING_FOLIAGE)
    {
        float wrap = 0.5;
        float wrapped = saturate((NdotL + wrap) / ((1.0 + wrap) * (1.0 + wrap)));
        float back = saturate(dot(V, -L));
        float back2 = back * back;
        float3 transmission = brdf.diffuse * translucency * (back2 * back2) * 2.0;
        result += (brdf.diffuse * wrapped / PI + transmission * saturate(-NdotL + 0.3)) * radiance;
        if (clampedNdotL <= 0.0)
            return result;
    }
    float NdotV = max(abs(dot(N, V)), 1e-4);
    float3 halfSum = L + V;
    float halfLenSq = dot(halfSum, halfSum);
    float3 H = halfLenSq > 1e-8 ? halfSum * rsqrt(halfLenSq) : N;
    float NdotH = saturate(dot(N, H));
    float LdotH = saturate(dot(L, H));
    float a2 = brdf.roughness * brdf.roughness;
    if (shadingModel != GRRP_SHADING_FOLIAGE)
        result += brdf.diffuse * GRRPDiffuseBurley(NdotV, clampedNdotL, LdotH, brdf.perceptualRoughness) * clampedNdotL * radiance;
    float D = GRRPDistributionGGX(NdotH, a2);
    float Vis = GRRPVisibilitySmithGGXCorrelated(NdotV, clampedNdotL, a2);
    float3 F = GRRPFresnelSchlick(brdf.f0, LdotH);
    result += D * Vis * F * clampedNdotL * radiance;
    return result;
}

void GRRPDirectLightingFastSplit(BRDFData brdf, float3 N, float3 V, float3 L, float3 radiance, uint shadingModel, float translucency,
    out float3 diffuse, out float3 specular)
{
    diffuse = 0.0;
    specular = 0.0;
    float NdotL = dot(N, L);
    bool foliage = shadingModel == GRRP_SHADING_FOLIAGE;
    if (!foliage && NdotL <= 0.0)
        return;
    float clampedNdotL = saturate(NdotL);
    if (foliage)
    {
        float wrap = 0.5;
        float wrapped = saturate((NdotL + wrap) / ((1.0 + wrap) * (1.0 + wrap)));
        float back = saturate(dot(V, -L));
        float back2 = back * back;
        float transmission = translucency * (back2 * back2) * 2.0;
        diffuse = (wrapped * (1.0 / PI) + transmission * saturate(-NdotL + 0.3)) * radiance;
        if (clampedNdotL <= 0.0)
            return;
    }
    else
    {
        diffuse = (clampedNdotL * (1.0 / PI)) * radiance;
    }
    float NdotV = max(abs(dot(N, V)), 1e-4);
    float3 halfSum = L + V;
    float halfLenSq = dot(halfSum, halfSum);
    float3 H = halfLenSq > 1e-8 ? halfSum * rsqrt(halfLenSq) : N;
    float NdotH = saturate(dot(N, H));
    float LdotH = saturate(dot(L, H));
    float a2 = brdf.roughness * brdf.roughness;
    float D = GRRPDistributionGGX(NdotH, a2);
    float Vis = GRRPVisibilitySmithGGXFast(NdotV, clampedNdotL, brdf.roughness);
    float3 F = GRRPFresnelSchlick(brdf.f0, LdotH);
    specular = D * Vis * F * (clampedNdotL * radiance);
}

void GRRPDirectLightingSplit(BRDFData brdf, float3 N, float3 V, float3 L, float3 radiance, uint shadingModel, float translucency,
    out float3 diffuse, out float3 specular)
{
    diffuse = 0.0;
    specular = 0.0;
    float NdotL = dot(N, L);
    if (shadingModel != GRRP_SHADING_FOLIAGE && NdotL <= 0.0)
        return;
    float clampedNdotL = saturate(NdotL);
    if (shadingModel == GRRP_SHADING_FOLIAGE)
    {
        float wrap = 0.5;
        float wrapped = saturate((NdotL + wrap) / ((1.0 + wrap) * (1.0 + wrap)));
        float back = saturate(dot(V, -L));
        float back2 = back * back;
        float transmission = translucency * (back2 * back2) * 2.0;
        diffuse = (wrapped / PI + transmission * saturate(-NdotL + 0.3)) * radiance;
        if (clampedNdotL <= 0.0)
            return;
    }
    float NdotV = max(abs(dot(N, V)), 1e-4);
    float3 halfSum = L + V;
    float halfLenSq = dot(halfSum, halfSum);
    float3 H = halfLenSq > 1e-8 ? halfSum * rsqrt(halfLenSq) : N;
    float NdotH = saturate(dot(N, H));
    float LdotH = saturate(dot(L, H));
    float a2 = brdf.roughness * brdf.roughness;
    if (shadingModel != GRRP_SHADING_FOLIAGE)
        diffuse = GRRPDiffuseBurley(NdotV, clampedNdotL, LdotH, brdf.perceptualRoughness) * clampedNdotL * radiance;
    float D = GRRPDistributionGGX(NdotH, a2);
    float Vis = GRRPVisibilitySmithGGXCorrelated(NdotV, clampedNdotL, a2);
    float3 F = GRRPFresnelSchlick(brdf.f0, LdotH);
    specular = D * Vis * F * clampedNdotL * radiance;
}

float3 GRRPSampleSH(float3 n)
{
    float4 v = float4(n, 1.0);
    float3 x1 = float3(dot(_GRRPAmbientSH[0], v), dot(_GRRPAmbientSH[1], v), dot(_GRRPAmbientSH[2], v));
    float4 vB = n.xyzz * n.yzzx;
    float3 x2 = float3(dot(_GRRPAmbientSH[3], vB), dot(_GRRPAmbientSH[4], vB), dot(_GRRPAmbientSH[5], vB));
    float vC = n.x * n.x - n.y * n.y;
    float3 x3 = _GRRPAmbientSH[6].rgb * vC;
    return max(0.0, x1 + x2 + x3);
}

float3 GRRPSampleEnvironment(float3 R, float perceptualRoughness)
{
    float mip = perceptualRoughness * (1.7 - 0.7 * perceptualRoughness) * _GRRPEnvironmentParams.y;
    float4 encoded = SAMPLE_TEXTURECUBE_LOD(_GRRPEnvironmentCube, sampler_GRRPEnvironmentCube, R, mip);
    float alpha = max(_GRRPEnvironmentDecode.w * (encoded.a - 1.0) + 1.0, 0.0);
    return encoded.rgb * (_GRRPEnvironmentDecode.x * pow(alpha, _GRRPEnvironmentDecode.y)) * _GRRPEnvironmentParams.x;
}

float GRRPSpecularOcclusion(float NdotV, float ao, float roughness)
{
    return saturate(pow(abs(NdotV + ao), exp2(-16.0 * roughness - 1.0)) - 1.0 + ao);
}

// Specular response of a surface to the radiance reflected toward the viewer.
float3 GRRPSpecularAmbient(BRDFData brdf, float3 N, float3 V, float occlusion, float3 reflection)
{
    float NdotV = saturate(abs(dot(N, V)));
    float3 envBRDF = GRRPEnvironmentBRDFApprox(brdf.f0, brdf.perceptualRoughness, NdotV);
    return reflection * envBRDF * GRRPSpecularOcclusion(NdotV, occlusion, brdf.roughness);
}

// Ambient light with an explicit reflection, for traced reflections.
float3 GRRPAmbientLighting(BRDFData brdf, float3 N, float3 V, float occlusion, uint shadingModel, float translucency, float3 reflection)
{
    float3 irradiance = GRRPSampleSH(N);
    if (shadingModel == GRRP_SHADING_FOLIAGE)
        irradiance = lerp(irradiance, 0.5 * (irradiance + GRRPSampleSH(-N)), translucency);
    return brdf.diffuse * irradiance * occlusion + GRRPSpecularAmbient(brdf, N, V, occlusion, reflection);
}

float3 GRRPAmbientLighting(BRDFData brdf, float3 N, float3 V, float occlusion, uint shadingModel, float translucency)
{
    float3 R = reflect(-V, N);
    return GRRPAmbientLighting(brdf, N, V, occlusion, shadingModel, translucency, GRRPSampleEnvironment(R, brdf.perceptualRoughness));
}

float GRRPDistanceAttenuation(float distanceSquared, float invRangeSquared)
{
    float factor = distanceSquared * invRangeSquared;
    float smoothFactor = saturate(1.0 - factor * factor);
    return smoothFactor * smoothFactor / max(distanceSquared, 1e-4);
}

float3 GRRPLocalIncident(GRRPPunctualLight light, float3 emitter, float3 receiver, out float3 direction)
{
    float3 ray = emitter - receiver;
    float distanceSquared = max(dot(ray, ray), 1e-6);
    direction = ray * rsqrt(distanceSquared);
    float attenuation = GRRPDistanceAttenuation(distanceSquared, light.invRangeSquared);
    if ((light.flags & GRRP_LIGHT_SHAPE_MASK) != 0u)
        attenuation *= saturate(dot(-direction, light.direction));
    if (light.spotScale > 0.0)
    {
        float spot = saturate(dot(-direction, light.direction) * light.spotScale + light.spotOffset);
        attenuation *= spot * spot;
    }
    return light.color * attenuation;
}

float3 GRRPAreaEmitter(GRRPPunctualLight light, uint tap)
{
    // Four quadrature points. Rectangle uses the two-point Gauss rule on both axes.
    // The disc uses four equal azimuths at the radius matching its second moment.
    float coordinate = (light.flags & GRRP_LIGHT_SHAPE_MASK) == GRRP_LIGHT_DISC ? 0.5 : 0.577350269;
    float2 offset = coordinate * float2((tap & 1u) != 0u ? 1.0 : -1.0, (tap & 2u) != 0u ? 1.0 : -1.0);
    return light.position + light.areaRight * (offset.x * light.areaHalfWidth) + light.areaUp * (offset.y * light.areaHalfHeight);
}

void GRRPLightBoundingSphere(GRRPPunctualLight light, out float3 center, out float radius)
{
    if (light.spotScale > 0.0)
    {
        float cosHalf = saturate(-light.spotOffset / light.spotScale);
        if (cosHalf > 0.70710678)
        {
            radius = light.range / (2.0 * cosHalf);
            center = light.position + light.direction * radius;
        }
        else
        {
            float sinHalf = sqrt(max(0.0, 1.0 - cosHalf * cosHalf));
            center = light.position + light.direction * (light.range * cosHalf);
            radius = light.range * sinHalf;
        }
    }
    else
    {
        center = light.position;
        radius = light.range;
    }
}

struct GRRPTileFrustum
{
    float4 planes[4];
    float4 orthoBounds;
};

GRRPTileFrustum GRRPComputeTileFrustum(float2 tileMin, float2 tileMax, float3 camRight, float3 camUp, float3 camForward, bool isOrtho)
{
    GRRPTileFrustum frustum;
    float2 minXY = float2(1e20, 1e20);
    float2 maxXY = float2(-1e20, -1e20);
    [unroll]
    for (uint c = 0u; c < 4u; c++)
    {
        float2 cuv = float2((c & 1u) ? tileMax.x : tileMin.x, (c & 2u) ? tileMax.y : tileMin.y);
        float3 p = GRRPReconstructCameraRelativePosition(cuv, 0.5);
        float vx = dot(p, camRight);
        float vy = dot(p, camUp);
        float vz = max(dot(p, camForward), 1e-4);
        float2 coord = isOrtho ? float2(vx, vy) : float2(vx / vz, vy / vz);
        minXY = min(minXY, coord);
        maxXY = max(maxXY, coord);
    }
    frustum.orthoBounds = float4(minXY.x, maxXY.x, minXY.y, maxXY.y);
    frustum.planes[0] = float4(normalize(float3(1.0, 0.0, -minXY.x)), 0.0);
    frustum.planes[1] = float4(normalize(float3(-1.0, 0.0, maxXY.x)), 0.0);
    frustum.planes[2] = float4(normalize(float3(0.0, 1.0, -minXY.y)), 0.0);
    frustum.planes[3] = float4(normalize(float3(0.0, -1.0, maxXY.y)), 0.0);
    return frustum;
}

uint GRRPDepthSliceBit(float viewDepth, float minDepth, float invDepthRange)
{
    return 1u << min(31u, (uint)max(0.0, (viewDepth - minDepth) * invDepthRange));
}

bool GRRPTestLightTile(GRRPPunctualLight light, GRRPTileFrustum frustum, float3 camRight, float3 camUp, float3 camForward,
    bool isOrtho, float minDepth, float maxDepth, float invDepthRange, uint depthMask)
{
    float3 sphereCenter;
    float sphereRadius;
    GRRPLightBoundingSphere(light, sphereCenter, sphereRadius);
    float3 rel = sphereCenter - _GRRPCameraOrigin;
    float3 v = float3(dot(rel, camRight), dot(rel, camUp), dot(rel, camForward));
    if (v.z + sphereRadius < minDepth || v.z - sphereRadius > maxDepth)
        return false;
    if (isOrtho)
    {
        if (v.x + sphereRadius < frustum.orthoBounds.x || v.x - sphereRadius > frustum.orthoBounds.y ||
            v.y + sphereRadius < frustum.orthoBounds.z || v.y - sphereRadius > frustum.orthoBounds.w)
            return false;
    }
    else
    {
        if (dot(v, frustum.planes[0].xyz) < -sphereRadius ||
            dot(v, frustum.planes[1].xyz) < -sphereRadius ||
            dot(v, frustum.planes[2].xyz) < -sphereRadius ||
            dot(v, frustum.planes[3].xyz) < -sphereRadius)
            return false;
    }
    uint minSlice = (uint)clamp(floor((v.z - sphereRadius - 1e-3 - minDepth) * invDepthRange), 0.0, 31.0);
    uint maxSlice = (uint)clamp(floor((v.z + sphereRadius + 1e-3 - minDepth) * invDepthRange), 0.0, 31.0);
    uint lightMask = (0xFFFFFFFFu >> (31u - (maxSlice - minSlice))) << minSlice;
    return (depthMask & lightMask) != 0u;
}

float3 GRRPPunctualUnshadowed(GRRPPunctualLight light, BRDFData brdf, float3 positionWS, float3 N, float3 V,
    uint shadingModel, float translucency, out float3 irradiance)
{
    irradiance = 0.0;
    float3 delta = light.position - positionWS;
    float distSq = dot(delta, delta);
    if (distSq > light.range * light.range)
        return 0.0;
    uint shape = light.flags & GRRP_LIGHT_SHAPE_MASK;
    if (shape == 0u)
    {
        float safeDistSq = max(distSq, 1e-6);
        float3 L = delta * rsqrt(safeDistSq);
        float NdotL = dot(N, L);
        if (shadingModel != GRRP_SHADING_FOLIAGE && NdotL <= 0.0)
            return 0.0;
        float attenuation = GRRPDistanceAttenuation(safeDistSq, light.invRangeSquared);
        if (light.spotScale > 0.0)
        {
            float spot = saturate(dot(-L, light.direction) * light.spotScale + light.spotOffset);
            if (spot <= 0.0)
                return 0.0;
            attenuation *= spot * spot;
        }
        if (attenuation <= 1e-6)
            return 0.0;
        float3 radiance = light.color * attenuation;
        irradiance = saturate(NdotL) * radiance;
        return GRRPDirectLighting(brdf, N, V, L, radiance, shadingModel, translucency);
    }
    if (dot(-delta, light.direction) <= 0.0)
        return 0.0;
    float3 result = 0.0;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        float3 emitter = GRRPAreaEmitter(light, i);
        float3 L;
        float3 radiance = GRRPLocalIncident(light, emitter, positionWS, L);
        if (any(radiance > 0.0))
        {
            irradiance += saturate(dot(N, L)) * radiance;
            result += GRRPDirectLighting(brdf, N, V, L, radiance, shadingModel, translucency);
        }
    }
    irradiance *= 0.25;
    return result * 0.25;
}

void GRRPPunctualUnshadowedSplit(GRRPPunctualLight light, BRDFData brdf, float3 positionWS, float3 N, float3 V,
    uint shadingModel, float translucency, out float3 diffuse, out float3 specular)
{
    diffuse = 0.0;
    specular = 0.0;
    float3 delta = light.position - positionWS;
    float distSq = dot(delta, delta);
    if (distSq > light.range * light.range)
        return;
    uint shape = light.flags & GRRP_LIGHT_SHAPE_MASK;
    if (shape == 0u)
    {
        float safeDistSq = max(distSq, 1e-6);
        float3 L = delta * rsqrt(safeDistSq);
        float NdotL = dot(N, L);
        if (shadingModel != GRRP_SHADING_FOLIAGE && NdotL <= 0.0)
            return;
        float attenuation = GRRPDistanceAttenuation(safeDistSq, light.invRangeSquared);
        if (light.spotScale > 0.0)
        {
            float spot = saturate(dot(-L, light.direction) * light.spotScale + light.spotOffset);
            if (spot <= 0.0)
                return;
            attenuation *= spot * spot;
        }
        if (attenuation <= 1e-6)
            return;
        float3 radiance = light.color * attenuation;
        GRRPDirectLightingFastSplit(brdf, N, V, L, radiance, shadingModel, translucency, diffuse, specular);
        return;
    }
    if (dot(-delta, light.direction) <= 0.0)
        return;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        float3 emitter = GRRPAreaEmitter(light, i);
        float3 L;
        float3 radiance = GRRPLocalIncident(light, emitter, positionWS, L);
        if (any(radiance > 0.0))
        {
            float3 d, s;
            GRRPDirectLightingFastSplit(brdf, N, V, L, radiance, shadingModel, translucency, d, s);
            diffuse += d;
            specular += s;
        }
    }
    diffuse *= 0.25;
    specular *= 0.25;
}

float3 GRRPPunctualLighting(GRRPPunctualLight light, BRDFData brdf, float3 positionWS, float3 N, float3 V,
    uint shadingModel, float translucency, out float3 irradiance)
{
    float3 result = GRRPPunctualUnshadowed(light, brdf, positionWS, N, V, shadingModel, translucency, irradiance);
    if (!any(irradiance > 0.0) && !any(result > 0.0))
        return 0.0;
    float visibility = GRRPLocalLightShadow(light, positionWS, N);
    irradiance *= visibility;
    return result * visibility;
}

float3 GRRPPunctualLighting(GRRPPunctualLight light, BRDFData brdf, float3 positionWS, float3 N, float3 V,
    uint shadingModel, float translucency)
{
    float3 irradiance;
    return GRRPPunctualLighting(light, brdf, positionWS, N, V, shadingModel, translucency, irradiance);
}

#endif
