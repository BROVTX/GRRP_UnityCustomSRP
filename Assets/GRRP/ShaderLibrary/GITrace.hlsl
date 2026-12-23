#ifndef GRRP_GI_TRACE_INCLUDED
#define GRRP_GI_TRACE_INCLUDED

// Lumen-style Screen Probe Gather + World-Space Radiance Cache + Direct Hardware RTGI tracing.
// Shared by both Software (SDF) and Hardware (DXR 1.1 inline ray query) backends
// through SceneTracing.hlsl.

#include "Assets/GRRP/ShaderLibrary/Core.hlsl"
#include "Assets/GRRP/ShaderLibrary/Lighting.hlsl"
#include "Assets/GRRP/ShaderLibrary/IndirectLighting.hlsl"
#include "Assets/GRRP/ShaderLibrary/TerrainTrace.hlsl"
#include "Assets/GRRP/ShaderLibrary/ScreenTrace.hlsl"
#include "Assets/GRRP/ShaderLibrary/Geometry/GeometryData.hlsl"
#include "Assets/GRRP/ShaderLibrary/GISurfaceCache.hlsl"
#include "Assets/GRRP/ShaderLibrary/GIOctahedral.hlsl"
#include "Assets/GRRP/ShaderLibrary/GIRadianceCache.hlsl"

static const uint kGIProbeOctRes = 4u;

// _GRRPGBuffer1 is declared by ScreenTrace.hlsl.
Texture2D<float4> _GRRPGBuffer0, _GRRPGBuffer2, _GRRPColor;
Texture2D<float2> _GRRPVelocity;
TextureCube<float4> _GRRPSkyRadiance;
Texture2D<float4> _GIInput, _GIOldGuide, _GIPrevious;
Texture2D<float4> _GIMoments, _GIOldMoments;
Texture2D<float4> _GIOctInput, _GIOctPrevious;
Texture2D<float4> _GISHInput, _GISHPrevious;
RWTexture2D<float4> _GIMomentsOutput;
RWTexture2D<float4> _GIOutput, _GIGuideOutput;
RWTexture2D<float4> _GIOctOutput;
RWTexture2D<float4> _GISHOutput;

// Compacted active ray queue for 100%-occupancy Screen Probe tracing.
RWStructuredBuffer<uint2> _GIRayList;
StructuredBuffer<uint2> _GIRayListRead;
RWStructuredBuffer<uint> _GIRayCounter;
StructuredBuffer<uint> _GIRayCounterRead;
RWByteAddressBuffer _GIRayDispatchArgs;
uint _GIRayCapacity;

float4 _GIHistory; // jitter delta UV, history weight, clamp strength
float _GIRayMissBrightness; // Negative when ray miss fallback is disabled.
float3 _GICameraDelta;
float4 _GISourceIntensity;
int _GIAtrousStep;
int _GIProceduralSky;
int _GIRaysPerProbe;
// Nonzero moves the probe taps of each tile by a random offset every frame.
int _GIProbeJitter;
uint _GIDebugMask; // profiling: 1 no secondary rays, 2 no terrain, 4 no screen, 8 no mesh fields, 16 no clipmaps

// Screen traces stop at this distance; the scene trace covers the rest of the ray.
float _GIScreenTraceDistance;

// The scene is queried through the shared scene tracing API, with the ray tracing proxies when
// GRRP_GI_HARDWARE is defined and the distance fields otherwise.
#if defined(GRRP_GI_HARDWARE)
#define GRRP_SCENE_TRACE_HARDWARE
#define GRRP_SCENE_TRACE_RT_BOUNCE_ALBEDO
#else
#define GRRP_SCENE_TRACE_SDF_BOUNCE_ALBEDO
#define GRRP_SCENE_TRACE_GI_FAST
#endif
#include "Assets/GRRP/ShaderLibrary/SceneTracing.hlsl"

float3 GISanitizeRadiance(float3 c)
{
    c = isfinite(c) ? max(c, 0.0) : 0.0;
    float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
    const float kMaxRadiance = 64.0;
    if (luma > kMaxRadiance)
        c *= kMaxRadiance / luma;
    return c;
}

float2 RandomPair(uint2 id)
{
    uint h = id.x * 0x9e3779b9u + id.y * 0x85ebca6bu;
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    return frac(float2(h & 65535u, h >> 16) / 65536.0 + GRRPFrameIndex() * float2(0.754877666, 0.569840296));
}

float3 DiffuseDirection(float3 n, float2 u)
{
    float3 tangent = normalize(cross(abs(n.y) > 0.95 ? float3(1, 0, 0) : float3(0, 1, 0), n));
    float phi = 2.0 * PI * u.x;
    return (cos(phi) * tangent + sin(phi) * cross(n, tangent)) * sqrt(u.y) + n * sqrt(1.0 - u.y);
}

float3 SkyRadiance(float3 direction)
{
    float3 radiance = _GIProceduralSky
        ? _GRRPSkyRadiance.SampleLevel(sampler_LinearClamp, direction, 0).rgb
        : GRRPSampleSH(direction);
    return radiance * _GISourceIntensity.y;
}

bool GITraceOccluded(float3 origin, float3 direction, float distance)
{
    if (_GIDebugMask & 1u)
        return false;
    if (GRRPSceneOccluded(origin, direction, distance))
        return true;
    float terrainDistance;
    return GRRPTraceTerrain(origin, direction, distance, true, terrainDistance) >= 0;
}

float BounceCosine(float3 n, float3 direction, float transmission)
{
    float cosine = dot(n, direction);
    return lerp(saturate(cosine), saturate(-cosine), transmission);
}

float3 IncidentNormal(float3 n, float3 direction)
{
    return dot(n, direction) >= 0.0 ? n : -n;
}

float3 BounceSkyDirection(float3 n, float2 random, float transmission)
{
    if (random.x < transmission)
    {
        n = -n;
        random.x /= transmission;
    }
    else
    {
        random.x = (random.x - transmission) / (1.0 - transmission);
    }
    return DiffuseDirection(n, random);
}

float3 PunctualBounce(float3 pos, float3 n, float2 jitter, float transmission, float bias)
{
    uint lightCount = (uint)_GRRPLightCounts.x;
    uint budget = min(lightCount, 8u);
    uint start = (uint)(jitter.x * lightCount);
    float totalWeight = 0, selectedWeight = 0, selectedDistance = 0;
    float3 selectedColor = 0, selectedDirection = 0;
    [loop]
    for (uint i = 0; i < budget; i++)
    {
        GRRPPunctualLight lamp = _GRRPPunctualLights[(start + i) % lightCount];
        float3 emitter = (lamp.flags & GRRP_LIGHT_SHAPE_MASK) == 0u ? lamp.position : GRRPAreaEmitter(lamp, min(3u, (uint)(frac(jitter.x + i * 0.754877666) * 4.0)));
        float3 delta = emitter - pos;
        float dsq = max(dot(delta, delta), 1e-5);
        float3 L = delta * rsqrt(dsq);
        float cone = lamp.spotScale > 0 ? saturate(dot(-L, lamp.direction) * lamp.spotScale + lamp.spotOffset) : 1;
        float areaFacing = (lamp.flags & GRRP_LIGHT_SHAPE_MASK) != 0u ? saturate(dot(-L, lamp.direction)) : 1.0;
        float3 color = lamp.color * (areaFacing * BounceCosine(n, L, transmission) * cone * cone * GRRPDistanceAttenuation(dsq, lamp.invRangeSquared));
        float weight = dot(color, float3(0.2126, 0.7152, 0.0722));
        totalWeight += weight;
        if (frac(jitter.y + i * 0.618033989) * totalWeight < weight)
        {
            selectedWeight = weight;
            selectedColor = color;
            selectedDirection = L;
            selectedDistance = sqrt(dsq);
        }
    }
    if (selectedWeight <= 0.0)
        return 0;
    float3 offset = IncidentNormal(n, selectedDirection) * bias;
    float3 toLight = selectedDirection * selectedDistance - offset;
    float shadowDistance = max(length(toLight), 1e-4);
    if (GITraceOccluded(pos + offset, toLight / shadowDistance, shadowDistance))
        return 0;
    return selectedColor * min(totalWeight / max(selectedWeight, 1e-5), 64.0) * (lightCount / (float)budget);
}

struct GIBounceSurface
{
    float3 normal;
    float3 diffuse;
    float3 emission;
    float translucency;
    bool unlit;
    bool twoSided;
};

GIBounceSurface ReadScreenSurface(uint2 pixel, float3 direction)
{
    GBufferData g = GRRPDecodeGBuffer(_GRRPGBuffer0[pixel], _GRRPGBuffer1[pixel], _GRRPGBuffer2[pixel]);
    GIBounceSurface surface;
    surface.twoSided = g.shadingModel == GRRP_SHADING_FOLIAGE;
    surface.normal = surface.twoSided ? IncidentNormal(g.normalWS, -direction) : g.normalWS;
    surface.unlit = g.shadingModel == GRRP_SHADING_UNLIT;
    surface.diffuse = g.albedo * (1.0 - g.metallic);
    surface.emission = _GRRPColor[pixel].rgb + (surface.unlit ? g.albedo : 0.0);
    surface.translucency = surface.twoSided ? g.translucency : 0.0;
    return surface;
}

float3 BounceSun(float3 pos, float3 n, float transmission, float bias, bool visible, float footprint)
{
    float3 direction = _GRRPMainLightDirection.xyz;
    float3 light = _GRRPMainLightColor.rgb * (BounceCosine(n, direction, transmission) * _GISourceIntensity.x);
    if (!any(light > 0.0))
        return 0;
    float3 incident = IncidentNormal(n, direction);
    bool covered = false;
    float3 lookup = visible ? pos : pos + incident * abs(footprint);
    float visibility = GRRPMainLightShadow(lookup, incident, direction, covered);
    if (!covered)
        visibility = GITraceOccluded(pos + incident * bias, direction, 1e6) ? 0.0 : 1.0;
    return light * visibility;
}

bool MatchScreenSurface(float3 position, float3 normal, float footprint, uint owner, out uint2 pixel,
    out float3 screenPosition)
{
    pixel = 0;
    screenPosition = position;
    float3 relative = position - _GRRPCameraOrigin;
    float4 clip = mul(_GRRPRelativeViewProj, float4(relative, 1.0));
    if (clip.w <= 0.0)
        return false;
    float2 screen = GRRPScreenTracePixel(clip);
    if (any(screen < 0.0) || any(screen >= _GRRPScreenSize.xy))
        return false;
    pixel = (uint2)screen;
    float depth = _GRRPDepth[pixel];
    if (depth <= 0.0)
        return false;
    uint screenOwner = GIScreenOwner(pixel, _GRRPGBuffer1[pixel].a);
    if (owner != kGIUnknownOwner && screenOwner != kGIUnknownOwner && screenOwner != owner)
        return false;
    float3 visible = GRRPReconstructCameraRelativePosition((pixel + 0.5) * _GRRPScreenSize.zw, depth);
    screenPosition = _GRRPCameraOrigin + visible;
    float3 visibleNormal = GRRPDecodeNormal(_GRRPGBuffer1[pixel].rg);
    float3 delta = visible - relative;
    float tolerance = clamp(footprint * 0.85, 0.018, 0.10);
    bool foliage = round(_GRRPGBuffer2[pixel].a * 255.0) == GRRP_SHADING_FOLIAGE;
    float agreement = dot(normal, visibleNormal);
    return (foliage ? abs(agreement) : agreement) > 0.78 &&
        abs(dot(delta, normal)) < tolerance && dot(delta, delta) < 2.0 * tolerance * tolerance;
}

float3 TraceBounceEx(float3 origin, float3 direction, float2 jitter, float maxDistance,
    bool allowScreenTrace, bool traceSecondarySky, out float nearHit, out bool missed, out float outHitDistance)
{
    nearHit = 0.0;
    missed = false;
    outHitDistance = maxDistance;
#if defined(GRRP_GI_HARDWARE)
    if (allowScreenTrace && (_GIView.z == 8.0 || _GIView.z == 9.0))
    {
        GRRPRtHit debugHit;
        float start = GRRPRtRayStart(GIPixelFootprint(origin - _GRRPCameraOrigin));
        float end = min(maxDistance, _GRRPSceneTraceParams.x);
        if (GRRPRtTraceClosest(origin, direction, start, end, GRRP_RT_MASK_GI, debugHit))
        {
            outHitDistance = debugHit.distance;
            return GRRPRtDebugColor(debugHit, _GIView.z == 8.0);
        }
        missed = true;
        return 0.0;
    }
#endif
    GRRPScreenHit screen = (GRRPScreenHit)0;
    GIBounceSurface screenSurface = (GIBounceSurface)0;
    float screenCleared = 0.0;
    bool runScreen = allowScreenTrace && _GIScreenTraceDistance > 0.0 && (_GIDebugMask & 4u) == 0u;
    bool screenHit = false;
    if (runScreen)
    {
#if defined(GRRP_GI_HARDWARE)
        GRRPScreenTraceOptions stOpts = GRRPScreenTraceDefaults(32u);
#else
        GRRPScreenTraceOptions stOpts = GRRPScreenTraceDefaults(28u);
#endif
        screenHit = GRRPTraceScreenEx(origin, direction, min(maxDistance, _GIScreenTraceDistance), stOpts, screen, screenCleared);
        if (screenHit)
        {
            screenSurface = ReadScreenSurface(screen.pixel, direction);
            if (!screenSurface.twoSided && dot(screenSurface.normal, direction) > 0.05)
                screenHit = false;
        }
    }

    // Accept valid screen-space hits directly:
    // - In Software mode, this skips redundant SDF BVH + clipmap traversal on 55-70% of rays.
    // - In Hardware mode, this resolves near-field contacts against exact rasterized geometry,
    //   preventing proxy-vs-mesh overlap and self-intersection acne.
    bool visible = screenHit;
    GRRPSceneHit scene = (GRRPSceneHit)0;
    int tile = -1;
    float terrainDistance = maxDistance;
    float hitDistance = screenHit ? screen.distance : maxDistance;

    if (!visible)
    {
#if defined(GRRP_GI_HARDWARE)
        float originFootprint = GIPixelFootprint(origin - _GRRPCameraOrigin);
        float rtStart = GRRPRtRayStart(originFootprint);
        float nearProxyWindow = (!GRRPRtUsesSourceMeshes() && allowScreenTrace) ? clamp(originFootprint * 8.0, 0.08, 0.35) : 0.0;
        if (runScreen && screenCleared > 0.0)
            rtStart = max(rtStart, min(screenCleared * 0.85, GRRPRtUsesSourceMeshes() ? 0.15 : 0.35));
        scene = GRRPSceneTraceHardwareEx(origin, direction, rtStart, maxDistance, nearProxyWindow);
#else
        scene = GRRPSceneTrace(origin, direction, maxDistance);
#endif
        float closest = scene.valid ? scene.distance : maxDistance;
        tile = (_GIDebugMask & 2u) ? -1 : GRRPTraceTerrain(origin, direction, closest, false, terrainDistance);
        hitDistance = tile >= 0 ? terrainDistance : closest;
    }

    missed = (!visible && !scene.valid && tile < 0) || hitDistance > maxDistance;
    if (missed)
    {
        outHitDistance = maxDistance;
        return (allowScreenTrace && (_GIView.z == 5.0 || _GIView.z >= 8.0)) ? 0.0 : SkyRadiance(direction);
    }
    outHitDistance = hitDistance;
    nearHit = saturate(1.0 - hitDistance / 0.8);
    if (!visible && tile < 0 && scene.inside)
        return 0.0;

    float3 pos = visible ? screen.position : origin + direction * hitDistance;
    GIBounceSurface surface = (GIBounceSurface)0;
    uint owner = visible ? GIScreenOwner(screen.pixel, _GRRPGBuffer1[screen.pixel].a) : kGIUnknownOwner;
    float footprint = GIPixelFootprint(pos - _GRRPCameraOrigin);
    if (visible)
    {
        surface = screenSurface;
    }
    else
    {
        if (tile >= 0)
        {
            owner = 0x01000000u | (uint)tile;
            GRRPTerrain terrain = _GRRPTerrains[tile];
            float2 uv = GRRPTerrainTraceUV(terrain, pos);
            surface.normal = GRRPTerrainTraceNormal(terrain, uv);
            surface.diffuse = _GITerrainAlbedo.SampleLevel(sampler_LinearClamp, float3(uv, terrain.heightSlice), 0).rgb;
        }
        else
        {
            owner = scene.owner;
            footprint = max(footprint, scene.footprint);
            surface.normal = scene.normal;
            surface.diffuse = scene.diffuse;
            surface.emission = scene.emission;
            surface.translucency = scene.translucency;
            surface.twoSided = scene.twoSided;
            if (surface.twoSided)
                surface.normal = IncidentNormal(surface.normal, -direction);
        }

        if (allowScreenTrace)
        {
            uint2 pixel;
            float3 screenPosition;
            if (MatchScreenSurface(pos, surface.normal, footprint, owner, pixel, screenPosition))
            {
                surface = ReadScreenSurface(pixel, direction);
                pos = screenPosition;
                owner = GIScreenOwner(pixel, _GRRPGBuffer1[pixel].a);
                footprint = GIPixelFootprint(pos - _GRRPCameraOrigin);
                visible = true;
            }
        }
    }

    if (!surface.twoSided && dot(surface.normal, direction) > 0.05)
        return 0.0;
    if (allowScreenTrace)
    {
        if (_GIView.z == 5.0)
            return visible ? 1.0 : 0.0;
        if (_GIView.z == 8.0)
            return surface.normal * 0.5 + 0.5;
        if (_GIView.z == 9.0)
            return surface.diffuse;
    }
    if (surface.unlit) return surface.emission;
    float3 cached;
    if (!surface.twoSided && TryGISurfaceCache(pos, surface.normal, owner, cached))
        return cached;

    float3 n = surface.normal;
    float transmission = 0.5 * saturate(surface.translucency);
    float bias = clamp(footprint * 0.3, 0.003, 0.06);
    float3 light = BounceSun(pos, n, transmission, bias, visible, footprint);
    light += PunctualBounce(pos, n, jitter, transmission, bias);
    float3 ambient = 0;
    if (_GISourceIntensity.y > 0.0)
    {
        if (traceSecondarySky)
        {
            float3 sky = BounceSkyDirection(n, frac(jitter + float2(0.37, 0.79)), transmission);
            if (!GITraceOccluded(pos + IncidentNormal(n, sky) * bias, sky, 1e6))
                ambient = SkyRadiance(sky);
        }
        else
        {
            // Fast ambient sky approximation for Radiance Cache far-field bounces.
            ambient = SkyRadiance(n) * 0.5;
        }
    }
    float3 multiBounce = 0.0;
    float3 cachedIrradiance;
    if (TryGIIrradianceCache(pos, pos - _GRRPCameraOrigin, n, surface.twoSided, cachedIrradiance))
        multiBounce = 0.72 * cachedIrradiance;
    return surface.emission + surface.diffuse * (light / PI + ambient + multiBounce);
}

bool GIIsFoliage(uint2 pixel)
{
    return round(_GRRPGBuffer2[pixel].a * 255.0) == GRRP_SHADING_FOLIAGE;
}

void SelectProbe(uint2 pixel, inout int2 opaque, inout float opaqueDepth, inout int2 foliage)
{
    float depth = _GRRPDepth[pixel];
    if (depth <= 0.0)
        return;
    if (GIIsFoliage(pixel))
    {
        if (foliage.x < 0)
            foliage = (int2)pixel;
    }
    else if (depth > opaqueDepth)
    {
        opaque = (int2)pixel;
        opaqueDepth = depth;
    }
}

void FindMissingProbes(uint2 origin, uint2 limit, inout int2 opaque, inout int2 foliage)
{
    bool needOpaque = opaque.x < 0;
    bool needFoliage = foliage.x < 0;
    float2 center = (float2(origin) + float2(limit)) * 0.5;
    float bestOpaque = 1e6, bestFoliage = 1e6;
    [loop]
    for (uint y = origin.y; y <= limit.y; ++y)
        [loop]
        for (uint x = origin.x; x <= limit.x; ++x)
        {
            uint2 pixel = uint2(x, y);
            bool leaf = GIIsFoliage(pixel);
            if (!(leaf ? needFoliage : needOpaque))
                continue;
            float2 delta = float2(pixel) - center;
            float score = dot(delta, delta);
            if (score >= (leaf ? bestFoliage : bestOpaque) || _GRRPDepth[pixel] <= 0.0)
                continue;
            if (leaf)
            {
                bestFoliage = score;
                foliage = int2(pixel);
            }
            else
            {
                bestOpaque = score;
                opaque = int2(pixel);
            }
        }
}

int2 RecoverFoliageProbe(uint2 id, uint2 origin, uint2 limit)
{
    float4 previous = _GIOldGuide[(int2)id + GILayerOffset(true)];
    if (previous.w <= 0.0) return -1;
    float3 position = previous.xyz - _GICameraDelta;
    float4 clip = mul(_GRRPRelativeViewProj, float4(position, 1.0));
    if (clip.w <= 0.0) return -1;
    float2 ndc = clip.xy / clip.w;
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    int2 pixel = (int2)floor((ndc * 0.5 + 0.5) * _GRRPScreenSize.xy);
    if (any(pixel < (int2)origin) || any(pixel > (int2)limit)) return -1;
    if (!GIIsFoliage(pixel)) return -1;
    float depth = _GRRPDepth[pixel];
    if (depth <= 0.0) return -1;
    float3 visible = GRRPReconstructCameraRelativePosition((pixel + 0.5) * _GRRPScreenSize.zw, depth);
    float tolerance = GIPixelFootprint(visible) * 2.0;
    return distance(visible, position) <= tolerance ? pixel : int2(-1, -1);
}

// Stage 1: Place screen probes / direct samples (opaque + foliage) and mark needed World-Space Radiance Cache cells.
void GIPlaceProbes(uint2 id)
{
    if (any(id >= (uint2)_GISize.xy)) return;
    uint stride = (uint)_GIConfig.x;
    if (stride <= 1u)
    {
        float depth = _GRRPDepth[id];
        int2 opaqueSlot = (int2)id;
        int2 foliageSlot = (int2)id + GILayerOffset(true);
        if (depth <= 0.0)
        {
            _GIGuideOutput[opaqueSlot] = 0.0;
            _GIGuideOutput[foliageSlot] = 0.0;
            return;
        }
        bool leaf = GIIsFoliage(id);
        float3 relative = GRRPReconstructCameraRelativePosition((id + 0.5) * _GRRPScreenSize.zw, depth);
        float2 encoded = _GRRPGBuffer1[id].rg;
        float4 guide = float4(relative, GRRPPackScreenGuide(encoded, uint2(0u, 0u)));
        _GIGuideOutput[opaqueSlot] = leaf ? 0.0 : guide;
        _GIGuideOutput[foliageSlot] = leaf ? guide : 0.0;
        return;
    }

    uint2 origin = id * stride;
    uint2 limit = min(origin + stride, (uint2)_GRRPScreenSize.xy) - 1u;
    int2 opaque = -1;
    int2 foliage = _GIHistory.z > 0.0 ? RecoverFoliageProbe(id, origin, limit) : int2(-1, -1);
    float opaqueDepth = 0.0;
    uint2 jitter = _GIProbeJitter != 0 ? min((uint2)(RandomPair(id + uint2(71, 113)) * stride), stride - 1u) : 0u;
    SelectProbe(min(origin + (stride / 2u + jitter) % stride, limit), opaque, opaqueDepth, foliage);
    if ((stride & 1u) == 0u)
    {
        [unroll]
        for (uint c = 0; c < 3; c++)
        {
            uint2 central = stride / 2u - 1u + uint2(c & 1u, c >> 1u);
            SelectProbe(min(origin + (central + jitter) % stride, limit), opaque, opaqueDepth, foliage);
        }
    }
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        uint inset = (stride - 1u) / 4u;
        uint2 offset = inset + (stride - 1u - 2u * inset) * uint2(i & 1u, i >> 1u);
        SelectProbe(min(origin + (offset + jitter) % stride, limit), opaque, opaqueDepth, foliage);
    }
    if (stride > 2u && (foliage.x < 0 || opaque.x < 0))
        FindMissingProbes(origin, limit, opaque, foliage);

    // Only mark Radiance Cache on every 2nd tile to minimize atomic contention.
    bool markRad = ((id.x & 1u) == 0u && (id.y & 1u) == 0u);
    [loop]
    for (uint layer = 0; layer < 2; layer++)
    {
        bool isFoliage = layer != 0u;
        int2 pixel = isFoliage ? foliage : opaque;
        int2 slot = (int2)id + GILayerOffset(isFoliage);
        float4 guide = 0.0;
        if (pixel.x >= 0)
        {
            float depth = _GRRPDepth[pixel];
            float3 relative = GRRPReconstructCameraRelativePosition((pixel + 0.5) * _GRRPScreenSize.zw, depth);
            float2 encoded = _GRRPGBuffer1[pixel].rg;
            guide = float4(relative, GRRPPackScreenGuide(encoded, (uint2)pixel - origin));
            if (markRad && !isFoliage)
                GIRadianceCacheMark(_GRRPCameraOrigin + relative, _GIRadianceCacheFrame);
        }
        _GIGuideOutput[slot] = guide;
    }
}

// Stage 2a: Compact active/new/stale Radiance Cache probes into a small job list and indirect args.
void GIBuildRadianceCacheUpdates(uint slot)
{
    if (slot >= kGIRadCacheCapacity || !GIRadianceCacheEnabled())
        return;
    GIRadCacheProbe p = _GIRadianceCacheMeta[slot];
    if (p.key == 0u || (_GIRadianceCacheFrame - p.lastUsedFrame) > 2u)
        return;
    bool isNew = p.sampleCount == 0u;
    bool needsRefresh = (_GIRadianceCacheFrame - p.lastTracedFrame) >= 16u;
    if (!isNew && !needsRefresh)
        return;

    uint budget = (uint)_GIRadianceCacheConfig.w;
    uint idx = 0u;
    InterlockedAdd(_GIRadianceCacheCounter[0], 1u, idx);
    if (idx < budget)
    {
        _GIRadianceCacheMeta[slot].lastTracedFrame = _GIRadianceCacheFrame;
        _GIRadianceCacheMeta[slot].sampleCount = max(1u, p.sampleCount + 1u);
        _GIRadianceCacheJobs[idx] = slot | (isNew ? 0x80000000u : 0u);
        uint prevGroups;
        _GIRadianceCacheArgs.InterlockedMax(0u, (idx + 4u) >> 2u, prevGroups);
    }
}

// Stage 2b: Trace compacted World-Space Radiance Cache jobs.
// Packs 4 probe jobs x 16 rays = 64 active threads per group (100% occupancy on birth and refresh).
void GITraceRadianceCache(uint groupId, uint gtid)
{
    if (!GIRadianceCacheEnabled())
        return;
    uint budget = (uint)_GIRadianceCacheConfig.w;
    uint jobCount = min(_GIRadianceCacheCounterRead[0], budget);
    uint jobIdx = groupId * 4u + (gtid >> 4u);
    if (jobIdx >= jobCount)
        return;

    uint rayIdx = gtid & 15u;
    uint job = _GIRadianceCacheJobsRead[jobIdx];
    uint slot = job & 0x7fffffffu;
    bool isNew = (job & 0x80000000u) != 0u;
    GIRadCacheProbe probe = _GIRadianceCacheMetaRead[slot];

    uint2 atlasOrigin = GIRadCacheProbeOrigin(slot);
    uint2 block = uint2((rayIdx & 3u) * 2u, (rayIdx >> 2u) * 2u);
    uint phase = (max(probe.sampleCount, 1u) - 1u) & 3u;
    uint2 texel = isNew ? block : (block + uint2(phase & 1u, phase >> 1u));

    float2 jitter = RandomPair(uint2(slot * 17u + texel.x, _GIRadianceCacheFrame * 13u + texel.y));
    float2 uv = isNew
        ? (float2(block) + 0.5 + jitter) / (float)kGIRadCacheOctRes
        : (float2(texel) + 0.15 + 0.70 * jitter) / (float)kGIRadCacheOctRes;
    float3 dir = GIOctDecode(uv);

    float startOffset = probe.cellSize * 0.25;
    float3 origin = probe.worldPos + dir * startOffset;
#if defined(GRRP_GI_HARDWARE)
    float maxDist = min(max(_GIConfig.y * 4.0, 96.0), _GRRPSceneTraceParams.x);
#else
    float maxDist = min(max(_GIConfig.y * 2.0, 32.0), 48.0);
#endif
    float nearHit;
    bool missed;
    float hitDist;
    float3 rad = TraceBounceEx(origin, dir, frac(jitter + float2(0.31, 0.73)), maxDist,
        false, false, nearHit, missed, hitDist);
    float totalDist = missed ? maxDist : (hitDist + startOffset);
    float4 val = float4(GISanitizeRadiance(rad), totalDist);

    if (isNew)
    {
        _GIRadianceCacheAtlasWrite[atlasOrigin + block] = val;
        _GIRadianceCacheAtlasWrite[atlasOrigin + block + uint2(1u, 0u)] = val;
        _GIRadianceCacheAtlasWrite[atlasOrigin + block + uint2(0u, 1u)] = val;
        _GIRadianceCacheAtlasWrite[atlasOrigin + block + uint2(1u, 1u)] = val;
    }
    else
    {
        uint2 atlasCoord = atlasOrigin + texel;
        float4 prev = _GIRadianceCacheAtlasWrite[atlasCoord];
        prev = all(isfinite(prev)) ? float4(GISanitizeRadiance(prev.rgb), max(prev.a, 0.0)) : val;
        _GIRadianceCacheAtlasWrite[atlasCoord] = lerp(prev, val, 0.25);
    }
}

// Stage 3a: Reproject previous octahedral probe texels and compact active rays into _GIRayList.
// Eliminates ~85% wasted SIMD lanes in TraceScreenProbes (sky, empty foliage, backfaces, idle slices).
groupshared float3 s_PrepNormal[4];
groupshared uint s_PrepValid[4];
groupshared int2 s_PrepPrevProbe[4];
groupshared float s_PrepPrevLuma[4][16];
groupshared uint s_PrepRayCount;
groupshared uint s_PrepRayBase;

void GIPrepareProbeRays(uint2 groupId, uint2 gtid)
{
    uint width = (uint)_GISize.x;
    uint height = (uint)_GISize.y;
    uint2 localProbe = gtid >> 2u;       // 0..1, 0..1
    uint2 octCell = gtid & 3u;           // 0..3, 0..3
    uint localIdx = localProbe.y * 2u + localProbe.x;
    uint flatCell = octCell.y * kGIProbeOctRes + octCell.x;
    uint2 probeId = groupId * 2u + localProbe;
    bool inBounds = probeId.x < width && probeId.y < 2u * height;
    bool foliage = probeId.y >= height;

    if (gtid.x == 0u && gtid.y == 0u)
        s_PrepRayCount = 0u;

    if (flatCell == 0u)
    {
        s_PrepValid[localIdx] = 0u;
        s_PrepPrevProbe[localIdx] = int2(-1, -1);

        if (inBounds)
        {
            float4 guide = _GIGuide[probeId];
            if (guide.w > 0.0)
            {
                s_PrepValid[localIdx] = 1u;
                int2 layer = GILayerOffset(foliage);
                int2 cell = (int2)probeId - layer;
                uint2 sourcePixel = GISourcePixel((uint2)cell, guide.w);
                float3 n = GRRPUnpackScreenNormal(guide.w);
                float footprint = GIPixelFootprint(guide.xyz);
                s_PrepNormal[localIdx] = n;

                if (_GIHistory.z > 0.0)
                {
                    float2 prevUV = GRRPReprojectScreenPixel(sourcePixel, _GRRPVelocity[sourcePixel], _GIHistory.xy);
                    if (all(prevUV >= 0.0) && all(prevUV < 1.0))
                    {
                        int2 prevCell = clamp((int2)floor(prevUV * _GRRPScreenSize.xy / _GIConfig.x),
                            0, int2((int)width - 1, (int)height - 1));
                        int2 prevSlot = prevCell + layer;
                        float4 oldGuide = _GIOldGuide[prevSlot];
                        float histTol = footprint * max(_GIConfig.x, 2.0);
                        if (oldGuide.w > 0.0 &&
                            GRRPScreenHistoryGeometry(n, guide.xyz + _GICameraDelta, oldGuide, histTol, foliage) > 0.0)
                        {
                            s_PrepPrevProbe[localIdx] = prevSlot;
                        }
                    }
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    float4 prevOct = float4(0.0, 0.0, 0.0, -1.0);
    float myPrevLuma = 0.0;
    if (s_PrepValid[localIdx] != 0u && s_PrepPrevProbe[localIdx].x >= 0)
    {
        float4 rawPrev = _GIOctPrevious[(uint2)s_PrepPrevProbe[localIdx] * kGIProbeOctRes + octCell];
        if (all(isfinite(rawPrev)) && rawPrev.a >= 0.0)
        {
            prevOct = float4(GISanitizeRadiance(rawPrev.rgb), rawPrev.a);
            myPrevLuma = dot(prevOct.rgb, float3(0.2126, 0.7152, 0.0722));
        }
    }
    s_PrepPrevLuma[localIdx][flatCell] = myPrevLuma;
    GroupMemoryBarrierWithGroupSync();

    bool traceNow = false;
    bool hasPrev = prevOct.a >= 0.0;
    if (inBounds)
    {
        uint2 octCoord = probeId * kGIProbeOctRes + octCell;
        if (s_PrepValid[localIdx] == 0u)
        {
            _GIOctOutput[octCoord] = float4(0.0, 0.0, 0.0, -1.0);
        }
        else
        {
            float3 probeNormal = s_PrepNormal[localIdx];
            float2 cellCenterUV = (float2(octCell) + 0.5) / (float)kGIProbeOctRes;
            float3 cellDir = GIOctDecode(cellCenterUV);

            if (!foliage && dot(cellDir, probeNormal) < -0.22)
            {
                _GIOctOutput[octCoord] = float4(0.0, 0.0, 0.0, -1.0);
            }
            else
            {
                // Persist reprojected octahedral texel so TraceScreenProbes only runs on active rays.
                _GIOctOutput[octCoord] = prevOct;

                uint frameIdx = (uint)GRRPFrameIndex();
                uint cellPhase4 = (octCell.x & 1u) + ((octCell.y & 1u) << 1u);
                uint framePhase4 = (frameIdx + probeId.x + probeId.y * 3u) & 3u;

                if (!hasPrev)
                {
                    // Cold-start / disocclusion: 1/4 hemisphere at 1 ray/dir, 1/2 checkerboard at 2+ rays/dir.
                    traceNow = (_GIRaysPerProbe <= 1)
                        ? (cellPhase4 == framePhase4)
                        : (((octCell.x ^ octCell.y) & 1u) == (frameIdx & 1u));
                }
                else if (_GIRaysPerProbe <= 1)
                {
                    // 1/8 time-slicing (~1.15 front-facing rays/probe/frame) for fast high-res Software GI.
                    uint cellPhase8 = (octCell.x & 3u) + ((octCell.y & 1u) << 2u);
                    uint framePhase8 = (frameIdx + probeId.x * 3u + probeId.y * 5u) & 7u;
                    traceNow = (cellPhase8 == framePhase8);
                }
                else
                {
                    // 2 rays: 1/4 cadence + 2x importance sampling on bright directions.
                    // 3+ rays: 1/2 cadence + every-frame bright directions at 4+.
                    traceNow = (_GIRaysPerProbe >= 3)
                        ? (((octCell.x ^ octCell.y) & 1u) == ((frameIdx + probeId.x + probeId.y) & 1u))
                        : (cellPhase4 == framePhase4);
                    if (!traceNow)
                    {
                        float meanLuma = 0.0;
                        [unroll]
                        for (uint k = 0u; k < 16u; k++)
                            meanLuma += s_PrepPrevLuma[localIdx][k];
                        meanLuma *= (1.0 / 16.0);
                        if (meanLuma > 1e-4 && myPrevLuma > meanLuma * 1.6)
                            traceNow = (_GIRaysPerProbe >= 4) || ((cellPhase4 & 1u) == (framePhase4 & 1u));
                    }
                }
            }
        }
    }

    uint localSlot = 0u;
    if (traceNow)
        InterlockedAdd(s_PrepRayCount, 1u, localSlot);
    GroupMemoryBarrierWithGroupSync();

    if (gtid.x == 0u && gtid.y == 0u && s_PrepRayCount > 0u)
        InterlockedAdd(_GIRayCounter[0], s_PrepRayCount, s_PrepRayBase);
    GroupMemoryBarrierWithGroupSync();

    if (traceNow)
    {
        uint dst = s_PrepRayBase + localSlot;
        if (dst < _GIRayCapacity)
            _GIRayList[dst] = uint2(probeId.x | (probeId.y << 16), flatCell | (hasPrev ? 16u : 0u));
    }
}

// Stage 3b: Trace compacted active Screen Probe rays at 100% SIMD warp occupancy ([numthreads(64, 1, 1)]).
void GITraceScreenProbesCompacted(uint rayIndex)
{
    uint rayCount = min(_GIRayCounterRead[0], _GIRayCapacity);
    if (rayIndex >= rayCount)
        return;

    uint2 packed = _GIRayListRead[rayIndex];
    uint2 probeId = uint2(packed.x & 0xffffu, packed.x >> 16);
    uint flatCell = packed.y & 15u;
    bool hasPrev = (packed.y & 16u) != 0u;
    uint2 octCell = uint2(flatCell & 3u, flatCell >> 2u);

    uint height = (uint)_GISize.y;
    bool foliage = probeId.y >= height;
    int2 layer = GILayerOffset(foliage);
    int2 cell = (int2)probeId - layer;
    float4 guide = _GIGuide[probeId];
    uint2 sourcePixel = GISourcePixel((uint2)cell, guide.w);
    float4 gbuffer = _GRRPGBuffer1[sourcePixel];
    float3 probePos = _GRRPCameraOrigin + guide.xyz;
    float3 probeNormal = GRRPUnpackScreenNormal(guide.w);
    float footprint = GIPixelFootprint(guide.xyz);
    float probeBias = gbuffer.a > 0.9 ? clamp(footprint * 1.5, 0.025, 0.22)
        : gbuffer.a <= 0.1 ? clamp(footprint * 2.0, 0.015, 0.08)
        : min(footprint, 0.03);

    bool allowRadCache = _GIView.z == 0.0 || _GIView.z == 2.0 || _GIView.z == 4.0;
    float handoff = _GIConfig.y;
    bool useRadCache = allowRadCache && GIRadianceCacheQueryCoverage(probePos, handoff);
    float maxTraceDist = useRadCache ? min(_GIConfig.y, handoff) : _GIConfig.y;

    float2 baseRand = RandomPair(probeId * kGIProbeOctRes + octCell);
    float2 lightSeed = RandomPair(probeId * kGIProbeOctRes + octCell + uint2(137u, 283u));
    float2 uv = (float2(octCell) + baseRand) / (float)kGIProbeOctRes;
    float3 dir = GIOctDecode(uv);

    float3 rayOrigin = probePos;
    if (!foliage)
    {
        float ndotl = dot(dir, probeNormal);
        if (ndotl < 0.04)
            dir = normalize(dir + probeNormal * (0.04 - ndotl));
        rayOrigin += probeNormal * probeBias;
    }
    else
    {
        float3 offsetDir = dot(dir, probeNormal) >= 0.0 ? probeNormal : -probeNormal;
        rayOrigin += offsetDir * probeBias;
    }

    float nearHit;
    bool missed;
    float hitDist;
    float3 bounce = TraceBounceEx(rayOrigin, dir, lightSeed, maxTraceDist, true, true, nearHit, missed, hitDist);

    if (missed && useRadCache)
    {
        float3 cachedRad;
        if (GIRadianceCacheSample(probePos, probeNormal, foliage, dir, cachedRad))
        {
            bounce = cachedRad;
            hitDist = max(_GIConfig.y, maxTraceDist);
        }
    }

    uint2 octCoord = probeId * kGIProbeOctRes + octCell;
    float4 fresh = float4(GISanitizeRadiance(bounce), hitDist);
    if (hasPrev)
    {
        float4 prevOct = _GIOctOutput[octCoord];
        float blend = _GIRaysPerProbe <= 1 ? 0.65 : 0.55;
        _GIOctOutput[octCoord] = lerp(prevOct, fresh, blend);
    }
    else
    {
        _GIOctOutput[octCoord] = fresh;
    }
}

#if defined(GRRP_GI_HARDWARE)
// Direct Hardware RTGI (no screen probes, no octahedral atlas, no Radiance Cache).
// Traces cosine-weighted hemisphere rays directly per sample: screen-space trace first to prevent
// proxy-vs-actual-mesh acne and overlap, then proxy-safe DXR inline ray queries.
void GITraceDirect(uint2 id)
{
    uint width = (uint)_GISize.x;
    uint height = (uint)_GISize.y;
    if (id.x >= width || id.y >= 2u * height)
        return;

    float4 guide = _GIGuide[id];
    if (guide.w <= 0.0)
    {
        _GIOutput[id] = 0.0;
        _GISHOutput[id] = 0.0;
        return;
    }

    bool foliage = id.y >= height;
    int2 layer = GILayerOffset(foliage);
    int2 cell = (int2)id - layer;
    uint2 sourcePixel = GISourcePixel((uint2)cell, guide.w);
    float4 gbuffer = _GRRPGBuffer1[sourcePixel];
    float3 pos = _GRRPCameraOrigin + guide.xyz;
    float3 n = GRRPUnpackScreenNormal(guide.w);
    float footprint = GIPixelFootprint(guide.xyz);

    float screenBias = gbuffer.a > 0.9 ? clamp(footprint * 0.9, 0.012, 0.08)
        : gbuffer.a <= 0.1 ? clamp(footprint * 1.1, 0.008, 0.04)
        : clamp(footprint * 0.65, 0.004, 0.025);

    uint rayCount = max(1u, (uint)_GIRaysPerProbe);
    float maxRayDist = _GRRPSceneTraceParams.x;
    float2 baseRand = RandomPair(id);

    float3 radAcc = 0.0;
    float nearAcc = 0.0;
    float3 dirAcc = 0.0;
    float lumaWeightAcc = 0.0;

    [loop]
    for (uint r = 0u; r < rayCount; r++)
    {
        float2 u = float2(
            frac(baseRand.x + r * 0.618033989),
            (r + frac(baseRand.y + r * 0.381966011)) / (float)rayCount);
        float2 lightSeed = RandomPair(id + uint2(137u + r * 31u, 283u + r * 53u));

        float3 dir;
        float3 rayOrigin;
        if (!foliage)
        {
            dir = DiffuseDirection(n, u);
            float ndotl = dot(dir, n);
            if (ndotl < 0.05)
                dir = normalize(dir + n * (0.05 - ndotl));
            rayOrigin = pos + n * screenBias;
        }
        else
        {
            bool backSide = u.x >= 0.5;
            float2 fu = float2(backSide ? (u.x - 0.5) * 2.0 : u.x * 2.0, u.y);
            float3 hemiNormal = backSide ? -n : n;
            dir = DiffuseDirection(hemiNormal, fu);
            rayOrigin = pos + hemiNormal * screenBias;
        }

        float nearHit;
        bool missed;
        float hitDist;
        float3 bounce = TraceBounceEx(rayOrigin, dir, lightSeed, maxRayDist, true, true, nearHit, missed, hitDist);
        bounce = GISanitizeRadiance(bounce);
        radAcc += bounce;
        nearAcc += nearHit;
        float lumaW = dot(bounce, float3(0.2126, 0.7152, 0.0722)) + 1e-4;
        dirAcc += dir * lumaW;
        lumaWeightAcc += lumaW;
    }

    float invRays = rcp((float)rayCount);
    float3 L0 = radAcc * invRays;
    float nearAvg = nearAcc * invRays;
    float3 L1Dir = lumaWeightAcc > 1e-5 ? (dirAcc / lumaWeightAcc) : (n * 0.5);
    _GIOutput[id] = float4(L0, nearAvg);
    _GISHOutput[id] = float4(L1Dir, 1.0);
}
#endif

#endif
