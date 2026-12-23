#ifndef GRRP_PATH_TRACING_INCLUDED
#define GRRP_PATH_TRACING_INCLUDED

// Hardware-accelerated DXR 1.1 Path Tracer for GRRP.
// Supports direct sun (soft disk + DXR/terrain/cloud shadows), punctual & area lights
// (Point, Spot, Rectangle, Disc via weighted reservoir sampling), multi-bounce GGX VNDF +
// diffuse/foliage indirect illumination, emissive geometry, cutout alpha, heightfield terrain,
// physical sky / cubemap environment, volumetric clouds, volumetric fog, NRD-style demodulated
// spatiotemporal + multi-iteration A-Trous denoiser, and shared NVIDIA DLSS Ray Reconstruction guides.

#include "Assets/GRRP/ShaderLibrary/Core.hlsl"
#include "Assets/GRRP/ShaderLibrary/Geometry/GeometryData.hlsl"
#include "Assets/GRRP/ShaderLibrary/Lighting.hlsl"
#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"
#include "Assets/GRRP/ShaderLibrary/ScreenTrace.hlsl"
#include "Assets/GRRP/ShaderLibrary/RayTracing.hlsl"
#include "Assets/GRRP/ShaderLibrary/TerrainTrace.hlsl"
#include "Assets/GRRP/ShaderLibrary/CloudLayer.hlsl"
#include "Assets/GRRP/ShaderLibrary/VolumetricFog.hlsl"

#define GRRP_PT_DEBUG_NONE 0u
#define GRRP_PT_DEBUG_DIFFUSE_ALBEDO 1u
#define GRRP_PT_DEBUG_SPECULAR_ALBEDO 2u
#define GRRP_PT_DEBUG_NORMAL_ROUGHNESS 3u
#define GRRP_PT_DEBUG_SPECULAR_HIT_DISTANCE 4u
#define GRRP_PT_DEBUG_DIRECT 5u
#define GRRP_PT_DEBUG_INDIRECT 6u
#define GRRP_PT_DEBUG_DEMOD_DIFFUSE 7u
#define GRRP_PT_DEBUG_DEMOD_SPECULAR 8u
#define GRRP_PT_DEBUG_HISTORY_LENGTH 9u
#define GRRP_PT_DEBUG_VARIANCE 10u
#define GRRP_PT_DEBUG_DIRECT_SHADOW 11u

// Packed uniforms set by PathTracingEffect.
float4 _GRRPPtParams0;          // x: maxRayDistance, y: sunCosHalfAngle, z: indirectIntensity, w: skyIntensity
float4 _GRRPPtParams1;          // x: emissiveIntensity, y: fireflyClamp, z: cameraFar, w: specDemodFloor
uint4 _GRRPPtConfig;            // x: samplesPerPixel, y: maxBounces, z: rrStartBounce, w: flags (bit0=useGBuffer, bit1=writeGuides, bit2=proceduralSky, bit3=denoiseActive, bit4=sunShadowActive)
uint4 _GRRPPtMisc;              // x: frameIndex, y: debugView, z: punctualCount, w: hasSun
float4 _GRRPPtTemporal;         // xy: jitterDeltaUV, z: diffuseTemporalWeight, w: specularTemporalWeight
float4 _GRRPPtTemporalParams;   // x: temporalClamp, y: disocclusionSensitivity, z: foliageDisocclusionRelax, w: maxAccumulatedSamples
float4 _GRRPPtVoxelJitterDelta; // xy: voxelJitterDeltaUV, z: historyFixFrames, w: fireflySuppression
float4 _GRRPPtCameraDelta;      // xyz: currentCameraPos - prevCameraPos, w: staticConvergenceStart
uint4 _GRRPPtTemporalFlags;     // x: historyValid, y: useTemporal, z: stationaryStatic, w: historyFixEnabled
float4 _GRRPPtAtrousParams0;    // x: stepSize, y: sigmaLuminance, z: sigmaNormal, w: sigmaDepth
float4 _GRRPPtAtrousParams1;    // x: specularFilterStrength, y: foliageDisocclusionRelax, z: iterationIndex, w: filterShadowThisIter
float4 _GRRPPtShadowParams;     // x: sunTanHalfAngle, y: shadowTemporalWeight, z: shadowPenumbraScale, w: shadowFilterIterations
float4 _GRRPPtShadowFilterParams; // x: shadowSigmaNormal, y: shadowSigmaColor, z: giSigmaNormal, w: unused
float4 _GRRPPtPreTraceParams;   // x: screenTraceDistance, y: screenTraceSteps, z: proxyBackfaceWindow, w: maxProxySkip
float4 _GRRPSkyParams;          // x: proceduralSky, y: sunSize, z/w: unused

Texture2D<float4> _GRRPGBuffer0;
Texture2D<float4> _GRRPGBuffer2;
Texture2D<float2> _GRRPVelocity;
TextureCube<float4> _GRRPSkyRadiance;

// Denoiser read inputs.
Texture2D<float4> _GRRPPtDiffIn;
Texture2D<float4> _GRRPPtSpecIn;
Texture2D<float2> _GRRPPtShadowIn;
Texture2D<float4> _GRRPPtDiffPrev;
Texture2D<float4> _GRRPPtSpecPrev;
Texture2D<float2> _GRRPPtShadowPrev;
Texture2D<float4> _GRRPPtMomentsPrev;
Texture2D<float4> _GRRPPtMomentsIn;
Texture2D<float4> _GRRPPtGuideCurr;
Texture2D<float4> _GRRPPtGuidePrev;
Texture2D<float4> _GRRPPtPrimaryDiffIn;
Texture2D<float4> _GRRPPtPrimarySpecIn;

// Render & denoiser write outputs.
// Split Trace (built-in denoiser, <=7 UAVs) and TraceRR (DLSS-RR guides, 5 UAVs) so no kernel
// exceeds Unity/D3D11's 8-UAV reflection limit.
RWTexture2D<float4> _GRRPColor;
#ifdef GRRP_PT_RR
RWTexture2D<float4> _GRRPPtDiffuseAlbedo;
RWTexture2D<float4> _GRRPPtSpecularAlbedo;
RWTexture2D<float4> _GRRPPtNormalRoughness;
RWTexture2D<float> _GRRPPtSpecularHitDist;
#else
RWTexture2D<float4> _GRRPPtDiffOut;
RWTexture2D<float4> _GRRPPtSpecOut;
RWTexture2D<float2> _GRRPPtShadowOut;
RWTexture2D<float4> _GRRPPtMomentsOut;
RWTexture2D<float4> _GRRPPtGuideOut;
RWTexture2D<float4> _GRRPPtPrimaryDiffOut;
RWTexture2D<float4> _GRRPPtPrimarySpecOut;
#endif

bool GRRPPtUseGBufferPrimary() { return (_GRRPPtConfig.w & 1u) != 0u; }
bool GRRPPtWriteGuides() { return (_GRRPPtConfig.w & 2u) != 0u; }
bool GRRPPtDenoiseActive() { return (_GRRPPtConfig.w & 8u) != 0u; }
bool GRRPPtSunShadowActive() { return (_GRRPPtConfig.w & 16u) != 0u; }
bool GRRPPtHasProceduralSky() { return _GRRPSkyParams.x > 0.5; }
bool GRRPPtIsPostDenoiseDebug(uint debugView)
{
    return debugView == GRRP_PT_DEBUG_DEMOD_DIFFUSE ||
        debugView == GRRP_PT_DEBUG_DEMOD_SPECULAR ||
        debugView == GRRP_PT_DEBUG_HISTORY_LENGTH ||
        debugView == GRRP_PT_DEBUG_VARIANCE ||
        debugView == GRRP_PT_DEBUG_DIRECT_SHADOW;
}

// ---- Guide Packing (23-bit exact float32 integer + 1.0 validity offset) ----
// bits 0..7   : oct normal X (0..255)
// bits 8..15  : oct normal Y (0..255)
// bits 16..21 : perceptual roughness (0..63)
// bit  22     : foliage flag (0..1)

float PTPackGuide(float3 normalWS, float perceptualRoughness, bool foliage)
{
    uint2 oct = (uint2)round(saturate(GRRPEncodeNormal(normalWS)) * 255.0);
    uint roughQ = (uint)round(saturate(perceptualRoughness) * 63.0);
    uint bits = (oct.x & 255u) | ((oct.y & 255u) << 8u) | ((roughQ & 63u) << 16u) | (foliage ? (1u << 22u) : 0u);
    return 1.0 + (float)bits;
}

float3 PTUnpackGuideNormal(float packed)
{
    uint bits = (uint)max(packed - 1.0, 0.0);
    float2 oct = float2(bits & 255u, (bits >> 8u) & 255u) * (1.0 / 255.0);
    return GRRPDecodeNormal(oct);
}

float PTUnpackGuideRoughness(float packed)
{
    uint bits = (uint)max(packed - 1.0, 0.0);
    return (float)((bits >> 16u) & 63u) * (1.0 / 63.0);
}

bool PTUnpackGuideFoliage(float packed)
{
    uint bits = (uint)max(packed - 1.0, 0.0);
    return (bits & (1u << 22u)) != 0u;
}

// ---- RNG & Math Helpers ----

uint PTPCGHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

uint PTInitRng(uint2 pixel, uint frameIndex, uint sampleIndex)
{
    uint seed = pixel.x * 1973u + pixel.y * 9277u + (frameIndex * 26699u) + (sampleIndex * 104729u) + 911u;
    return PTPCGHash(seed);
}

float PTRand(inout uint state)
{
    state = PTPCGHash(state);
    return (float)(state & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

float2 PTRand2(inout uint state)
{
    return float2(PTRand(state), PTRand(state));
}

float PTLuminance(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float3 PTSanitize(float3 c)
{
    return (all(isfinite(c))) ? max(c, 0.0) : 0.0;
}

float3 PTClampFirefly(float3 c, float maxLum)
{
    c = PTSanitize(c);
    float lum = PTLuminance(c);
    return lum > maxLum ? c * (maxLum / max(lum, 1e-6)) : c;
}

// Clamps demodulated illumination using radiance-equivalent luminance so firefly clamping
// behaves consistently across dark and bright albedos without introducing bias.
float3 PTClampFireflyDemod(float3 demod, float3 factor, float maxRadianceLum)
{
    demod = PTSanitize(demod);
    float radLum = PTLuminance(demod * max(factor, 0.05));
    return radLum > maxRadianceLum ? demod * (maxRadianceLum / max(radLum, 1e-6)) : demod;
}

// Duff et al. 2017 branchless orthonormal basis.
void PTBuildBasis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float bx = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * bx, -s * n.x);
    b = float3(bx, s + n.y * n.y * a, -n.y);
}

float3 PTSampleCosineHemisphere(float3 n, float2 u)
{
    float r = sqrt(saturate(u.x));
    float phi = TWO_PI * u.y;
    float x = r * cos(phi);
    float y = r * sin(phi);
    float z = sqrt(max(0.0, 1.0 - u.x));
    float3 t, b;
    PTBuildBasis(n, t, b);
    return normalize(t * x + b * y + n * z);
}

float2 PTSampleConcentricDisk(float2 u)
{
    float2 offset = 2.0 * u - 1.0;
    if (offset.x == 0.0 && offset.y == 0.0)
        return 0.0;
    float r, theta;
    if (abs(offset.x) > abs(offset.y))
    {
        r = offset.x;
        theta = (PI * 0.25) * (offset.y / offset.x);
    }
    else
    {
        r = offset.y;
        theta = (PI * 0.5) - (PI * 0.25) * (offset.x / offset.y);
    }
    return r * float2(cos(theta), sin(theta));
}

float3 PTSampleCone(float3 axis, float cosHalfAngle, float2 u)
{
    if (cosHalfAngle >= 0.999999)
        return axis;
    float cosTheta = lerp(cosHalfAngle, 1.0, u.x);
    float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
    float phi = TWO_PI * u.y;
    float3 t, b;
    PTBuildBasis(axis, t, b);
    return normalize(t * (sinTheta * cos(phi)) + b * (sinTheta * sin(phi)) + axis * cosTheta);
}

// Heitz 2018 GGX VNDF importance sampling (returns world-space microfacet normal H).
float3 PTSampleGGXVNDF(float3 V, float3 N, float alpha, float2 u)
{
    float3 t, b;
    PTBuildBasis(N, t, b);
    float3 Ve = float3(dot(V, t), dot(V, b), max(dot(V, N), 1e-4));

    float3 Vh = normalize(float3(alpha * Ve.x, alpha * Ve.y, Ve.z));
    float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    float3 T1 = lensq > 1e-7 ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 T2 = cross(Vh, T1);

    float r = sqrt(saturate(u.x));
    float phi = TWO_PI * u.y;
    float t1 = r * cos(phi);
    float t2 = r * sin(phi);
    float s = 0.5 * (1.0 + Vh.z);
    t2 = (1.0 - s) * sqrt(max(0.0, 1.0 - t1 * t1)) + s * t2;

    float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;
    float3 Ne = normalize(float3(alpha * Nh.x, alpha * Nh.y, max(0.0, Nh.z)));
    return normalize(t * Ne.x + b * Ne.y + N * Ne.z);
}

// Height-correlated Smith G2 / G1 ratio for unbiased GGX VNDF bounce weight.
float PTGGXSmithG2OverG1(float NdotV, float NdotL, float a2)
{
    float sqrtV = sqrt(a2 + (1.0 - a2) * NdotV * NdotV);
    float sqrtL = sqrt(a2 + (1.0 - a2) * NdotL * NdotL);
    return (NdotL * (NdotV + sqrtV)) / max(NdotL * sqrtV + NdotV * sqrtL, 1e-7);
}

// ---- Geometric Normal Reconstruction from G-Buffer Depth ----
// Normal-mapped shading normals can tilt 30-60 deg from the true floor/wall plane; offsetting
// origins and guarding bounce hemispheres against the geometric normal prevents rays from diving
// through thin floors and object contact seams into the lower sky hemisphere.

float3 PTPositionAt(uint2 pixel, float depth)
{
    return GRRPReconstructCameraRelativePosition((float2(pixel) + 0.5) * _GRRPScreenSize.zw, depth);
}

float3 PTSurfaceTangent(int2 pixel, int2 axis, float depth, float3 relPos)
{
    int2 limit = (int2)_GRRPScreenSize.xy - 1;
    int2 before = pixel - axis;
    int2 after = pixel + axis;
    float nearDepth = all(before >= 0) ? _GRRPDepth.Load(int3(clamp(before, 0, limit), 0)) : 0.0;
    float farDepth = all(after <= limit) ? _GRRPDepth.Load(int3(clamp(after, 0, limit), 0)) : 0.0;
    if (nearDepth > 0.0 && (farDepth <= 0.0 || abs(nearDepth - depth) < abs(farDepth - depth)))
        return relPos - PTPositionAt((uint2)before, nearDepth);
    if (farDepth > 0.0)
        return PTPositionAt((uint2)after, farDepth) - relPos;
    return 0.0;
}

float3 PTGeometricNormal(uint2 pixel, float depth, float3 relPos, float3 shadingNormal, float3 viewDir, float footprint)
{
    float3 dx = PTSurfaceTangent((int2)pixel, int2(1, 0), depth, relPos);
    float3 dy = PTSurfaceTangent((int2)pixel, int2(0, 1), depth, relPos);
    float3 geom = cross(dx, dy);
    float areaSq = dot(geom, geom);
    float maxEdge = max(0.05, footprint * 12.0);
    bool valid = areaSq > 1e-18 && max(dot(dx, dx), dot(dy, dy)) <= maxEdge * maxEdge;
    if (!valid)
        return shadingNormal;
    float3 n = geom * rsqrt(areaSq);
    if (dot(n, viewDir) < 0.0)
        n = -n;
    // Fall back to the shading normal on razor-thin silhouettes where neighbors lie on other surfaces.
    if (dot(n, shadingNormal) < 0.15)
        return shadingNormal;
    return n;
}

// ---- Unified Scene Representation (DXR TLAS + Heightfield Terrain) ----

struct PTHit
{
    bool valid;
    bool isTerrain;
    bool isScreenHit;
    float distance;
    float3 positionWS;
    float3 normalWS;
    float3 baseColor;
    float3 emission;
    float metallic;
    float smoothness;
    float specular;
    float translucency;
    uint shadingModel;
    bool twoSided;
};

float PTTerrainRayStart(bool isPrimaryGBuffer)
{
    if (GRRPRtUsesSourceMeshes())
        return isPrimaryGBuffer ? 0.0005 : 0.001;
    return isPrimaryGBuffer ? 0.002 : 0.005;
}

// preTraceMode: 0 = off, 1 = near-proxy backface skip only, 2 = full screen-space pre-trace + backface skip.
PTHit PTTraceScene(
    float3 surfacePosWS,
    float3 origin,
    float3 direction,
    float3 geomN,
    uint surfaceShadingModel,
    float footprint,
    float dxrTMin,
    float terrainTMin,
    float tMax,
    uint rtMask,
    uint preTraceMode)
{
    PTHit result = (PTHit)0;
    float closest = tMax;

    float preTraceDist = (preTraceMode >= 2u) ? _GRRPPtPreTraceParams.x : 0.0;
    uint preTraceSteps = (uint)_GRRPPtPreTraceParams.y;
    float nearProxyWindow = (preTraceMode >= 1u)
        ? (GRRPRtUsesSourceMeshes() ? min(_GRRPPtPreTraceParams.z, 0.08) : _GRRPPtPreTraceParams.z)
        : 0.0;

    if (preTraceDist > 0.0 && preTraceSteps > 0u)
    {
        GRRPScreenTraceOptions stOpts = GRRPScreenTraceDefaults(preTraceSteps);
        stOpts.frontFaces = false;
        stOpts.frontTolerance = 0.0;
        stOpts.requireBehindDepth = true;
        GRRPScreenHit screenHit;
        float screenCleared = 0.0;
        if (GRRPTraceScreenEx(origin, direction, min(tMax, preTraceDist), stOpts, screenHit, screenCleared))
        {
            GBufferData sg = GRRPDecodeGBuffer(
                _GRRPGBuffer0.Load(int3(screenHit.pixel, 0)),
                _GRRPGBuffer1.Load(int3(screenHit.pixel, 0)),
                _GRRPGBuffer2.Load(int3(screenHit.pixel, 0)));
            bool sgTwoSided = (sg.shadingModel == GRRP_SHADING_FOLIAGE);
            bool validModel = (sg.shadingModel == GRRP_SHADING_LIT || sg.shadingModel == GRRP_SHADING_FOLIAGE);
            float planeRise = dot(screenHit.position - surfacePosWS, geomN);
            bool samePlane = (surfaceShadingModel != GRRP_SHADING_FOLIAGE) && (dot(sg.normalWS, geomN) > 0.90);
            float minRise = samePlane ? max(0.04, footprint * 2.0) : max(0.012, footprint * 0.6);
            bool abovePlane = (surfaceShadingModel == GRRP_SHADING_FOLIAGE) || (planeRise > minRise);
            if (validModel && abovePlane && (sgTwoSided || dot(sg.normalWS, direction) <= 0.05))
            {
                result.valid = true;
                result.isTerrain = false;
                result.isScreenHit = true;
                result.distance = screenHit.distance;
                result.positionWS = screenHit.position;
                result.normalWS = sg.normalWS;
                result.baseColor = sg.albedo;
                result.emission = 0.0;
                result.metallic = sg.metallic;
                result.smoothness = sg.smoothness;
                result.specular = sg.specular;
                result.translucency = sg.translucency;
                result.shadingModel = sg.shadingModel;
                result.twoSided = sgTwoSided;
                return result;
            }
        }
        if (screenCleared > 0.0)
        {
            // Screen-space confirmed open air: advance DXR tMin past protruding coarse proxy shells.
            float maxSkip = GRRPRtUsesSourceMeshes() ? min(preTraceDist, 0.15) : _GRRPPtPreTraceParams.w;
            dxrTMin = max(dxrTMin, min(screenCleared * 0.85, maxSkip));
        }
    }

    GRRPRtHit rtHit;
    float rtTMin = dxrTMin;
    bool hitMesh = (closest > rtTMin) && GRRPRtTraceClosest(origin, direction, rtTMin, closest, rtMask, rtHit);
    if (hitMesh && nearProxyWindow > 0.0 && rtHit.distance < nearProxyWindow)
    {
        // Skip interior proxy backfaces using interpolated world normal (matching SceneTraceHardware.hlsl)
        // rather than CommittedTriangleFrontFace(), which varies with mesh winding and negative scales.
        [unroll]
        for (uint skip = 0u; skip < 2u && hitMesh && rtHit.distance < nearProxyWindow; skip++)
        {
            GRRPRtSurface sCheck = GRRPRtHitSurface(rtHit, false);
            if (!sCheck.twoSided && !sCheck.foliage && dot(sCheck.normal, direction) > 0.05)
            {
                rtTMin = rtHit.distance + 0.008;
                hitMesh = (rtTMin < closest) && GRRPRtTraceClosest(origin, direction, rtTMin, closest, rtMask, rtHit);
            }
            else
            {
                break;
            }
        }
    }
    if (hitMesh)
        closest = rtHit.distance;

    float terrainDist;
    int terrainIdx = GRRPTraceTerrainEx(origin, direction, terrainTMin, closest, false, terrainDist);
    if (terrainIdx >= 0 && terrainDist < closest)
    {
        GRRPTerrain terrain = _GRRPTerrains[terrainIdx];
        float3 hitPos = origin + direction * terrainDist;
        float2 tuv = GRRPTerrainTraceUV(terrain, hitPos);
        result.valid = true;
        result.isTerrain = true;
        result.isScreenHit = false;
        result.distance = terrainDist;
        result.positionWS = hitPos;
        result.normalWS = GRRPTerrainTraceNormal(terrain, tuv);
        result.baseColor = GRRPRtSanitizeColor(_GITerrainAlbedo.SampleLevel(sampler_LinearClamp, float3(tuv, terrain.heightSlice), 0).rgb);
        result.emission = 0.0;
        result.metallic = 0.0;
        result.smoothness = 0.15;
        result.specular = 0.5;
        result.translucency = 0.0;
        result.shadingModel = GRRP_SHADING_LIT;
        result.twoSided = false;
        return result;
    }

    if (hitMesh)
    {
        GRRPRtSurface s = GRRPRtHitSurface(rtHit, false);
        float3 n = s.normal;
        if (dot(n, -direction) < 0.0)
            n = -n;
        result.valid = true;
        result.isTerrain = false;
        result.isScreenHit = false;
        result.distance = rtHit.distance;
        result.positionWS = GRRPRtHitPosition(origin, direction, rtHit);
        result.normalWS = n;
        result.baseColor = s.baseColor;
        result.emission = s.emission;
        result.metallic = s.metallic;
        result.smoothness = saturate(1.0 - s.roughness);
        result.specular = s.specular;
        result.translucency = s.translucency;
        result.shadingModel = s.foliage ? GRRP_SHADING_FOLIAGE : GRRP_SHADING_LIT;
        result.twoSided = s.twoSided || s.foliage;
    }
    return result;
}

bool PTTraceVisibilityWithBlocker(
    float3 surfacePosWS,
    float3 origin,
    float3 direction,
    float3 geomN,
    uint surfaceShadingModel,
    float footprint,
    float dxrTMin,
    float terrainTMin,
    float tMax,
    uint preTraceMode,
    out float outBlockerDist)
{
    outBlockerDist = -1.0;
    if (tMax <= dxrTMin)
        return true;

    float preTraceDist = (preTraceMode >= 2u) ? _GRRPPtPreTraceParams.x : 0.0;
    uint preTraceSteps = (uint)_GRRPPtPreTraceParams.y;
    float nearProxyWindow = (preTraceMode >= 1u)
        ? (GRRPRtUsesSourceMeshes() ? min(_GRRPPtPreTraceParams.z, 0.08) : _GRRPPtPreTraceParams.z)
        : 0.0;

    if (preTraceDist > 0.0 && preTraceSteps > 0u)
    {
        GRRPScreenTraceOptions stOpts = GRRPScreenTraceDefaults(preTraceSteps);
        stOpts.frontFaces = false;
        stOpts.frontTolerance = 0.0;
        stOpts.requireBehindDepth = true;
        GRRPScreenHit screenHit;
        float screenCleared = 0.0;
        if (GRRPTraceScreenEx(origin, direction, min(tMax, preTraceDist), stOpts, screenHit, screenCleared))
        {
            float3 hitN = GRRPDecodeNormal(_GRRPGBuffer1.Load(int3(screenHit.pixel, 0)).rg);
            bool samePlane = (surfaceShadingModel != GRRP_SHADING_FOLIAGE) && (dot(hitN, geomN) > 0.90);
            float planeRise = dot(screenHit.position - surfacePosWS, geomN);
            float minRise = samePlane ? max(0.04, footprint * 2.0) : max(0.015, footprint * 0.75);
            if (screenHit.distance > max(0.025, footprint * 1.25) &&
                (surfaceShadingModel == GRRP_SHADING_FOLIAGE || planeRise > minRise))
            {
                outBlockerDist = screenHit.distance;
                return false;
            }
        }
        if (screenCleared > 0.0)
        {
            float maxSkip = GRRPRtUsesSourceMeshes() ? min(preTraceDist, 0.15) : _GRRPPtPreTraceParams.w;
            dxrTMin = max(dxrTMin, min(screenCleared * 0.85, maxSkip));
        }
    }

    float blocker;
    float rtTMin = dxrTMin;
    if (tMax > rtTMin && GRRPRtTraceOcclusion(origin, direction, rtTMin, tMax, GRRP_RT_MASK_SHADOW, blocker))
    {
        if (nearProxyWindow > 0.0 && blocker < nearProxyWindow)
        {
            // Fast-path retry only when a near-field hit lies inside the proxy backface window.
            float nearEnd = min(tMax, nearProxyWindow);
            bool skipped = false;
            [unroll]
            for (uint skip = 0u; skip < 2u && rtTMin < nearEnd; skip++)
            {
                GRRPRtHit nearHit;
                if (!GRRPRtTraceClosest(origin, direction, rtTMin, nearEnd, GRRP_RT_MASK_SHADOW, nearHit))
                    break;
                GRRPRtSurface sCheck = GRRPRtHitSurface(nearHit, false);
                if (!sCheck.twoSided && !sCheck.foliage && dot(sCheck.normal, direction) > 0.05)
                {
                    rtTMin = nearHit.distance + 0.008;
                    skipped = true;
                }
                else
                {
                    outBlockerDist = nearHit.distance;
                    return false;
                }
            }
            if (skipped)
            {
                if (rtTMin < tMax && GRRPRtTraceOcclusion(origin, direction, rtTMin, tMax, GRRP_RT_MASK_SHADOW, blocker))
                {
                    outBlockerDist = blocker;
                    return false;
                }
                float retryTerrainDist;
                if (tMax > terrainTMin && GRRPTraceTerrainEx(origin, direction, terrainTMin, tMax, true, retryTerrainDist) >= 0)
                {
                    outBlockerDist = retryTerrainDist;
                    return false;
                }
                return true;
            }
        }
        outBlockerDist = blocker;
        return false;
    }

    float terrainDist;
    if (tMax > terrainTMin && GRRPTraceTerrainEx(origin, direction, terrainTMin, tMax, true, terrainDist) >= 0)
    {
        outBlockerDist = terrainDist;
        return false;
    }
    return true;
}

// Single tight origin bias along the geometric normal so DXR can trace with tMin = 0.0 without
// double-biasing or leaking light through contact seams at object bases.
float3 PTRayOriginOffset(float3 positionWS, float3 offsetNormal, float footprint, float cameraDistance, bool isPrimaryGBuffer)
{
    float posEps = max(max(abs(positionWS.x), abs(positionWS.y)), abs(positionWS.z)) * 1e-5;
    if (isPrimaryGBuffer)
    {
        if (GRRPRtUsesSourceMeshes())
        {
            float bias = max(max(0.0006, posEps), footprint * 0.5 + cameraDistance * 1.5e-4);
            return positionWS + offsetNormal * min(bias, 0.03);
        }
        return GRRPRtShadowOrigin(positionWS, offsetNormal, footprint);
    }
    float secondaryBias = GRRPRtUsesSourceMeshes()
        ? max(0.001, posEps)
        : max(GRRPRtSecondaryRayStart(), posEps);
    return positionWS + offsetNormal * secondaryBias;
}

// ---- Sky & Environment Evaluation ----

float3 PTEvalPrimarySky(float3 direction, float3 backgroundColor)
{
    if (GRRPPtHasProceduralSky())
    {
        float3 sky = _GRRPSkyRadiance.SampleLevel(sampler_LinearClamp, direction, 0).rgb;
        float cosSun = dot(direction, _GRRPMainLightDirection.xyz);
        float sunCos = cos(0.00465 * max(_GRRPSkyParams.y, 0.01));
        float disk = smoothstep(sunCos - 0.00002, sunCos + 0.00002, cosSun);
        float horizon = saturate(direction.y * 20.0 + 0.5);
        sky += _GRRPMainLightColor.rgb * disk * horizon * 4000.0 * saturate(_GRRPSkyParams.y);
        return PTSanitize(sky) * _GRRPPtParams0.w;
    }
    return PTSanitize(backgroundColor) * _GRRPPtParams0.w;
}

float3 PTEvalBounceSky(float3 direction)
{
    float3 rad;
    if (GRRPPtHasProceduralSky())
        rad = _GRRPSkyRadiance.SampleLevel(sampler_LinearClamp, direction, 0).rgb;
    else
        rad = GRRPSampleEnvironment(direction, 0.0);
    return PTSanitize(rad) * (_GRRPPtParams0.w * GRRPCloudSkyLight());
}

// ---- Direct Illumination Split (Sun + Punctual/Area Lights via WRS) ----
// Outputs diffuse irradiance (demodulated by brdf.diffuse) and specular radiance separately
// so primary hits can be losslessly demodulated for NRD-style denoising without division by albedo.

void PTDirectSunSplit(
    float3 positionWS,
    float3 N,
    float3 geomN,
    float3 V,
    BRDFData brdf,
    uint shadingModel,
    float translucency,
    float footprint,
    float cameraDistance,
    bool isPrimaryGBuffer,
    uint preTraceMode,
    inout uint rng,
    out float3 outDiffIrrad,
    out float3 outSpecRad)
{
    outDiffIrrad = 0.0;
    outSpecRad = 0.0;
    if (_GRRPPtMisc.w == 0u)
        return;

    float3 sunDir = PTSampleCone(_GRRPMainLightDirection.xyz, _GRRPPtParams0.y, PTRand2(rng));
    float3 radiance = _GRRPMainLightColor.rgb;
    float3 diffIrrad, specRad;
    GRRPDirectLightingSplit(brdf, N, V, sunDir, radiance, shadingModel, translucency, diffIrrad, specRad);
    if (!any(diffIrrad > 0.0) && !any(specRad > 0.0))
        return;

    float cloudShadow = GRRPCloudShadow(positionWS, sunDir);
    if (cloudShadow <= 1e-4)
        return;

    // Back-lit foliage traces from the opposite face so leaves do not self-occlude; opaque
    // surfaces offset along the geometric normal and trace from tMin = 0 to prevent contact leaks.
    float3 offsetN = shadingModel == GRRP_SHADING_FOLIAGE
        ? (dot(N, sunDir) < 0.0 ? -N : N)
        : geomN;
    float3 shadowOrigin = PTRayOriginOffset(positionWS, offsetN, footprint, cameraDistance, isPrimaryGBuffer);
    float terrainTMin = PTTerrainRayStart(isPrimaryGBuffer);
    float unusedBlocker;
    if (!PTTraceVisibilityWithBlocker(positionWS, shadowOrigin, sunDir, geomN, shadingModel, footprint, 0.0, terrainTMin, _GRRPPtParams0.x, preTraceMode, unusedBlocker))
        return;

    outDiffIrrad = PTSanitize(diffIrrad * cloudShadow);
    outSpecRad = PTSanitize(specRad * cloudShadow);
}

// Separated direct sun visibility + blocker distance for the lightweight SIGMA-style shadow channel.
void PTTraceSunShadow(
    float3 positionWS,
    float3 N,
    float3 geomN,
    uint shadingModel,
    float footprint,
    float cameraDistance,
    bool isPrimaryGBuffer,
    inout uint rng,
    out float outVisibility,
    out float outBlockerDist)
{
    outVisibility = 0.0;
    outBlockerDist = -1.0;
    if (_GRRPPtMisc.w == 0u)
    {
        outVisibility = 1.0;
        return;
    }

    float3 sunAxis = _GRRPMainLightDirection.xyz;
    if (shadingModel != GRRP_SHADING_FOLIAGE && dot(N, sunAxis) <= 0.0)
    {
        outVisibility = 0.0;
        outBlockerDist = 0.0;
        return;
    }

    float3 sunDir = PTSampleCone(sunAxis, _GRRPPtParams0.y, PTRand2(rng));
    float cloudShadow = GRRPCloudShadow(positionWS, sunDir);
    if (cloudShadow <= 1e-4)
    {
        outVisibility = 0.0;
        outBlockerDist = 100.0;
        return;
    }

    float3 offsetN = shadingModel == GRRP_SHADING_FOLIAGE
        ? (dot(N, sunDir) < 0.0 ? -N : N)
        : geomN;
    float3 shadowOrigin = PTRayOriginOffset(positionWS, offsetN, footprint, cameraDistance, isPrimaryGBuffer);
    float terrainTMin = PTTerrainRayStart(isPrimaryGBuffer);
    float blockerDist;
    bool visible = PTTraceVisibilityWithBlocker(positionWS, shadowOrigin, sunDir, geomN, shadingModel, footprint, 0.0, terrainTMin, _GRRPPtParams0.x, isPrimaryGBuffer ? 2u : 0u, blockerDist);
    outVisibility = visible ? cloudShadow : 0.0;
    outBlockerDist = visible ? -1.0 : blockerDist;
}

float3 PTSampleLightEmitter(GRRPPunctualLight light, float3 receiverWS, float2 u)
{
    uint shape = light.flags & GRRP_LIGHT_SHAPE_MASK;
    if (shape == GRRP_LIGHT_RECTANGLE)
    {
        float2 offset = (u * 2.0 - 1.0) * float2(light.areaHalfWidth, light.areaHalfHeight);
        return light.position + light.areaRight * offset.x + light.areaUp * offset.y;
    }
    if (shape == GRRP_LIGHT_DISC)
    {
        float2 disk = PTSampleConcentricDisk(u) * float2(light.areaHalfWidth, light.areaHalfHeight);
        return light.position + light.areaRight * disk.x + light.areaUp * disk.y;
    }
    if (light.sourceRadius > 1e-4)
    {
        float3 toLight = light.position - receiverWS;
        float lenSq = dot(toLight, toLight);
        if (lenSq > light.sourceRadius * light.sourceRadius)
        {
            float3 axis = toLight * rsqrt(lenSq);
            float3 t, b;
            PTBuildBasis(axis, t, b);
            float2 disk = PTSampleConcentricDisk(u) * light.sourceRadius;
            return light.position + t * disk.x + b * disk.y;
        }
    }
    return light.position;
}

void PTDirectPunctualLightsSplit(
    float3 positionWS,
    float3 N,
    float3 geomN,
    float3 V,
    BRDFData brdf,
    uint shadingModel,
    float translucency,
    float footprint,
    float cameraDistance,
    bool isPrimaryGBuffer,
    uint preTraceMode,
    inout uint rng,
    out float3 outDiffIrrad,
    out float3 outSpecRad)
{
    outDiffIrrad = 0.0;
    outSpecRad = 0.0;
    uint totalLights = _GRRPPtMisc.z;
    if (totalLights == 0u)
        return;

    const uint kMaxCandidates = 24u;
    uint candidateCount = min(totalLights, kMaxCandidates);
    float candidateScale = (float)totalLights / (float)candidateCount;

    float weightSum = 0.0;
    float selectedWeight = 0.0;
    float3 selectedDiff = 0.0;
    float3 selectedSpec = 0.0;
    float3 selectedEmitter = 0.0;
    bool hasSelected = false;

    [loop]
    for (uint i = 0u; i < candidateCount; i++)
    {
        uint lightIndex = candidateCount == totalLights
            ? i
            : min((uint)((i + PTRand(rng)) * candidateScale), totalLights - 1u);

        GRRPPunctualLight light = _GRRPPunctualLights[lightIndex];
        float3 toCenter = light.position - positionWS;
        float centerDistSq = dot(toCenter, toCenter);
        if (centerDistSq > light.range * light.range)
            continue;

        float3 emitter = PTSampleLightEmitter(light, positionWS, PTRand2(rng));
        float3 L;
        float3 incident = GRRPLocalIncident(light, emitter, positionWS, L);
        if (!any(incident > 0.0))
            continue;

        float3 candDiff, candSpec;
        GRRPDirectLightingSplit(brdf, N, V, L, incident, shadingModel, translucency, candDiff, candSpec);
        float w = PTLuminance(candDiff * brdf.diffuse + candSpec);
        if (w <= 1e-6 || !isfinite(w))
            continue;

        weightSum += w;
        if (PTRand(rng) * weightSum <= w)
        {
            selectedWeight = w;
            selectedDiff = candDiff;
            selectedSpec = candSpec;
            selectedEmitter = emitter;
            hasSelected = true;
        }
    }

    if (!hasSelected || selectedWeight <= 1e-6)
        return;

    float invPdf = (weightSum / selectedWeight) * candidateScale;
    float3 toEmitter = selectedEmitter - positionWS;
    float emitterDist = length(toEmitter);
    if (emitterDist <= 1e-4)
    {
        outDiffIrrad = PTSanitize(selectedDiff * invPdf);
        outSpecRad = PTSanitize(selectedSpec * invPdf);
        return;
    }

    float3 L = toEmitter / emitterDist;
    float3 offsetN = shadingModel == GRRP_SHADING_FOLIAGE
        ? (dot(N, L) < 0.0 ? -N : N)
        : geomN;
    float3 shadowOrigin = PTRayOriginOffset(positionWS, offsetN, footprint, cameraDistance, isPrimaryGBuffer);
    float terrainTMin = PTTerrainRayStart(isPrimaryGBuffer);
    float tMax = max(0.0, emitterDist - 0.005);
    float unusedBlocker;
    if (!PTTraceVisibilityWithBlocker(positionWS, shadowOrigin, L, geomN, shadingModel, footprint, 0.0, terrainTMin, tMax, preTraceMode, unusedBlocker))
        return;

    outDiffIrrad = PTSanitize(selectedDiff * invPdf);
    outSpecRad = PTSanitize(selectedSpec * invPdf);
}

// ---- BSDF Bounce Sampling (With Optional Lossless Primary Demodulation) ----

bool PTSampleBounce(
    BRDFData brdf,
    float3 N,
    float3 V,
    uint shadingModel,
    float translucency,
    bool demodulatePrimary,
    float3 specDemodFactor,
    inout uint rng,
    out float3 outDir,
    out float3 outWeight,
    out bool outSpecular,
    out bool outTransmitted)
{
    outDir = N;
    outWeight = 0.0;
    outSpecular = false;
    outTransmitted = false;

    float NdotV = max(dot(N, V), 1e-4);
    float3 Fview = GRRPFresnelSchlick(brdf.f0, NdotV);
    float specLum = PTLuminance(Fview);
    float diffLum = PTLuminance(brdf.diffuse) * saturate(1.0 - specLum);

    float total = specLum + diffLum;
    if (total <= 1e-5)
        return false;

    float pSpec = diffLum <= 1e-5 ? 1.0 : (specLum <= 1e-5 ? 0.0 : clamp(specLum / total, 0.05, 0.95));

    if (PTRand(rng) < pSpec)
    {
        float alpha = max(brdf.roughness, 0.002);
        float a2 = alpha * alpha;
        float3 H = PTSampleGGXVNDF(V, N, alpha, PTRand2(rng));
        float3 L = reflect(-V, H);
        float NdotL = dot(N, L);
        if (NdotL <= 1e-5)
            return false;

        float VdotH = saturate(dot(V, H));
        float3 F = GRRPFresnelSchlick(brdf.f0, VdotH);
        float g2OverG1 = PTGGXSmithG2OverG1(NdotV, NdotL, a2);
        float3 specScale = demodulatePrimary ? (F / max(specDemodFactor, 1e-4)) : F;
        outDir = L;
        outWeight = PTSanitize(specScale * (g2OverG1 / max(pSpec, 1e-4)));
        outSpecular = true;
        return any(outWeight > 1e-5);
    }

    float pDiff = max(1.0 - pSpec, 1e-4);
    bool isFoliage = shadingModel == GRRP_SHADING_FOLIAGE && translucency > 0.01;
    float pTrans = isFoliage ? saturate(translucency * 0.45) : 0.0;
    float3 diffScale = demodulatePrimary ? 1.0 : brdf.diffuse;

    if (pTrans > 0.0 && PTRand(rng) < pTrans)
    {
        outDir = PTSampleCosineHemisphere(-N, PTRand2(rng));
        outWeight = PTSanitize(diffScale * (translucency / (pDiff * pTrans)));
        outTransmitted = true;
        return any(outWeight > 1e-5);
    }

    float3 L = PTSampleCosineHemisphere(N, PTRand2(rng));
    float3 halfSum = V + L;
    float halfLenSq = dot(halfSum, halfSum);
    float3 H = halfLenSq > 1e-8 ? halfSum * rsqrt(halfLenSq) : N;
    float3 kD = saturate(1.0 - GRRPFresnelSchlick(brdf.f0, saturate(dot(V, H))));
    outDir = L;
    outWeight = PTSanitize(diffScale * kD / (pDiff * max(1.0 - pTrans, 1e-4)));
    return any(outWeight > 1e-5);
}

// ---- Primary Camera Ray Helper ----

float3 PTSafeNormalize(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return (lenSq > 1e-12 && isfinite(lenSq)) ? v * rsqrt(lenSq) : fallback;
}

void PTCameraRay(float2 uv, out float3 origin, out float3 direction, out float rayLimit)
{
#if UNITY_REVERSED_Z
    const float nearDepth = 1.0;
    const float midDepth = 0.5;
#else
    const float nearDepth = UNITY_NEAR_CLIP_VALUE;
    const float midDepth = 0.5;
#endif
    float3 nearPos = GRRPReconstructCameraRelativePosition(uv, nearDepth);
    float3 midPos = GRRPReconstructCameraRelativePosition(uv, midDepth);
    direction = PTSafeNormalize(midPos - nearPos, -UNITY_MATRIX_V[2].xyz);
    origin = _GRRPCameraOrigin + nearPos;
    float3 camForward = -UNITY_MATRIX_V[2].xyz;
    float remainingDepth = max(_GRRPPtParams1.z - dot(nearPos, camForward), 1.0);
    rayLimit = remainingDepth / max(1e-4, dot(direction, camForward));
}

// ---- Shared DLSS-RR Guide Buffer Writer ----

void PTWriteGuides(uint2 id, float3 diffuseAlbedo, float3 specularAlbedo, float3 normalWS, float perceptualRoughness, float specHitDist)
{
#ifdef GRRP_PT_RR
    if (!GRRPPtWriteGuides())
        return;
    _GRRPPtDiffuseAlbedo[id] = float4(saturate(PTSanitize(diffuseAlbedo)), 1.0);
    _GRRPPtSpecularAlbedo[id] = float4(saturate(PTSanitize(specularAlbedo)), 1.0);
    _GRRPPtNormalRoughness[id] = float4(normalWS, saturate(perceptualRoughness));
    _GRRPPtSpecularHitDist[id] = max(0.0, isfinite(specHitDist) ? specHitDist : 0.0);
#endif
}

// ---- Kernel 1: Trace (with Lossless NRD Demodulation) ----

void GRRPTracePathPixel(uint2 id)
{
    if (any(id >= (uint2)_GRRPScreenSize.xy))
        return;

    float2 uv = (float2(id) + 0.5) * _GRRPScreenSize.zw;
    float3 camRayOrigin, camRayDir;
    float camRayLimit;
    PTCameraRay(uv, camRayOrigin, camRayDir, camRayLimit);

    float3 primaryPosWS = 0.0;
    float3 primaryRelPos = 0.0;
    float primaryDeviceDepth = 0.0;
    float3 primaryNormal = float3(0.0, 1.0, 0.0);
    float3 primaryBaseColor = 0.0;
    float3 primaryEmission = 0.0;
    float primaryMetallic = 0.0;
    float primarySmoothness = 0.0;
    float primarySpecular = 0.5;
    float primaryTranslucency = 0.0;
    uint primaryShadingModel = GRRP_SHADING_NONE;
    float primaryDistance = camRayLimit;
    bool hasPrimaryHit = false;
    bool isGBufferPrimary = GRRPPtUseGBufferPrimary();
    bool denoiseActive = GRRPPtDenoiseActive();

    float3 existingColor = _GRRPColor[id].rgb;

    if (isGBufferPrimary)
    {
        primaryDeviceDepth = _GRRPDepth.Load(int3(id, 0));
        if (primaryDeviceDepth > 0.0)
        {
            primaryRelPos = GRRPReconstructCameraRelativePosition(uv, primaryDeviceDepth);
            primaryPosWS = _GRRPCameraOrigin + primaryRelPos;
            primaryDistance = length(primaryPosWS - _WorldSpaceCameraPos);
            GBufferData g = GRRPDecodeGBuffer(
                _GRRPGBuffer0.Load(int3(id, 0)),
                _GRRPGBuffer1.Load(int3(id, 0)),
                _GRRPGBuffer2.Load(int3(id, 0)));
            primaryNormal = g.normalWS;
            primaryBaseColor = g.albedo;
            primaryEmission = PTSanitize(existingColor) * _GRRPPtParams1.x;
            primaryMetallic = g.metallic;
            primarySmoothness = g.smoothness;
            primarySpecular = g.specular;
            primaryTranslucency = g.translucency;
            primaryShadingModel = g.shadingModel;
            hasPrimaryHit = true;
        }
    }
    else
    {
        PTHit primary = PTTraceScene(camRayOrigin, camRayOrigin, camRayDir, camRayDir, GRRP_SHADING_LIT, 0.0, 0.0, 0.0005, camRayLimit, GRRP_RT_MASK_ALL, 0u);
        if (primary.valid)
        {
            primaryPosWS = primary.positionWS;
            primaryRelPos = primaryPosWS - _GRRPCameraOrigin;
            primaryNormal = primary.normalWS;
            primaryBaseColor = primary.baseColor;
            primaryEmission = primary.emission * _GRRPPtParams1.x;
            primaryMetallic = primary.metallic;
            primarySmoothness = primary.smoothness;
            primarySpecular = primary.specular;
            primaryTranslucency = primary.translucency;
            primaryShadingModel = primary.shadingModel;
            primaryDistance = length(primaryPosWS - _WorldSpaceCameraPos);
            hasPrimaryHit = true;
        }
    }

    uint debugView = _GRRPPtMisc.y;

    // Sky / background pixel.
    if (!hasPrimaryHit)
    {
        PTWriteGuides(id, 0.0, 0.0, 0.0, 1.0, 0.0);
#ifndef GRRP_PT_RR
        if (denoiseActive)
        {
            _GRRPPtDiffOut[id] = 0.0;
            _GRRPPtSpecOut[id] = 0.0;
            _GRRPPtGuideOut[id] = 0.0;
            if (GRRPPtSunShadowActive())
                _GRRPPtShadowOut[id] = float2(1.0, -1.0);
            if (!isGBufferPrimary)
            {
                _GRRPPtPrimaryDiffOut[id] = 0.0;
                _GRRPPtPrimarySpecOut[id] = 0.0;
            }
        }
#endif
        if (debugView != GRRP_PT_DEBUG_NONE)
        {
            _GRRPColor[id] = float4(0.0, 0.0, 0.0, 1.0);
            return;
        }
        float3 sky = PTEvalPrimarySky(camRayDir, existingColor);
        sky = GRRPApplyClouds(sky, camRayDir, 1e30, uv);
        sky = GRRPApplyFog(sky, camRayOrigin + camRayDir * _GRRPPtParams1.z, uv, true);
        _GRRPColor[id] = float4(PTSanitize(sky), 1.0);
        return;
    }

    float3 primaryV = PTSafeNormalize(_WorldSpaceCameraPos - primaryPosWS, -camRayDir);
    if (dot(primaryNormal, primaryV) < 0.0 && primaryShadingModel == GRRP_SHADING_FOLIAGE)
        primaryNormal = -primaryNormal;

    // Unlit primary surface.
    if (primaryShadingModel == GRRP_SHADING_UNLIT || primaryShadingModel == GRRP_SHADING_NONE)
    {
        float3 unlitAlbedo = primaryShadingModel == GRRP_SHADING_UNLIT ? primaryBaseColor : 0.0;
        PTWriteGuides(id, unlitAlbedo, 0.0, primaryNormal, 1.0, 0.0);
#ifndef GRRP_PT_RR
        if (denoiseActive)
        {
            _GRRPPtDiffOut[id] = 0.0;
            _GRRPPtSpecOut[id] = 0.0;
            _GRRPPtGuideOut[id] = 0.0;
            if (GRRPPtSunShadowActive())
                _GRRPPtShadowOut[id] = float2(1.0, -1.0);
            if (!isGBufferPrimary)
            {
                _GRRPPtPrimaryDiffOut[id] = 0.0;
                _GRRPPtPrimarySpecOut[id] = 0.0;
            }
        }
#endif
        if (debugView != GRRP_PT_DEBUG_NONE)
        {
            float3 dbg = debugView == GRRP_PT_DEBUG_DIFFUSE_ALBEDO ? LinearToSRGB(saturate(unlitAlbedo)) :
                debugView == GRRP_PT_DEBUG_NORMAL_ROUGHNESS ? primaryNormal * 0.5 + 0.5 : 0.0;
            _GRRPColor[id] = float4(dbg, 1.0);
            return;
        }
        float3 col = primaryEmission + unlitAlbedo;
        col = GRRPApplyClouds(col, PTSafeNormalize(primaryPosWS - _WorldSpaceCameraPos, camRayDir), primaryDistance, uv);
        col = GRRPApplyFog(col, primaryPosWS, uv, false);
        _GRRPColor[id] = float4(PTSanitize(col), 1.0);
        return;
    }

    BRDFData primaryBrdf = GRRPBRDFData(primaryBaseColor, primaryMetallic, primarySmoothness, primarySpecular);
    float primaryNdotV = max(dot(primaryNormal, primaryV), 1e-4);
    float3 guideDiffuse = primaryBrdf.diffuse;
    float3 guideSpecular = GRRPEnvBRDFApprox2(primaryBrdf.f0, primaryBrdf.roughness, primaryNdotV);
    float specDemodFloor = max(_GRRPPtParams1.w, 1e-3);
    float3 specDemodFactor = max(guideSpecular, specDemodFloor);

    // Pixel footprint and geometric normal at primary hit for leak-free ray origins & bounce clamping.
    float primaryFootprint = primaryDistance * _GRRPPixelFootprint.x + _GRRPPixelFootprint.y;
    float3 primaryGeomNormal = (isGBufferPrimary && primaryShadingModel != GRRP_SHADING_FOLIAGE)
        ? PTGeometricNormal(id, primaryDeviceDepth, primaryRelPos, primaryNormal, primaryV, primaryFootprint)
        : primaryNormal;

    uint spp = max(_GRRPPtConfig.x, 1u);
    uint maxBounces = max(_GRRPPtConfig.y, 1u);
    uint rrStartBounce = max(_GRRPPtConfig.z, 1u);
    float indirectIntensity = _GRRPPtParams0.z;
    float emissiveIntensity = _GRRPPtParams1.x;
    float fireflyClamp = _GRRPPtParams1.y;
    float maxRayDist = _GRRPPtParams0.x;

    bool separateSun = GRRPPtSunShadowActive();
    float3 directDiffAccum = 0.0;
    float3 directSpecAccum = 0.0;
    float3 indirectDiffAccum = 0.0;
    float3 indirectSpecAccum = 0.0;
    float specHitDistSum = 0.0;
    uint specHitSamples = 0u;
    float sunVisSum = 0.0;
    float sunHitDistSum = 0.0;
    uint sunHitCount = 0u;

    [loop]
    for (uint s = 0u; s < spp; s++)
    {
        uint rng = PTInitRng(id, _GRRPPtMisc.x, s);

        float3 posWS = primaryPosWS;
        float3 N = primaryNormal;
        float3 geomN = primaryGeomNormal;
        float3 V = primaryV;
        BRDFData brdf = primaryBrdf;
        uint shadingModel = primaryShadingModel;
        float translucency = primaryTranslucency;
        float footprint = primaryFootprint;
        float hitCamDist = primaryDistance;
        bool onGBuffer = isGBufferPrimary;

        // Direct illumination at primary hit. When separateSun is active, direct sun visibility +
        // blocker distance goes into the compact R16G16 shadow channel so wide GI filtering never
        // blurs crisp shadows or bleeds sunlit irradiance across shadow edges.
        float3 sunDiff = 0.0, sunSpec = 0.0, puncDiff, puncSpec;
        if (separateSun)
        {
            float sampleVis, sampleBlocker;
            PTTraceSunShadow(posWS, N, geomN, shadingModel, footprint, hitCamDist, onGBuffer, rng, sampleVis, sampleBlocker);
            sunVisSum += sampleVis;
            if (sampleBlocker >= 0.0)
            {
                sunHitDistSum += sampleBlocker;
                sunHitCount++;
            }
        }
        else
        {
            PTDirectSunSplit(posWS, N, geomN, V, brdf, shadingModel, translucency, footprint, hitCamDist, onGBuffer, onGBuffer ? 2u : 0u, rng, sunDiff, sunSpec);
        }
        PTDirectPunctualLightsSplit(posWS, N, geomN, V, brdf, shadingModel, translucency, footprint, hitCamDist, onGBuffer, onGBuffer ? 2u : 0u, rng, puncDiff, puncSpec);
        directDiffAccum += sunDiff + puncDiff;
        directSpecAccum += (sunSpec + puncSpec) / specDemodFactor;

        float3 throughput = 1.0;
        bool pathIsSpecular = false;
        float3 pathClampFactor = guideDiffuse;

        [loop]
        for (uint bounce = 0u; bounce < maxBounces; bounce++)
        {
            bool demodPrimary = (bounce == 0u);
            float3 nextDir, bounceWeight;
            bool choseSpecular, choseTransmitted;
            if (!PTSampleBounce(brdf, N, V, shadingModel, translucency, demodPrimary, specDemodFactor,
                    rng, nextDir, bounceWeight, choseSpecular, choseTransmitted))
                break;

            // Keep opaque bounce rays above the geometric surface so tilted normal maps on floors
            // cannot send rays underneath thin geometry or terrain into the lower sky hemisphere.
            if (!choseTransmitted && shadingModel != GRRP_SHADING_FOLIAGE)
            {
                float geomDot = dot(nextDir, geomN);
                if (geomDot < 0.02)
                    nextDir = PTSafeNormalize(nextDir + geomN * (0.02 - geomDot), geomN);
            }

            throughput *= bounceWeight;
            if (bounce == 0u)
            {
                throughput *= indirectIntensity;
                pathIsSpecular = choseSpecular;
                pathClampFactor = choseSpecular ? specDemodFactor : guideDiffuse;
            }

            if (!any(throughput > 1e-5))
                break;

            if (bounce + 1u >= rrStartBounce)
            {
                float3 effThroughput = throughput * pathClampFactor;
                float pSurvive = clamp(max(effThroughput.r, max(effThroughput.g, effThroughput.b)), 0.05, 0.95);
                if (PTRand(rng) > pSurvive)
                    break;
                throughput /= pSurvive;
            }

            float3 offsetN = choseTransmitted ? -N : (shadingModel == GRRP_SHADING_FOLIAGE ? N : geomN);
            float3 rayOrigin = PTRayOriginOffset(posWS, offsetN, footprint, hitCamDist, onGBuffer);
            float terrainTMin = PTTerrainRayStart(onGBuffer);

            uint rayPreTrace = (bounce == 0u && onGBuffer) ? 2u : (onGBuffer ? 1u : 0u);
            PTHit hit = PTTraceScene(posWS, rayOrigin, nextDir, geomN, shadingModel, footprint, 0.0, terrainTMin, maxRayDist, GRRP_RT_MASK_GI, rayPreTrace);
            if (!hit.valid)
            {
                if (bounce == 0u && choseSpecular)
                {
                    specHitDistSum += maxRayDist;
                    specHitSamples++;
                }
                float3 skyContrib = PTClampFireflyDemod(throughput * PTEvalBounceSky(nextDir), pathClampFactor, fireflyClamp);
                if (pathIsSpecular)
                    indirectSpecAccum += skyContrib;
                else
                    indirectDiffAccum += skyContrib;
                break;
            }

            if (bounce == 0u && choseSpecular)
            {
                specHitDistSum += hit.distance;
                specHitSamples++;
            }

            // Hit emission.
            if (any(hit.emission > 0.0))
            {
                float3 emitContrib = PTClampFireflyDemod(throughput * (hit.emission * emissiveIntensity), pathClampFactor, fireflyClamp);
                if (pathIsSpecular)
                    indirectSpecAccum += emitContrib;
                else
                    indirectDiffAccum += emitContrib;
            }

            // Advance path state to the hit surface.
            posWS = hit.positionWS;
            N = hit.normalWS;
            V = -nextDir;
            if (dot(N, V) < 0.0)
                N = -N;
            geomN = N;
            brdf = GRRPBRDFData(hit.baseColor, hit.metallic, hit.smoothness, hit.specular);
            shadingModel = hit.shadingModel;
            translucency = hit.translucency;
            hitCamDist = length(posWS - _WorldSpaceCameraPos);
            onGBuffer = hit.isScreenHit;
            footprint = onGBuffer ? (hitCamDist * _GRRPPixelFootprint.x + _GRRPPixelFootprint.y) : 0.0;

            // Next Event Estimation at bounce hit. When the hit came from screen-space G-buffer
            // pre-trace, keep G-buffer origin offset and near-proxy backface skipping so NEE rays
            // leaving raster geometry do not self-shadow inside coarse RT proxies.
            uint bouncePreTrace = onGBuffer ? 1u : 0u;
            float3 bSunD, bSunS, bPuncD, bPuncS;
            PTDirectSunSplit(posWS, N, geomN, V, brdf, shadingModel, translucency, footprint, hitCamDist, onGBuffer, bouncePreTrace, rng, bSunD, bSunS);
            PTDirectPunctualLightsSplit(posWS, N, geomN, V, brdf, shadingModel, translucency, footprint, hitCamDist, onGBuffer, bouncePreTrace, rng, bPuncD, bPuncS);
            float3 bounceDirect = (bSunD + bPuncD) * brdf.diffuse + (bSunS + bPuncS);
            float3 neeContrib = PTClampFireflyDemod(throughput * bounceDirect, pathClampFactor, fireflyClamp);
            if (pathIsSpecular)
                indirectSpecAccum += neeContrib;
            else
                indirectDiffAccum += neeContrib;
        }
    }

    float invSpp = rcp((float)spp);
    float3 directDiff = PTSanitize(directDiffAccum * invSpp);
    float3 directSpec = PTSanitize(directSpecAccum * invSpp);
    float3 indirectDiff = PTSanitize(indirectDiffAccum * invSpp);
    float3 indirectSpec = PTSanitize(indirectSpecAccum * invSpp);
    float3 totalDiffIrrad = directDiff + indirectDiff;
    float3 totalSpecDemod = directSpec + indirectSpec;
    float specHitDist = specHitSamples > 0u ? (specHitDistSum / (float)specHitSamples) : 0.0;

    PTWriteGuides(id, guideDiffuse, guideSpecular, primaryNormal, primaryBrdf.perceptualRoughness, specHitDist);

    // Pre-denoise diagnostic views bypass denoising and output directly.
    if (debugView != GRRP_PT_DEBUG_NONE && (!denoiseActive || !GRRPPtIsPostDenoiseDebug(debugView)))
    {
        float3 directColor = directDiff * guideDiffuse + directSpec * specDemodFactor;
        float3 indirectColor = indirectDiff * guideDiffuse + indirectSpec * specDemodFactor;
        float3 dbg = 0.0;
        if (debugView == GRRP_PT_DEBUG_DIFFUSE_ALBEDO)
            dbg = LinearToSRGB(saturate(guideDiffuse));
        else if (debugView == GRRP_PT_DEBUG_SPECULAR_ALBEDO)
            dbg = LinearToSRGB(saturate(guideSpecular));
        else if (debugView == GRRP_PT_DEBUG_NORMAL_ROUGHNESS)
            dbg = primaryNormal * 0.5 + 0.5;
        else if (debugView == GRRP_PT_DEBUG_SPECULAR_HIT_DISTANCE)
            dbg = saturate(specHitDist / max(maxRayDist * 0.25, 1.0)).xxx;
        else if (debugView == GRRP_PT_DEBUG_DIRECT)
            dbg = LinearToSRGB(directColor / (1.0 + max(directColor.r, max(directColor.g, directColor.b))));
        else if (debugView == GRRP_PT_DEBUG_INDIRECT)
            dbg = LinearToSRGB(indirectColor / (1.0 + max(indirectColor.r, max(indirectColor.g, indirectColor.b))));
        else if (debugView == GRRP_PT_DEBUG_DEMOD_DIFFUSE)
            dbg = LinearToSRGB(totalDiffIrrad / (1.0 + max(totalDiffIrrad.r, max(totalDiffIrrad.g, totalDiffIrrad.b))));
        else if (debugView == GRRP_PT_DEBUG_DEMOD_SPECULAR)
            dbg = LinearToSRGB(totalSpecDemod / (1.0 + max(totalSpecDemod.r, max(totalSpecDemod.g, totalSpecDemod.b))));
        _GRRPColor[id] = float4(dbg, 1.0);
        return;
    }

#ifndef GRRP_PT_RR
    if (denoiseActive)
    {
        // Write demodulated diffuse irradiance, demodulated specular + hit distance, and compact guide.
        // In G-Buffer primary mode, _GRRPColor is intentionally left untouched so G-Buffer emission
        // survives to Remodulate without allocating an extra emission render target.
        _GRRPPtDiffOut[id] = float4(totalDiffIrrad, 1.0);
        _GRRPPtSpecOut[id] = float4(totalSpecDemod, specHitSamples > 0u ? specHitDist : -1.0);
        if (separateSun)
            _GRRPPtShadowOut[id] = float2(saturate(sunVisSum * invSpp), sunHitCount > 0u ? (sunHitDistSum / (float)sunHitCount) : -1.0);
        _GRRPPtGuideOut[id] = float4(primaryRelPos, PTPackGuide(primaryNormal, primaryBrdf.perceptualRoughness, primaryShadingModel == GRRP_SHADING_FOLIAGE));
        if (!isGBufferPrimary)
        {
            _GRRPPtPrimaryDiffOut[id] = float4(guideDiffuse, primaryDistance);
            _GRRPPtPrimarySpecOut[id] = float4(specDemodFactor, 1.0);
            _GRRPColor[id] = float4(PTSanitize(primaryEmission), 1.0);
        }
        return;
    }
#endif

    float3 totalRadiance = primaryEmission + totalDiffIrrad * guideDiffuse + totalSpecDemod * specDemodFactor;
    float3 toSurface = primaryPosWS - _WorldSpaceCameraPos;
    totalRadiance = GRRPApplyClouds(totalRadiance, PTSafeNormalize(toSurface, camRayDir), primaryDistance, uv);
    totalRadiance = GRRPApplyFog(totalRadiance, primaryPosWS, uv, false);
    _GRRPColor[id] = float4(PTSanitize(totalRadiance), 1.0);
}

#ifndef GRRP_PT_RR
// ---- NRD-Style Geometry Validation & Reprojection Helpers ----

float PTGrazingBoost(float3 n, float3 relPos)
{
    float3 viewDir = PTSafeNormalize(-relPos, float3(0.0, 0.0, 1.0));
    float ndotv = max(abs(dot(n, viewDir)), 0.12);
    return rcp(lerp(0.35, 1.0, ndotv));
}

float PTEvalTemporalGeometry(
    float3 n,
    float3 expectedRelPos,
    float4 oldGuide,
    float baseTol,
    float grazingBoost,
    bool foliage,
    float foliageRelax,
    bool dynamicMotion,
    float3 camFwd)
{
    if (oldGuide.w <= 0.0)
        return 0.0;
    bool oldFoliage = PTUnpackGuideFoliage(oldGuide.w);
    if (oldFoliage != foliage)
        return 0.0;

    float3 oldN = PTUnpackGuideNormal(oldGuide.w);
    float3 delta = oldGuide.xyz - expectedRelPos;

    if (foliage)
    {
        // Thin grass blades and leaves sway in wind and flip normal across subpixel samples.
        // Never hard-reject by signed normal dot; guard layer separation via eye-depth + relaxed lateral bound.
        float tol = baseTol * foliageRelax;
        float eyeErr = abs(dot(camFwd, delta));
        float maxEye = dynamicMotion ? tol * 3.0 : tol * 1.85;
        if (eyeErr >= maxEye)
            return 0.0;
        if (!dynamicMotion)
        {
            float distSq = dot(delta, delta);
            float maxLat = tol * 3.5;
            if (distSq >= maxLat * maxLat)
                return 0.0;
            float distFactor = saturate(1.0 - distSq / (maxLat * maxLat));
            return max(0.12, distFactor * lerp(0.55, 1.0, abs(dot(n, oldN))));
        }
        float eyeFactor = saturate(1.0 - eyeErr / maxEye);
        return max(0.15, eyeFactor * lerp(0.55, 1.0, abs(dot(n, oldN))));
    }

    float nDot = dot(n, oldN);
    if (nDot <= 0.2)
        return 0.0;

    if (dynamicMotion)
    {
        // Moving opaque object: compare eye-depth error and normal agreement rather than rigid world delta.
        float eyeErr = abs(dot(camFwd, delta));
        float maxEye = max(baseTol * grazingBoost * 3.5, 0.12);
        if (eyeErr >= maxEye)
            return 0.0;
        float w = pow(saturate(nDot), 4.0) * saturate(1.0 - eyeErr / maxEye);
        return w >= 0.04 ? w : 0.0;
    }

    float planeTol = baseTol * grazingBoost;
    float planeErr = max(abs(dot(n, delta)), abs(dot(oldN, delta)));
    float planeNorm = planeErr / max(planeTol, 1e-4);
    float w = planeNorm < 1.0 ? pow(saturate(nDot), 6.0) * (1.0 - planeNorm * planeNorm) : 0.0;

    // Thin curved opaque geometry (twigs, wires, poles) can shift normal-map slope within one pixel footprint.
    float distSq = dot(delta, delta);
    float thinRadius = baseTol * 1.15;
    if (distSq < thinRadius * thinRadius && nDot > 0.35)
        w = max(w, 0.45 * saturate(nDot) * (1.0 - distSq / (thinRadius * thinRadius)));

    return w >= 0.04 ? w : 0.0;
}

float PTGatherHistoryBilinear(
    float2 prevUV,
    float3 n,
    float roughness,
    float3 expectedRelPos,
    float baseTol,
    float grazingBoost,
    bool foliage,
    float foliageRelax,
    bool dynamicMotion,
    float3 camFwd,
    bool forSpecular,
    bool gatherShadow,
    out float3 outDiff,
    out float3 outSpec,
    out float outSpecHitDist,
    out float4 outMoments,
    out float2 outShadow)
{
    outDiff = 0.0;
    outSpec = 0.0;
    outSpecHitDist = 0.0;
    outMoments = 0.0;
    outShadow = float2(1.0, -1.0);

    if (any(prevUV < 0.0) || any(prevUV >= 1.0))
        return 0.0;

    float2 prevPixel = prevUV * _GRRPScreenSize.xy - 0.5;
    int2 base = (int2)floor(prevPixel);
    float2 f = prevPixel - float2(base);
    int2 limit = (int2)_GRRPScreenSize.xy - 1;

    float wSum = 0.0;
    float hitWSum = 0.0;
    float shadowVisSum = 0.0;
    float shadowHitSum = 0.0;
    float shadowHitWSum = 0.0;
    [unroll]
    for (int oy = 0; oy <= 1; oy++)
    {
        [unroll]
        for (int ox = 0; ox <= 1; ox++)
        {
            int2 p = base + int2(ox, oy);
            if (any(p < 0) || any(p > limit))
                continue;
            float bw = (ox == 0 ? (1.0 - f.x) : f.x) * (oy == 0 ? (1.0 - f.y) : f.y);
            if (bw <= 1e-5)
                continue;

            float4 oldGuide = _GRRPPtGuidePrev.Load(int3(p, 0));
            float gw = PTEvalTemporalGeometry(n, expectedRelPos, oldGuide, baseTol, grazingBoost, foliage, foliageRelax, dynamicMotion, camFwd);
            if (gw <= 0.0)
                continue;

            if (forSpecular)
            {
                float oldRough = PTUnpackGuideRoughness(oldGuide.w);
                gw *= exp(-abs(oldRough - roughness) / max(0.08 + roughness * 0.25, 0.08));
            }

            float w = bw * gw;
            if (w <= 1e-5)
                continue;

            float4 m = _GRRPPtMomentsPrev.Load(int3(p, 0));
            if (m.z <= 0.0 && m.w <= 0.0)
                continue;

            float4 hDiff = _GRRPPtDiffPrev.Load(int3(p, 0));
            float4 hSpec = _GRRPPtSpecPrev.Load(int3(p, 0));
            outDiff += PTSanitize(hDiff.rgb) * w;
            outSpec += PTSanitize(hSpec.rgb) * w;
            outMoments += m * w;
            if (hSpec.a > 0.0)
            {
                outSpecHitDist += hSpec.a * w;
                hitWSum += w;
            }
            if (gatherShadow)
            {
                float2 hSh = _GRRPPtShadowPrev.Load(int3(p, 0));
                shadowVisSum += saturate(hSh.x) * w;
                if (hSh.y >= 0.0)
                {
                    shadowHitSum += hSh.y * w;
                    shadowHitWSum += w;
                }
            }
            wSum += w;
        }
    }

    if (wSum > 1e-5)
    {
        float invW = rcp(wSum);
        outDiff *= invW;
        outSpec *= invW;
        outMoments *= invW;
        outSpecHitDist = hitWSum > 1e-5 ? (outSpecHitDist / hitWSum) : -1.0;
        if (gatherShadow)
            outShadow = float2(shadowVisSum * invW, shadowHitWSum > 1e-5 ? (shadowHitSum / shadowHitWSum) : -1.0);
    }
    return wSum;
}

// 3x3 fallback search for subpixel-thin grass blades, foliage edges, fences, and wires
// whose 2x2 bilinear footprint misses during camera rotation or subpixel jitter.
float PTGatherHistoryFallback3x3(
    float2 prevUV,
    float3 n,
    float roughness,
    float3 expectedRelPos,
    float baseTol,
    float grazingBoost,
    bool foliage,
    float foliageRelax,
    bool dynamicMotion,
    float3 camFwd,
    bool gatherShadow,
    out float3 outDiff,
    out float3 outSpec,
    out float outSpecHitDist,
    out float4 outMoments,
    out float2 outShadow)
{
    outDiff = 0.0;
    outSpec = 0.0;
    outSpecHitDist = 0.0;
    outMoments = 0.0;
    outShadow = float2(1.0, -1.0);

    if (any(prevUV < 0.0) || any(prevUV >= 1.0))
        return 0.0;

    float2 prevPixel = prevUV * _GRRPScreenSize.xy - 0.5;
    int2 center = (int2)round(prevPixel);
    int2 limit = (int2)_GRRPScreenSize.xy - 1;

    float wSum = 0.0;
    float hitWSum = 0.0;
    float shadowVisSum = 0.0;
    float shadowHitSum = 0.0;
    float shadowHitWSum = 0.0;
    [unroll]
    for (int oy = -1; oy <= 1; oy++)
    {
        [unroll]
        for (int ox = -1; ox <= 1; ox++)
        {
            int2 p = center + int2(ox, oy);
            if (any(p < 0) || any(p > limit))
                continue;

            float4 oldGuide = _GRRPPtGuidePrev.Load(int3(p, 0));
            float gw = PTEvalTemporalGeometry(n, expectedRelPos, oldGuide, baseTol * 1.25, grazingBoost, foliage, foliageRelax, dynamicMotion, camFwd);
            if (gw <= 0.0)
                continue;

            float2 dp = float2(p) - prevPixel;
            float sw = exp2(-2.25 * dot(dp, dp));
            float w = sw * gw;
            if (w <= 1e-5)
                continue;

            float4 m = _GRRPPtMomentsPrev.Load(int3(p, 0));
            if (m.z <= 0.0 && m.w <= 0.0)
                continue;

            float4 hDiff = _GRRPPtDiffPrev.Load(int3(p, 0));
            float4 hSpec = _GRRPPtSpecPrev.Load(int3(p, 0));
            outDiff += PTSanitize(hDiff.rgb) * w;
            outSpec += PTSanitize(hSpec.rgb) * w;
            outMoments += m * w;
            if (hSpec.a > 0.0)
            {
                outSpecHitDist += hSpec.a * w;
                hitWSum += w;
            }
            if (gatherShadow)
            {
                float2 hSh = _GRRPPtShadowPrev.Load(int3(p, 0));
                shadowVisSum += saturate(hSh.x) * w;
                if (hSh.y >= 0.0)
                {
                    shadowHitSum += hSh.y * w;
                    shadowHitWSum += w;
                }
            }
            wSum += w;
        }
    }

    if (wSum > 1e-5)
    {
        float invW = rcp(wSum);
        outDiff *= invW;
        outSpec *= invW;
        outMoments *= invW;
        outSpecHitDist = hitWSum > 1e-5 ? (outSpecHitDist / hitWSum) : -1.0;
        if (gatherShadow)
            outShadow = float2(shadowVisSum * invW, shadowHitWSum > 1e-5 ? (shadowHitSum / shadowHitWSum) : -1.0);
    }
    return wSum;
}

// Geometry-aware 3x3 neighborhood stats for firefly suppression, variance clamping, and initial spatial variance.
void PTComputeNeighborhoodStats(
    int2 id,
    float3 centerPos,
    float3 centerN,
    bool centerFoliage,
    float centerTol,
    float3 centerDiff,
    float3 centerSpec,
    float centerShadowVis,
    bool suppressFireflies,
    bool gatherShadow,
    out float3 outDiffClean,
    out float3 outSpecClean,
    out float3 outDiffMean,
    out float3 outDiffStd,
    out float3 outSpecMean,
    out float3 outSpecStd,
    out float outSpatialDiffVar,
    out float outShadowMean,
    out float outShadowStd)
{
    int2 limit = (int2)_GRRPScreenSize.xy - 1;
    float3 diffM1 = 0.0, diffM2 = 0.0;
    float3 specM1 = 0.0, specM2 = 0.0;
    float lumM1 = 0.0, lumM2 = 0.0;
    float shM1 = 0.0, shM2 = 0.0;
    float wSum = 0.0;

    float3 nbDiffM1 = 0.0, nbDiffM2 = 0.0;
    float3 nbSpecM1 = 0.0, nbSpecM2 = 0.0;
    float nbWSum = 0.0;

    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 p = clamp(id + int2(x, y), 0, limit);
            float4 g = _GRRPPtGuideCurr.Load(int3(p, 0));
            if (g.w <= 0.0)
                continue;
            bool pFoliage = PTUnpackGuideFoliage(g.w);
            if (pFoliage != centerFoliage)
                continue;

            float w = 1.0;
            if (x != 0 || y != 0)
            {
                float3 pN = PTUnpackGuideNormal(g.w);
                float3 dPos = g.xyz - centerPos;
                if (centerFoliage)
                {
                    float dist = length(dPos);
                    w = saturate(1.0 - dist / max(centerTol * 6.0, 0.15)) * lerp(0.55, 1.0, abs(dot(centerN, pN)));
                }
                else
                {
                    float planeErr = abs(dot(centerN, dPos));
                    w = saturate(1.0 - planeErr / max(centerTol * 2.5, 0.04)) * pow(saturate(dot(centerN, pN)), 4.0);
                }
                if (w <= 0.05)
                    continue;
            }

            float3 d = (x == 0 && y == 0) ? centerDiff : PTSanitize(_GRRPPtDiffIn.Load(int3(p, 0)).rgb);
            float3 s = (x == 0 && y == 0) ? centerSpec : PTSanitize(_GRRPPtSpecIn.Load(int3(p, 0)).rgb);

            diffM1 += d * w;
            diffM2 += (d * d) * w;
            specM1 += s * w;
            specM2 += (s * s) * w;
            float lum = PTLuminance(d);
            lumM1 += lum * w;
            lumM2 += (lum * lum) * w;
            if (gatherShadow)
            {
                float sv = (x == 0 && y == 0) ? centerShadowVis : saturate(_GRRPPtShadowIn.Load(int3(p, 0)).x);
                shM1 += sv * w;
                shM2 += (sv * sv) * w;
            }
            wSum += w;

            if (x != 0 || y != 0)
            {
                nbDiffM1 += d * w;
                nbDiffM2 += (d * d) * w;
                nbSpecM1 += s * w;
                nbSpecM2 += (s * s) * w;
                nbWSum += w;
            }
        }
    }

    outDiffClean = centerDiff;
    outSpecClean = centerSpec;

    if (suppressFireflies && nbWSum > 0.75)
    {
        float invNb = rcp(nbWSum);
        float3 nbDiffMean = nbDiffM1 * invNb;
        float3 nbDiffStd = sqrt(max(nbDiffM2 * invNb - nbDiffMean * nbDiffMean, 0.0));
        float maxDiffLum = max(PTLuminance(nbDiffMean + nbDiffStd * 2.5) * 3.5, 0.5);
        float cDiffLum = PTLuminance(centerDiff);
        if (cDiffLum > maxDiffLum)
            outDiffClean = centerDiff * (maxDiffLum / max(cDiffLum, 1e-6));

        float3 nbSpecMean = nbSpecM1 * invNb;
        float3 nbSpecStd = sqrt(max(nbSpecM2 * invNb - nbSpecMean * nbSpecMean, 0.0));
        float maxSpecLum = max(PTLuminance(nbSpecMean + nbSpecStd * 2.5) * 4.0, 0.75);
        float cSpecLum = PTLuminance(centerSpec);
        if (cSpecLum > maxSpecLum)
            outSpecClean = centerSpec * (maxSpecLum / max(cSpecLum, 1e-6));
    }

    float invW = rcp(max(wSum, 1e-5));
    outDiffMean = diffM1 * invW;
    outDiffStd = sqrt(max(diffM2 * invW - outDiffMean * outDiffMean, 0.0));
    outSpecMean = specM1 * invW;
    outSpecStd = sqrt(max(specM2 * invW - outSpecMean * outSpecMean, 0.0));
    float lMean = lumM1 * invW;
    outSpatialDiffVar = max(lumM2 * invW - lMean * lMean, 0.0);
    outShadowMean = gatherShadow ? (shM1 * invW) : 1.0;
    outShadowStd = gatherShadow ? sqrt(max(shM2 * invW - outShadowMean * outShadowMean, 0.0)) : 0.0;
}

float PTBlendShadowHitDist(float rawHit, float histHit, float weight, float blendedVis)
{
    if (rawHit >= 0.0 && histHit >= 0.0)
    {
        float ema = lerp(rawHit, histHit, min(weight, 0.85));
        // Bias toward the closer blocker so a crisp near shadow inside a soft distant penumbra
        // keeps a tight penumbra radius instead of adopting the far blocker distance.
        return lerp(min(rawHit, histHit), ema, 0.35);
    }
    if (rawHit >= 0.0)
        return rawHit;
    if (histHit >= 0.0 && blendedVis < 0.995)
        return histHit;
    return -1.0;
}

// ---- Kernel 2: TemporalAccumulate (NRD Demodulated + Specular Virtual Parallax + Separated Sun Shadow) ----

void GRRPTemporalAccumulatePathPixel(uint2 id)
{
    if (any(id >= (uint2)_GRRPScreenSize.xy))
        return;

    bool separateSun = GRRPPtSunShadowActive();
    float4 guide = _GRRPPtGuideCurr.Load(int3(id, 0));
    if (guide.w <= 0.0)
    {
        _GRRPPtDiffOut[id] = 0.0;
        _GRRPPtSpecOut[id] = 0.0;
        _GRRPPtMomentsOut[id] = 0.0;
        if (separateSun)
            _GRRPPtShadowOut[id] = float2(1.0, -1.0);
        return;
    }

    float4 rawDiffSample = _GRRPPtDiffIn.Load(int3(id, 0));
    float4 rawSpecSample = _GRRPPtSpecIn.Load(int3(id, 0));
    float2 rawShadow = separateSun ? _GRRPPtShadowIn.Load(int3(id, 0)) : float2(1.0, -1.0);
    rawShadow.x = saturate(rawShadow.x);
    float3 rawDiff = PTSanitize(rawDiffSample.rgb);
    float3 rawSpec = PTSanitize(rawSpecSample.rgb);
    float rawHitDist = rawSpecSample.a;

    float3 relPos = guide.xyz;
    float3 n = PTUnpackGuideNormal(guide.w);
    float roughness = PTUnpackGuideRoughness(guide.w);
    bool foliage = PTUnpackGuideFoliage(guide.w);

    bool historyValid = _GRRPPtTemporalFlags.x != 0u;
    bool useTemporal = _GRRPPtTemporalFlags.y != 0u;
    bool stationaryStatic = _GRRPPtTemporalFlags.z != 0u;

    float diffMaxWeight = saturate(_GRRPPtTemporal.z);
    float specMaxWeight = saturate(_GRRPPtTemporal.w);
    float shadowMaxWeight = saturate(_GRRPPtShadowParams.y);
    float temporalClamp = saturate(_GRRPPtTemporalParams.x);
    float disoccSens = max(_GRRPPtTemporalParams.y, 0.1);
    float foliageRelax = max(_GRRPPtTemporalParams.z, 1.0);
    float maxStaticSamples = max(_GRRPPtTemporalParams.w, 1.0);
    bool suppressFireflies = _GRRPPtVoxelJitterDelta.w > 0.5;

    float dist = length(relPos);
    float footprint = dist * _GRRPPixelFootprint.x + _GRRPPixelFootprint.y;
    float baseTol = max(footprint * 2.5, 0.015) / disoccSens;

    // Pre-accumulation neighborhood stats (geometry-aware firefly suppression & spatial variance).
    float3 curDiff, curSpec, diffMean, diffStd, specMean, specStd;
    float spatialDiffVar, shadowMean, shadowStd;
    PTComputeNeighborhoodStats(
        (int2)id, relPos, n, foliage, baseTol, rawDiff, rawSpec, rawShadow.x,
        suppressFireflies && !stationaryStatic, separateSun,
        curDiff, curSpec, diffMean, diffStd, specMean, specStd, spatialDiffVar, shadowMean, shadowStd);

    float curDiffLum = PTLuminance(curDiff);

    if (!historyValid)
    {
        _GRRPPtDiffOut[id] = float4(curDiff, spatialDiffVar);
        _GRRPPtSpecOut[id] = float4(curSpec, rawHitDist);
        _GRRPPtMomentsOut[id] = float4(curDiffLum, curDiffLum * curDiffLum, 1.0, 1.0);
        if (separateSun)
            _GRRPPtShadowOut[id] = rawShadow;
        return;
    }

    // Static-only accumulation (real-time temporal disabled).
    if (!useTemporal)
    {
        if (!stationaryStatic)
        {
            _GRRPPtDiffOut[id] = float4(curDiff, spatialDiffVar);
            _GRRPPtSpecOut[id] = float4(curSpec, rawHitDist);
            _GRRPPtMomentsOut[id] = float4(curDiffLum, curDiffLum * curDiffLum, 1.0, 1.0);
            if (separateSun)
                _GRRPPtShadowOut[id] = rawShadow;
            return;
        }
        float4 prevDiff = _GRRPPtDiffPrev.Load(int3(id, 0));
        float4 prevSpec = _GRRPPtSpecPrev.Load(int3(id, 0));
        float4 prevM = _GRRPPtMomentsPrev.Load(int3(id, 0));
        float newN = min(max(prevM.z, 0.0) + 1.0, maxStaticSamples);
        float alpha = rcp(newN);
        float3 diffRes = lerp(PTSanitize(prevDiff.rgb), rawDiff, alpha);
        float3 specRes = lerp(PTSanitize(prevSpec.rgb), rawSpec, alpha);
        float hitDist = rawHitDist > 0.0 ? (prevSpec.a > 0.0 ? lerp(prevSpec.a, rawHitDist, alpha) : rawHitDist) : prevSpec.a;
        float m1 = lerp(prevM.x, curDiffLum, alpha);
        float m2 = lerp(prevM.y, curDiffLum * curDiffLum, alpha);
        float outVar = newN < 4.0 ? lerp(spatialDiffVar, max(m2 - m1 * m1, 0.0), saturate((newN - 1.0) / 3.0)) : max(m2 - m1 * m1, 0.0);
        _GRRPPtDiffOut[id] = float4(PTSanitize(diffRes), outVar);
        _GRRPPtSpecOut[id] = float4(PTSanitize(specRes), hitDist);
        _GRRPPtMomentsOut[id] = float4(m1, m2, newN, newN);
        if (separateSun)
        {
            float2 prevSh = _GRRPPtShadowPrev.Load(int3(id, 0));
            float shVis = saturate(lerp(saturate(prevSh.x), rawShadow.x, alpha));
            float shHit = PTBlendShadowHitDist(rawShadow.y, prevSh.y, 1.0 - alpha, shVis);
            _GRRPPtShadowOut[id] = float2(shVis, shHit);
        }
        return;
    }

    // Synchronize camera + voxel foliage subpixel jitter deltas.
    float2 velocity = _GRRPVelocity.Load(int3(id, 0));
    float2 jitterDelta = _GRRPPtTemporal.xy;
    float surfaceMarker = GRRPPtUseGBufferPrimary() ? _GRRPGBuffer1.Load(int3(id, 0)).a : 1.0;
    if (any(_GRRPPtVoxelJitterDelta.xy != 0.0) && abs(surfaceMarker - GRRP_VOXEL_GBUFFER_MARKER) < 0.1)
        jitterDelta += _GRRPPtVoxelJitterDelta.xy;

    float3 expectedRelPos = relPos + _GRRPPtCameraDelta.xyz;
    float3 camFwd = -UNITY_MATRIX_V[2].xyz;
    float grazingBoost = PTGrazingBoost(n, relPos);

    // Detect dynamic world-space motion (swaying grass, animated meshes) vs rigid camera movement.
    float4 currClip = mul(_GRRPRelativeNonJitteredViewProj, float4(relPos, 1.0));
    float4 prevStaticClip = mul(_GRRPRelativePrevViewProj, float4(expectedRelPos, 1.0));
    float2 staticVel = min(currClip.w, prevStaticClip.w) > 1e-5 ? GRRPComputeVelocity(currClip, prevStaticClip) : velocity;
    float dynamicPixels = length((velocity - staticVel) * _GRRPScreenSize.xy);
    bool dynamicMotion = dynamicPixels > 0.35 || (!foliage && GRRPPtUseGBufferPrimary() && surfaceMarker <= 0.1);

    bool pixelStatic = stationaryStatic && dot(velocity, velocity) < 1e-10 && !dynamicMotion;

    // Zero-blur exact pixel accumulation when stationary and unjittered.
    if (pixelStatic && dot(jitterDelta, jitterDelta) < 1e-12)
    {
        float4 oldGuide = _GRRPPtGuidePrev.Load(int3(id, 0));
        if (PTEvalTemporalGeometry(n, expectedRelPos, oldGuide, baseTol, grazingBoost, foliage, foliageRelax, false, camFwd) > 0.0)
        {
            float4 prevM = _GRRPPtMomentsPrev.Load(int3(id, 0));
            if (prevM.z > 0.0)
            {
                float4 prevDiff = _GRRPPtDiffPrev.Load(int3(id, 0));
                float4 prevSpec = _GRRPPtSpecPrev.Load(int3(id, 0));
                float newN = min(prevM.z + 1.0, maxStaticSamples);
                float alpha = rcp(newN);
                float3 diffRes = lerp(PTSanitize(prevDiff.rgb), rawDiff, alpha);
                float3 specRes = lerp(PTSanitize(prevSpec.rgb), rawSpec, alpha);
                float hitDist = rawHitDist > 0.0 ? (prevSpec.a > 0.0 ? lerp(prevSpec.a, rawHitDist, alpha) : rawHitDist) : prevSpec.a;
                float m1 = lerp(prevM.x, curDiffLum, alpha);
                float m2 = lerp(prevM.y, curDiffLum * curDiffLum, alpha);
                float outVar = newN < 4.0 ? lerp(spatialDiffVar, max(m2 - m1 * m1, 0.0), saturate((newN - 1.0) / 3.0)) : max(m2 - m1 * m1, 0.0);
                _GRRPPtDiffOut[id] = float4(PTSanitize(diffRes), outVar);
                _GRRPPtSpecOut[id] = float4(PTSanitize(specRes), hitDist);
                _GRRPPtMomentsOut[id] = float4(m1, m2, newN, newN);
                if (separateSun)
                {
                    float2 prevSh = _GRRPPtShadowPrev.Load(int3(id, 0));
                    float shVis = saturate(lerp(saturate(prevSh.x), rawShadow.x, alpha));
                    float shHit = PTBlendShadowHitDist(rawShadow.y, prevSh.y, 1.0 - alpha, shVis);
                    _GRRPPtShadowOut[id] = float2(shVis, shHit);
                }
                return;
            }
        }
        _GRRPPtDiffOut[id] = float4(curDiff, spatialDiffVar);
        _GRRPPtSpecOut[id] = float4(curSpec, rawHitDist);
        _GRRPPtMomentsOut[id] = float4(curDiffLum, curDiffLum * curDiffLum, 1.0, 1.0);
        if (separateSun)
            _GRRPPtShadowOut[id] = rawShadow;
        return;
    }

    // Surface motion reprojection: 2x2 bilinear first, then 3x3 fallback for thin geometry / grass blades.
    float2 prevUV = GRRPReprojectScreenPixel(id, velocity, jitterDelta);
    float3 histDiff, histSpec;
    float histHitDist;
    float4 histMoments;
    float2 histShadow;
    bool usedFallback = false;

    float wSum = PTGatherHistoryBilinear(
        prevUV, n, roughness, expectedRelPos, baseTol, grazingBoost, foliage, foliageRelax, dynamicMotion, camFwd, false, separateSun,
        histDiff, histSpec, histHitDist, histMoments, histShadow);

    if (wSum <= 1e-4)
    {
        wSum = PTGatherHistoryFallback3x3(
            prevUV, n, roughness, expectedRelPos, baseTol, grazingBoost, foliage, foliageRelax, dynamicMotion, camFwd, separateSun,
            histDiff, histSpec, histHitDist, histMoments, histShadow);
        usedFallback = wSum > 1e-4;
    }

    if (wSum <= 1e-4)
    {
        _GRRPPtDiffOut[id] = float4(curDiff, spatialDiffVar);
        _GRRPPtSpecOut[id] = float4(curSpec, rawHitDist);
        _GRRPPtMomentsOut[id] = float4(curDiffLum, curDiffLum * curDiffLum, 1.0, 1.0);
        if (separateSun)
            _GRRPPtShadowOut[id] = rawShadow;
        return;
    }

    float prevDiffN = usedFallback ? min(histMoments.z, 8.0) : histMoments.z;
    float prevSpecN = usedFallback ? min(histMoments.w, 6.0) : histMoments.w;

    // NRD ReBLUR specular virtual-hit-distance parallax reprojection for glossy/smooth surfaces.
    float effectiveHitDist = rawHitDist > 0.0 ? rawHitDist : (histHitDist > 0.0 ? histHitDist : 0.0);
    if (!foliage && !dynamicMotion && roughness < 0.55 && effectiveHitDist > 0.02)
    {
        float3 rayDir = PTSafeNormalize(relPos, -camFwd);
        float3 virtRelPos = relPos + rayDir * effectiveHitDist;
        float4 virtCurrClip = mul(_GRRPRelativeNonJitteredViewProj, float4(virtRelPos, 1.0));
        float4 virtPrevClip = mul(_GRRPRelativePrevViewProj, float4(virtRelPos + _GRRPPtCameraDelta.xyz, 1.0));
        if (min(virtCurrClip.w, virtPrevClip.w) > 1e-5)
        {
            float2 virtVel = GRRPComputeVelocity(virtCurrClip, virtPrevClip);
            float2 specVirtUV = GRRPReprojectScreenPixel(id, virtVel, jitterDelta);
            float3 virtDiffUnused, virtSpec;
            float virtHitDist;
            float4 virtMoments;
            float2 virtShadowUnused;
            float virtW = PTGatherHistoryBilinear(
                specVirtUV, n, roughness, expectedRelPos, baseTol * 2.5, grazingBoost, false, 1.0, false, camFwd, true, false,
                virtDiffUnused, virtSpec, virtHitDist, virtMoments, virtShadowUnused);
            if (virtW > 1e-4)
            {
                float parallaxBlend = saturate(1.0 - roughness / 0.55);
                parallaxBlend *= parallaxBlend;
                histSpec = lerp(histSpec, virtSpec, parallaxBlend);
                prevSpecN = lerp(prevSpecN, virtMoments.w, parallaxBlend);
                if (virtHitDist > 0.0)
                    histHitDist = histHitDist > 0.0 ? lerp(histHitDist, virtHitDist, parallaxBlend) : virtHitDist;
            }
        }
    }

    // Soft variance-guided neighborhood clamping during motion (NRD-style responsive anti-ghosting).
    if (!pixelStatic && temporalClamp > 0.0)
    {
        float diffGamma = lerp(2.2, 4.5, saturate(prevDiffN / 12.0));
        float3 diffExtent = max(diffStd * diffGamma, diffMean * 0.25 + 0.03);
        float3 clampedDiff = clamp(histDiff, max(diffMean - diffExtent, 0.0), diffMean + diffExtent);
        histDiff = lerp(histDiff, clampedDiff, temporalClamp);

        float specGamma = lerp(1.8, 3.8, saturate(prevSpecN / 10.0));
        float3 specExtent = max(specStd * specGamma, specMean * 0.30 + 0.04);
        float3 clampedSpec = clamp(histSpec, max(specMean - specExtent, 0.0), specMean + specExtent);
        histSpec = lerp(histSpec, clampedSpec, saturate(temporalClamp * 1.15));

        if (separateSun)
        {
            float shGamma = lerp(1.6, 3.0, saturate(prevDiffN / 10.0));
            float shExtent = max(shadowStd * shGamma, 0.06);
            float clampedSh = clamp(histShadow.x, saturate(shadowMean - shExtent), saturate(shadowMean + shExtent));
            histShadow.x = lerp(histShadow.x, clampedSh, saturate(temporalClamp * 1.25));
        }
    }

    float newDiffN, diffWeight;
    float newSpecN, specWeight;
    float shadowWeight;
    if (pixelStatic)
    {
        newDiffN = min(prevDiffN + 1.0, maxStaticSamples);
        diffWeight = (newDiffN - 1.0) / max(newDiffN, 1.0);
        newSpecN = min(prevSpecN + 1.0, maxStaticSamples);
        specWeight = (newSpecN - 1.0) / max(newSpecN, 1.0);
        shadowWeight = diffWeight;
    }
    else
    {
        float maxDiffMovingN = rcp(max(1.0 - diffMaxWeight, 1e-4));
        newDiffN = min(prevDiffN + 1.0, maxDiffMovingN);
        diffWeight = min(diffMaxWeight, (newDiffN - 1.0) / max(newDiffN, 1.0));

        float maxSpecMovingN = rcp(max(1.0 - specMaxWeight, 1e-4));
        newSpecN = min(prevSpecN + 1.0, maxSpecMovingN);
        specWeight = min(specMaxWeight, (newSpecN - 1.0) / max(newSpecN, 1.0));

        float maxShadowMovingN = rcp(max(1.0 - shadowMaxWeight, 1e-4));
        float newShadowN = min(prevDiffN + 1.0, maxShadowMovingN);
        shadowWeight = min(shadowMaxWeight, (newShadowN - 1.0) / max(newShadowN, 1.0));
    }

    float3 diffResult = lerp(curDiff, histDiff, saturate(diffWeight));
    float3 specResult = lerp(curSpec, histSpec, saturate(specWeight));

    float filteredHitDist = rawHitDist;
    if (rawHitDist > 0.0 && histHitDist > 0.0)
        filteredHitDist = lerp(rawHitDist, histHitDist, min(specWeight, 0.875));
    else if (rawHitDist <= 0.0 && histHitDist > 0.0)
        filteredHitDist = histHitDist;

    float mWeight = min(diffWeight, 0.9);
    float m1 = lerp(curDiffLum, histMoments.x, mWeight);
    float m2 = lerp(curDiffLum * curDiffLum, histMoments.y, mWeight);
    float temporalVar = max(m2 - m1 * m1, 0.0);
    float outVar = newDiffN < 4.0
        ? lerp(spatialDiffVar, temporalVar, saturate((newDiffN - 1.0) / 3.0))
        : temporalVar;

    _GRRPPtDiffOut[id] = float4(PTSanitize(diffResult), outVar);
    _GRRPPtSpecOut[id] = float4(PTSanitize(specResult), filteredHitDist);
    _GRRPPtMomentsOut[id] = float4(m1, m2, newDiffN, newSpecN);
    if (separateSun)
    {
        float shVis = saturate(lerp(rawShadow.x, saturate(histShadow.x), saturate(shadowWeight)));
        float shHit = PTBlendShadowHitDist(rawShadow.y, histShadow.y, saturate(shadowWeight), shVis);
        _GRRPPtShadowOut[id] = float2(shVis, shHit);
    }
}

// Independent normal + shadow-visibility ("color") edge-stopping for separated direct sun shadows.
// Keeps crisp contact shadows sharp inside wider distant penumbras without coupling to GI normal sigma.
float PTShadowEdgeWeight(
    float3 centerN,
    float3 tapN,
    bool foliage,
    float centerVis,
    float tapVis,
    float sigmaNormal,
    float sigmaColor)
{
    float wN = 1.0;
    if (sigmaNormal > 1e-4)
    {
        float ndot = foliage ? abs(dot(centerN, tapN)) : saturate(dot(centerN, tapN));
        float power = foliage ? (sigmaNormal * 0.125) : sigmaNormal;
        wN = pow(max(ndot, 1e-6), power);
    }
    float wC = 1.0;
    if (sigmaColor > 1e-4)
    {
        float dVis = tapVis - centerVis;
        wC = exp(-(dVis * dVis) * sigmaColor);
    }
    return wN * wC;
}

// ---- Kernel 3: HistoryFix (NRD Sparse Disocclusion Pre-Filter) ----

void GRRPHistoryFixPathPixel(uint2 id)
{
    if (any(id >= (uint2)_GRRPScreenSize.xy))
        return;

    bool separateSun = GRRPPtSunShadowActive();
    float4 centerDiff = _GRRPPtDiffIn.Load(int3(id, 0));
    float4 centerSpec = _GRRPPtSpecIn.Load(int3(id, 0));
    float2 centerShadow = separateSun ? _GRRPPtShadowIn.Load(int3(id, 0)) : float2(1.0, -1.0);
    float4 centerGuide = _GRRPPtGuideCurr.Load(int3(id, 0));
    if (centerGuide.w <= 0.0)
    {
        _GRRPPtDiffOut[id] = centerDiff;
        _GRRPPtSpecOut[id] = centerSpec;
        if (separateSun)
            _GRRPPtShadowOut[id] = centerShadow;
        return;
    }

    float4 moments = _GRRPPtMomentsIn.Load(int3(id, 0));
    float fixFrames = max(_GRRPPtVoxelJitterDelta.z, 1.0);
    if (moments.z >= fixFrames && moments.w >= fixFrames)
    {
        _GRRPPtDiffOut[id] = centerDiff;
        _GRRPPtSpecOut[id] = centerSpec;
        if (separateSun)
            _GRRPPtShadowOut[id] = centerShadow;
        return;
    }

    float needDiff = saturate(1.0 - max(moments.z - 1.0, 0.0) / max(fixFrames, 1.0));
    float needSpec = saturate(1.0 - max(moments.w - 1.0, 0.0) / max(fixFrames, 1.0));

    float3 centerPos = centerGuide.xyz;
    float3 centerN = PTUnpackGuideNormal(centerGuide.w);
    float centerRough = PTUnpackGuideRoughness(centerGuide.w);
    bool centerFoliage = PTUnpackGuideFoliage(centerGuide.w);

    float dist = length(centerPos);
    float footprint = dist * _GRRPPixelFootprint.x + _GRRPPixelFootprint.y;
    float grazingBoost = PTGrazingBoost(centerN, centerPos);
    float foliageRelax = max(_GRRPPtTemporalParams.z, 1.0);
    float3 camFwd = -UNITY_MATRIX_V[2].xyz;
    float sunTanHalfAngle = max(_GRRPPtShadowParams.x, 0.0);
    float penumbraScale = max(_GRRPPtShadowParams.z, 0.05);
    float shadowSigmaNormal = max(_GRRPPtShadowFilterParams.x, 0.0);
    float shadowSigmaColor = max(_GRRPPtShadowFilterParams.y, 0.0);
    float giFixNormalPower = clamp(_GRRPPtShadowFilterParams.z * 0.25, 4.0, 64.0);
    float shFixColorScale = shadowSigmaColor * saturate((moments.z - 1.0) / max(fixFrames, 1.0));
    float centerShadowVis = saturate(centerShadow.x);

    int step = max(2, (int)round(lerp(2.0, 4.0, max(needDiff, needSpec))));
    float planeTol = max(footprint * (float)step * 2.0, 0.025) * grazingBoost;
    int2 limit = (int2)_GRRPScreenSize.xy - 1;

    float3 diffSum = PTSanitize(centerDiff.rgb);
    float diffVarSum = max(centerDiff.a, 0.0);
    float diffWSum = 1.0;

    float3 specSum = PTSanitize(centerSpec.rgb);
    float specWSum = 1.0;

    float shVisSum = centerShadowVis;
    float shWSum = 1.0;
    float shHitSum = centerShadow.y >= 0.0 ? centerShadow.y : 0.0;
    float shHitWSum = centerShadow.y >= 0.0 ? 1.0 : 0.0;

    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            if (x == 0 && y == 0)
                continue;

            int2 p = (int2)id + int2(x, y) * step;
            if (any(p < 0) || any(p > limit))
                continue;

            float4 tapGuide = _GRRPPtGuideCurr.Load(int3(p, 0));
            if (tapGuide.w <= 0.0)
                continue;
            bool tapFoliage = PTUnpackGuideFoliage(tapGuide.w);
            if (tapFoliage != centerFoliage)
                continue;

            float3 tapN = PTUnpackGuideNormal(tapGuide.w);
            float3 dPos = tapGuide.xyz - centerPos;
            float wDepth = 0.0;
            float wNormal = 0.0;
            if (centerFoliage)
            {
                float eyeErr = abs(dot(camFwd, dPos));
                float maxEye = max(footprint * (float)step * foliageRelax * 2.5, 0.08);
                if (eyeErr < maxEye)
                {
                    wDepth = saturate(1.0 - eyeErr / maxEye);
                    wNormal = lerp(0.55, 1.0, abs(dot(centerN, tapN)));
                }
            }
            else
            {
                float planeErr = abs(dot(centerN, dPos));
                if (planeErr < planeTol)
                {
                    wDepth = saturate(1.0 - planeErr / planeTol);
                    wNormal = pow(max(saturate(dot(centerN, tapN)), 1e-6), giFixNormalPower);
                }
            }

            if (wDepth <= 1e-4)
                continue;

            float wGeom = wDepth * wNormal;
            float kw = (x == 0 || y == 0) ? 0.5 : 0.25;
            float4 tapMoments = _GRRPPtMomentsIn.Load(int3(p, 0));
            float maturity = 1.0 + min(tapMoments.z, fixFrames) * 0.35;

            if (needDiff > 0.0)
            {
                if (wGeom > 1e-4)
                {
                    float4 tapDiff = _GRRPPtDiffIn.Load(int3(p, 0));
                    float wd = kw * wGeom * maturity;
                    diffSum += PTSanitize(tapDiff.rgb) * wd;
                    diffVarSum += max(tapDiff.a, 0.0) * wd;
                    diffWSum += wd;
                }

                if (separateSun && sunTanHalfAngle > 1e-5)
                {
                    float2 tapSh = _GRRPPtShadowIn.Load(int3(p, 0));
                    float tapShVis = saturate(tapSh.x);
                    float effHit = (centerShadow.y >= 0.0 && tapSh.y >= 0.0)
                        ? min(centerShadow.y, tapSh.y)
                        : max(centerShadow.y, tapSh.y);
                    float penumbraPx = effHit >= 0.0 ? (effHit * sunTanHalfAngle * penumbraScale / max(footprint, 1e-4)) : 0.0;
                    float distPx = length(float2(x, y)) * (float)step;
                    float wPen = penumbraPx > 0.1 ? exp(-0.5 * (distPx * distPx) / max(penumbraPx * penumbraPx, 0.25)) : 0.0;
                    float wShEdge = PTShadowEdgeWeight(centerN, tapN, centerFoliage, centerShadowVis, tapShVis, shadowSigmaNormal, shFixColorScale);
                    float wsh = kw * wDepth * wShEdge * wPen * maturity;
                    if (wsh > 1e-4)
                    {
                        shVisSum += tapShVis * wsh;
                        shWSum += wsh;
                        if (tapSh.y >= 0.0)
                        {
                            shHitSum += tapSh.y * wsh;
                            shHitWSum += wsh;
                        }
                    }
                }
            }

            if (needSpec > 0.0 && centerRough > 0.04 && wGeom > 1e-4)
            {
                float tapRough = PTUnpackGuideRoughness(tapGuide.w);
                float wRough = exp(-abs(tapRough - centerRough) / max(0.08 + centerRough * 0.2, 0.08));
                float ws = kw * wGeom * wRough * (1.0 + min(tapMoments.w, fixFrames) * 0.25);
                if (ws > 1e-4)
                {
                    float4 tapSpec = _GRRPPtSpecIn.Load(int3(p, 0));
                    specSum += PTSanitize(tapSpec.rgb) * ws;
                    specWSum += ws;
                }
            }
        }
    }

    float3 outDiff = lerp(PTSanitize(centerDiff.rgb), diffSum / diffWSum, needDiff * 0.85);
    float outVar = lerp(max(centerDiff.a, 0.0), diffVarSum / diffWSum, needDiff * 0.5);
    float3 outSpec = centerRough > 0.04
        ? lerp(PTSanitize(centerSpec.rgb), specSum / specWSum, needSpec * 0.75 * saturate((centerRough - 0.04) / 0.2))
        : PTSanitize(centerSpec.rgb);

    _GRRPPtDiffOut[id] = float4(PTSanitize(outDiff), outVar);
    _GRRPPtSpecOut[id] = float4(PTSanitize(outSpec), centerSpec.a);
    if (separateSun)
    {
        float outShVis = saturate(lerp(saturate(centerShadow.x), shVisSum / shWSum, needDiff * 0.8));
        float outShHit = shHitWSum > 1e-4 ? (shHitSum / shHitWSum) : centerShadow.y;
        _GRRPPtShadowOut[id] = float2(outShVis, outShHit);
    }
}

// ---- Kernel 4: AtrousFilter (Multi-Iteration GI + Piggybacked SIGMA Direct Shadow) ----

float PTFilterCenterVariance(int2 id)
{
    int2 limit = (int2)_GRRPScreenSize.xy - 1;
    static const float kGauss[3] = { 0.25, 0.5, 0.25 };
    float varSum = 0.0;
    float wSum = 0.0;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 p = clamp(id + int2(x, y), 0, limit);
            float w = kGauss[x + 1] * kGauss[y + 1];
            varSum += max(_GRRPPtDiffIn.Load(int3(p, 0)).a, 0.0) * w;
            wSum += w;
        }
    }
    return varSum / max(wSum, 1e-5);
}

void GRRPAtrousFilterPathPixel(uint2 id)
{
    if (any(id >= (uint2)_GRRPScreenSize.xy))
        return;

    bool filterShadow = GRRPPtSunShadowActive() && (_GRRPPtAtrousParams1.w > 0.5);
    float4 centerDiff = _GRRPPtDiffIn.Load(int3(id, 0));
    float4 centerSpec = _GRRPPtSpecIn.Load(int3(id, 0));
    float2 centerShadow = filterShadow ? _GRRPPtShadowIn.Load(int3(id, 0)) : float2(1.0, -1.0);
    float4 centerGuide = _GRRPPtGuideCurr.Load(int3(id, 0));
    if (centerGuide.w <= 0.0)
    {
        _GRRPPtDiffOut[id] = centerDiff;
        _GRRPPtSpecOut[id] = centerSpec;
        if (filterShadow)
            _GRRPPtShadowOut[id] = centerShadow;
        return;
    }

    // Load temporal history length once for both static convergence tapering and fresh-sample
    // GI/specular sigma relaxation on newly disoccluded pixels.
    bool useTemporal = _GRRPPtTemporalFlags.y != 0u;
    bool stationaryStatic = _GRRPPtTemporalFlags.z != 0u;
    bool hasAccum = useTemporal || stationaryStatic;
    float4 moments = hasAccum ? _GRRPPtMomentsIn.Load(int3(id, 0)) : float4(0.0, 0.0, 1.0, 1.0);

    float staticTaper = 1.0;
    if (stationaryStatic)
    {
        float convStart = max(_GRRPPtCameraDelta.w, 8.0);
        staticTaper = saturate(1.0 - max(moments.z - convStart, 0.0) / max(convStart * 2.0, 16.0));
        if (staticTaper <= 0.001)
        {
            _GRRPPtDiffOut[id] = centerDiff;
            _GRRPPtSpecOut[id] = centerSpec;
            if (filterShadow)
                _GRRPPtShadowOut[id] = centerShadow;
            return;
        }
    }

    // Freshness in [0, 1] over the first historyFixFrames frames (1.0 on frame 1, tapering to 0.0
    // once converged). Relaxes GI and specular spatial sigmas to suppress noise on new samples
    // without softening converged pixels or crisp direct sun shadows.
    float freshWindow = max(_GRRPPtVoxelJitterDelta.z, 1.0);
    float freshDiff = hasAccum ? saturate(1.0 - max(moments.z - 1.0, 0.0) / freshWindow) : 0.0;
    float freshSpec = hasAccum ? saturate(1.0 - max(moments.w - 1.0, 0.0) / freshWindow) : 0.0;
    float freshMax = max(freshDiff, freshSpec);

    float3 centerPos = centerGuide.xyz;
    float3 centerN = PTUnpackGuideNormal(centerGuide.w);
    float centerRough = PTUnpackGuideRoughness(centerGuide.w);
    bool centerFoliage = PTUnpackGuideFoliage(centerGuide.w);

    float viewDist = length(centerPos);
    float footprint = viewDist * _GRRPPixelFootprint.x + _GRRPPixelFootprint.y;
    float grazingBoost = PTGrazingBoost(centerN, centerPos);
    float3 camFwd = -UNITY_MATRIX_V[2].xyz;

    int step = max(1, (int)round(_GRRPPtAtrousParams0.x));
    float sigmaLum = max(_GRRPPtAtrousParams0.y, 0.05);
    float sigmaNormal = max(_GRRPPtAtrousParams0.z, 1.0);
    float sigmaDepth = max(_GRRPPtAtrousParams0.w, 0.05);
    float specStrength = saturate(_GRRPPtAtrousParams1.x);
    float foliageRelax = max(_GRRPPtAtrousParams1.y, 1.0);
    float sunTanHalfAngle = max(_GRRPPtShadowParams.x, 0.0);
    float penumbraScale = max(_GRRPPtShadowParams.z, 0.05);
    float shadowSigmaNormal = max(_GRRPPtShadowFilterParams.x, 0.0);
    float shadowSigmaColor = max(_GRRPPtShadowFilterParams.y, 0.0);
    float centerShadowVis = saturate(centerShadow.x);

    // Named fresh-sample spatial relaxation constants for newly disoccluded pixels.
    static const float kFreshDiffNormalScale = 0.25;
    static const float kFreshSpecNormalScale = 0.35;
    static const float kFreshDiffNormalMin = 2.0;
    static const float kFreshSpecNormalMin = 4.0;
    static const float kFreshLumSigmaBoost = 3.5;
    static const float kDiffLumBaseFloor = 0.04;
    static const float kDiffLumFreshFloor = 0.25;
    static const float kSpecLumBaseFloor = 0.08;
    static const float kSpecLumFreshFloor = 0.35;
    static const float kFreshSpecRoughBoost = 2.0;
    static const float kFreshSpecLobeFloorMax = 0.65;
    static const float kFreshGIPlaneRelax = 1.85;
    static const float kFreshGIFoliageRelax = 1.5;

    float diffSigmaNormal = max(sigmaNormal * lerp(1.0, kFreshDiffNormalScale, freshDiff), kFreshDiffNormalMin);
    float specSigmaNormal = max(sigmaNormal * lerp(1.0, kFreshSpecNormalScale, freshSpec), kFreshSpecNormalMin);
    float diffSigmaLum = sigmaLum * lerp(1.0, kFreshLumSigmaBoost, freshDiff);
    float specSigmaLum = sigmaLum * lerp(1.0, kFreshLumSigmaBoost, freshSpec);

    float filteredVar = PTFilterCenterVariance((int2)id);
    float diffLumDenom = diffSigmaLum * sqrt(max(filteredVar, 1e-4)) + lerp(kDiffLumBaseFloor, kDiffLumFreshFloor, freshDiff);
    float centerDiffLum = PTLuminance(PTSanitize(centerDiff.rgb));
    float centerSpecLum = PTLuminance(PTSanitize(centerSpec.rgb));
    float specLumDenom = specSigmaLum * (0.35 + centerSpecLum * 0.65) + lerp(kSpecLumBaseFloor, kSpecLumFreshFloor, freshSpec);
    float specRoughDenom = (0.06 + centerRough * 0.18) * lerp(1.0, kFreshSpecRoughBoost, freshSpec);

    // NRD-style roughness & hit-distance specular lobe scaling: keeps mirrors & contact reflections crisp
    // while allowing fresh disoccluded glossy samples to pool noise cleanly for a few frames.
    float hitDist = centerSpec.a > 0.0 ? centerSpec.a : viewDist;
    float roughSpread = saturate((centerRough - 0.03) / 0.35);
    roughSpread = roughSpread * (2.0 - roughSpread);
    float hitShare = hitDist / max(hitDist + viewDist, 1e-3);
    float lobeScale = saturate(roughSpread * lerp(0.25, 1.0, hitShare));
    float freshLobeFloor = freshSpec * saturate((centerRough - 0.03) / 0.12) * kFreshSpecLobeFloorMax;
    float effLobeScale = max(lobeScale, freshLobeFloor);
    float stepAtten = exp2(-max((float)step - 1.0, 0.0) * (1.0 - centerRough) * 0.25);
    float effStepAtten = lerp(stepAtten, sqrt(stepAtten), freshSpec);
    float specPassScale = specStrength * effLobeScale * effStepAtten * staticTaper;

    float planeTol = max(footprint * (float)step * sigmaDepth, 0.01) * grazingBoost;
    float giPlaneTol = planeTol * lerp(1.0, kFreshGIPlaneRelax, freshMax);
    float foliageEyeTol = max(footprint * (float)step * sigmaDepth * foliageRelax * 1.75, 0.04);
    float foliageLatTol = foliageEyeTol * 2.5;
    float giFoliageEyeTol = foliageEyeTol * lerp(1.0, kFreshGIFoliageRelax, freshMax);
    float giFoliageLatTol = giFoliageEyeTol * 2.5;

    static const float kAtrous[3] = { 0.25, 0.5, 0.25 };
    int2 limit = (int2)_GRRPScreenSize.xy - 1;

    float centerKw = kAtrous[1] * kAtrous[1];
    float3 diffSum = PTSanitize(centerDiff.rgb) * centerKw;
    float diffVarSum = max(centerDiff.a, 0.0) * (centerKw * centerKw);
    float diffWSum = centerKw;

    float3 specSum = PTSanitize(centerSpec.rgb) * centerKw;
    float specWSum = centerKw;

    float shVisSum = centerShadowVis * centerKw;
    float shWSum = centerKw;
    float shHitSum = centerShadow.y >= 0.0 ? (centerShadow.y * centerKw) : 0.0;
    float shHitWSum = centerShadow.y >= 0.0 ? centerKw : 0.0;

    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            if (x == 0 && y == 0)
                continue;

            int2 p = (int2)id + int2(x, y) * step;
            if (any(p < 0) || any(p > limit))
                continue;

            float4 tapGuide = _GRRPPtGuideCurr.Load(int3(p, 0));
            if (tapGuide.w <= 0.0)
                continue;
            bool tapFoliage = PTUnpackGuideFoliage(tapGuide.w);
            if (tapFoliage != centerFoliage)
                continue;

            float3 tapN = PTUnpackGuideNormal(tapGuide.w);
            float3 dPos = tapGuide.xyz - centerPos;

            float wDepthGI;
            float wDepthShadow;
            float wNormalDiff;
            float wNormalSpec;
            if (centerFoliage)
            {
                float eyeErr = abs(dot(camFwd, dPos));
                float latErr = length(dPos);
                if (eyeErr >= giFoliageEyeTol || latErr >= giFoliageLatTol)
                    continue;
                wDepthGI = exp(-eyeErr / max(giFoliageEyeTol * 0.5, 1e-4) - latErr / max(giFoliageLatTol, 1e-4));
                wDepthShadow = (eyeErr < foliageEyeTol && latErr < foliageLatTol)
                    ? exp(-eyeErr / max(foliageEyeTol * 0.5, 1e-4) - latErr / max(foliageLatTol, 1e-4))
                    : 0.0;
                float nFol = abs(dot(centerN, tapN));
                wNormalDiff = lerp(lerp(0.6, 0.85, freshDiff), 1.0, nFol);
                wNormalSpec = lerp(lerp(0.6, 0.80, freshSpec), 1.0, nFol);
            }
            else
            {
                float planeErr = max(abs(dot(centerN, dPos)), abs(dot(tapN, dPos)));
                if (planeErr >= giPlaneTol * 3.0)
                    continue;
                wDepthGI = exp(-planeErr / max(giPlaneTol, 1e-4));
                wDepthShadow = (planeErr < planeTol * 3.0)
                    ? exp(-planeErr / max(planeTol, 1e-4))
                    : 0.0;
                float ndot = max(saturate(dot(centerN, tapN)), 1e-6);
                wNormalDiff = pow(ndot, diffSigmaNormal);
                wNormalSpec = (abs(specSigmaNormal - diffSigmaNormal) < 1e-3) ? wNormalDiff : pow(ndot, specSigmaNormal);
            }

            if (wDepthGI <= 1e-4 && wDepthShadow <= 1e-4)
                continue;

            float kw = kAtrous[x + 1] * kAtrous[y + 1];
            float wGeomDiff = wDepthGI * wNormalDiff;
            if (wGeomDiff > 1e-4)
            {
                float4 tapDiff = _GRRPPtDiffIn.Load(int3(p, 0));
                float3 tapDiffCol = PTSanitize(tapDiff.rgb);
                float wLumDiff = exp(-abs(PTLuminance(tapDiffCol) - centerDiffLum) / diffLumDenom);
                float wd = kw * wGeomDiff * wLumDiff * staticTaper;
                diffSum += tapDiffCol * wd;
                diffVarSum += max(tapDiff.a, 0.0) * (wd * wd);
                diffWSum += wd;
            }

            float wGeomSpec = wDepthGI * wNormalSpec;
            if (specPassScale > 1e-4 && wGeomSpec > 1e-4)
            {
                float tapRough = PTUnpackGuideRoughness(tapGuide.w);
                float wRough = exp(-abs(tapRough - centerRough) / specRoughDenom);
                float4 tapSpec = _GRRPPtSpecIn.Load(int3(p, 0));
                float3 tapSpecCol = PTSanitize(tapSpec.rgb);
                float wLumSpec = exp(-abs(PTLuminance(tapSpecCol) - centerSpecLum) / specLumDenom);
                float ws = kw * wGeomSpec * wRough * wLumSpec * specPassScale;
                specSum += tapSpecCol * ws;
                specWSum += ws;
            }

            // Piggybacked NRD SIGMA contact-hardening direct sun shadow filter: uses unrelaxed
            // wDepthShadow with independent shadow normal + shadow visibility ("color") edge-stopping
            // so crisp near shadows stay sharp inside wider distant penumbras.
            if (filterShadow && sunTanHalfAngle > 1e-5 && wDepthShadow > 1e-4)
            {
                float2 tapSh = _GRRPPtShadowIn.Load(int3(p, 0));
                float tapShVis = saturate(tapSh.x);
                float effHit = (centerShadow.y >= 0.0 && tapSh.y >= 0.0)
                    ? min(centerShadow.y, tapSh.y)
                    : max(centerShadow.y, tapSh.y);
                float sigmaPx = effHit >= 0.0 ? (effHit * sunTanHalfAngle * penumbraScale / max(footprint, 1e-4)) : 0.0;
                float distPx = length(float2(x, y)) * (float)step;
                float wPen = sigmaPx > 0.05 ? exp(-0.5 * (distPx * distPx) / max(sigmaPx * sigmaPx, 0.12)) : 0.0;
                float wShEdge = PTShadowEdgeWeight(centerN, tapN, centerFoliage, centerShadowVis, tapShVis, shadowSigmaNormal, shadowSigmaColor);
                float wsh = kw * wDepthShadow * wShEdge * wPen * staticTaper;
                if (wsh > 1e-4)
                {
                    shVisSum += tapShVis * wsh;
                    shWSum += wsh;
                    if (tapSh.y >= 0.0)
                    {
                        shHitSum += tapSh.y * wsh;
                        shHitWSum += wsh;
                    }
                }
            }
        }
    }

    float invDiffW = rcp(max(diffWSum, 1e-5));
    float3 outDiff = diffSum * invDiffW;
    float outVar = diffVarSum * (invDiffW * invDiffW);
    float3 outSpec = specSum * rcp(max(specWSum, 1e-5));

    _GRRPPtDiffOut[id] = float4(PTSanitize(outDiff), outVar);
    _GRRPPtSpecOut[id] = float4(PTSanitize(outSpec), centerSpec.a);
    if (filterShadow)
    {
        float outShVis = saturate(shVisSum * rcp(max(shWSum, 1e-5)));
        float outShHit = shHitWSum > 1e-5 ? (shHitSum / shHitWSum) : centerShadow.y;
        _GRRPPtShadowOut[id] = float2(outShVis, outShHit);
    }
}

// ---- Kernel 5: Remodulate (Full-Res Albedo/BRDF + Analytic Sun + Clouds + Fog) ----

void GRRPRemodulatePathPixel(uint2 id)
{
    if (any(id >= (uint2)_GRRPScreenSize.xy))
        return;

    uint debugView = _GRRPPtMisc.y;
    float4 guide = _GRRPPtGuideCurr.Load(int3(id, 0));
    if (guide.w <= 0.0)
    {
        if (debugView != GRRP_PT_DEBUG_NONE)
            _GRRPColor[id] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    float4 diffSample = _GRRPPtDiffIn.Load(int3(id, 0));
    float4 specSample = _GRRPPtSpecIn.Load(int3(id, 0));
    float3 diffIrrad = PTSanitize(diffSample.rgb);
    float3 specDemod = PTSanitize(specSample.rgb);

    if (debugView != GRRP_PT_DEBUG_NONE)
    {
        float3 dbg = 0.0;
        if (debugView == GRRP_PT_DEBUG_DEMOD_DIFFUSE)
        {
            dbg = LinearToSRGB(diffIrrad / (1.0 + max(diffIrrad.r, max(diffIrrad.g, diffIrrad.b))));
        }
        else if (debugView == GRRP_PT_DEBUG_DEMOD_SPECULAR)
        {
            dbg = LinearToSRGB(specDemod / (1.0 + max(specDemod.r, max(specDemod.g, specDemod.b))));
        }
        else if (debugView == GRRP_PT_DEBUG_HISTORY_LENGTH)
        {
            float4 moments = _GRRPPtMomentsIn.Load(int3(id, 0));
            float t = saturate((moments.z - 1.0) / 31.0);
            dbg = float3(saturate(2.0 - t * 2.0), saturate(t * 2.0), saturate(t * 2.0 - 1.0));
        }
        else if (debugView == GRRP_PT_DEBUG_VARIANCE)
        {
            float stdDev = sqrt(max(diffSample.a, 0.0));
            dbg = LinearToSRGB(saturate(stdDev / (1.0 + stdDev)).xxx);
        }
        else if (debugView == GRRP_PT_DEBUG_DIRECT_SHADOW)
        {
            float sunVis = GRRPPtSunShadowActive() ? saturate(_GRRPPtShadowIn.Load(int3(id, 0)).x) : 0.0;
            dbg = LinearToSRGB(sunVis.xxx);
        }
        _GRRPColor[id] = float4(dbg, 1.0);
        return;
    }

    float2 uv = (float2(id) + 0.5) * _GRRPScreenSize.zw;
    float specDemodFloor = max(_GRRPPtParams1.w, 1e-3);
    float3 guideDiffuse;
    float3 specDemodFactor;
    float3 primaryEmission;
    float3 primaryPosWS;
    float primaryDistance;
    float3 sunDiffIrrad = 0.0;
    float3 sunSpecRad = 0.0;

    if (GRRPPtUseGBufferPrimary())
    {
        float deviceDepth = _GRRPDepth.Load(int3(id, 0));
        float3 primaryRelPos = GRRPReconstructCameraRelativePosition(uv, deviceDepth);
        primaryPosWS = _GRRPCameraOrigin + primaryRelPos;
        primaryDistance = length(primaryPosWS - _WorldSpaceCameraPos);
        GBufferData g = GRRPDecodeGBuffer(
            _GRRPGBuffer0.Load(int3(id, 0)),
            _GRRPGBuffer1.Load(int3(id, 0)),
            _GRRPGBuffer2.Load(int3(id, 0)));
        float3 primaryV = PTSafeNormalize(_WorldSpaceCameraPos - primaryPosWS, float3(0.0, 0.0, 1.0));
        float3 primaryN = g.normalWS;
        if (dot(primaryN, primaryV) < 0.0 && g.shadingModel == GRRP_SHADING_FOLIAGE)
            primaryN = -primaryN;
        BRDFData brdf = GRRPBRDFData(g.albedo, g.metallic, g.smoothness, g.specular);
        float NdotV = max(dot(primaryN, primaryV), 1e-4);
        guideDiffuse = brdf.diffuse;
        specDemodFactor = max(GRRPEnvBRDFApprox2(brdf.f0, brdf.roughness, NdotV), specDemodFloor);
        primaryEmission = PTSanitize(_GRRPColor[id].rgb) * _GRRPPtParams1.x;

        if (GRRPPtSunShadowActive())
        {
            float sunVis = saturate(_GRRPPtShadowIn.Load(int3(id, 0)).x);
            if (sunVis > 1e-4)
            {
                float3 sDiff, sSpec;
                GRRPDirectLightingSplit(brdf, primaryN, primaryV, _GRRPMainLightDirection.xyz, _GRRPMainLightColor.rgb,
                    g.shadingModel, g.translucency, sDiff, sSpec);
                sunDiffIrrad = PTSanitize(sDiff) * sunVis;
                sunSpecRad = PTSanitize(sSpec) * sunVis;
            }
        }
    }
    else
    {
        float4 pDiff = _GRRPPtPrimaryDiffIn.Load(int3(id, 0));
        float4 pSpec = _GRRPPtPrimarySpecIn.Load(int3(id, 0));
        guideDiffuse = PTSanitize(pDiff.rgb);
        primaryDistance = pDiff.a;
        specDemodFactor = max(PTSanitize(pSpec.rgb), specDemodFloor);
        primaryPosWS = _GRRPCameraOrigin + guide.xyz;
        primaryEmission = PTSanitize(_GRRPColor[id].rgb);
    }

    float3 totalRadiance = primaryEmission + (sunDiffIrrad + diffIrrad) * guideDiffuse + sunSpecRad + specDemod * specDemodFactor;
    float3 toSurface = primaryPosWS - _WorldSpaceCameraPos;
    totalRadiance = GRRPApplyClouds(totalRadiance, PTSafeNormalize(toSurface, -UNITY_MATRIX_V[2].xyz), primaryDistance, uv);
    totalRadiance = GRRPApplyFog(totalRadiance, primaryPosWS, uv, false);
    _GRRPColor[id] = float4(PTSanitize(totalRadiance), 1.0);
}
#endif

#endif
