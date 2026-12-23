#ifndef GRRP_REFLECTION_TRACE_INCLUDED
#define GRRP_REFLECTION_TRACE_INCLUDED

// Specular reflections traced through the scene tracing API. One GGX-sampled ray per trace
// pixel: the screen first (lit image of the previous frame), then the scene (distance fields, or
// ray tracing proxies with GRRP_SCENE_TRACE_HARDWARE), then the environment. Temporal and
// spatial filters run at trace resolution; deferred lighting upsamples the result.

#include "Assets/GRRP/ShaderLibrary/Core.hlsl"
#include "Assets/GRRP/ShaderLibrary/Lighting.hlsl"
#include "Assets/GRRP/ShaderLibrary/TerrainTrace.hlsl"
#include "Assets/GRRP/ShaderLibrary/SceneTracing.hlsl"
#include "Assets/GRRP/ShaderLibrary/SceneHitLighting.hlsl"
#include "Assets/GRRP/ShaderLibrary/ScreenSpaceSampling.hlsl"

// _GRRPGBuffer1 is declared by ScreenTrace.hlsl.
Texture2D<float4> _GRRPGBuffer0, _GRRPGBuffer2;
Texture2D<float2> _GRRPVelocity;
Texture2D<float4> _ReflectionInput, _ReflectionPrevious;
RWTexture2D<float4> _ReflectionOutput;

float4 _ReflectionSize;    // trace width, height, 1 / width, 1 / height
float4 _ReflectionParams;  // max roughness, scene trace distance, screen trace distance, pixels per trace pixel
float4 _ReflectionTrace;   // screen steps, use screen, trace scene, frame index
float4 _ReflectionHistory; // jitter delta (uv), history weight, history valid
float _ReflectionScreenThickness;
// Debug view: 0 off, 1 hit source (red screen, green scene, blue environment), 2 traced radiance.
int _ReflectionDebug;

// Full resolution pixel a trace pixel stands for. At half resolution it rotates over the 2x2
// block every frame, so the temporal filter gathers all four.
uint2 ReflectionSourcePixel(uint2 id)
{
    if (_ReflectionParams.w < 1.5)
        return id;
    uint spacing = (uint)_ReflectionParams.w;
    return min(id * spacing + GRRPScreenReflectionPhase((uint)_ReflectionTrace.w, spacing),
        (uint2)_GRRPScreenSize.xy - 1u);
}

float2 ReflectionRandom(uint2 id)
{
    uint seed = id.x * 1973u + id.y * 9277u + (uint)_ReflectionTrace.w * 26699u;
    seed = (seed ^ 61u) ^ (seed >> 16u);
    seed *= 9u;
    seed ^= seed >> 4u;
    seed *= 0x27d4eb2du;
    seed ^= seed >> 15u;
    uint other = seed * 747796405u + 2891336453u;
    return float2(seed & 0xffffu, other >> 16u) / 65536.0;
}

// Visible normal sample of GGX (Heitz 2018) around n for the view direction v.
float3 SampleReflectionDirection(float3 n, float3 v, float alpha, float2 u)
{
    float3 up = abs(n.z) < 0.999 ? float3(0, 0, 1) : float3(1, 0, 0);
    float3 t = normalize(cross(up, n));
    float3 b = cross(n, t);
    float3 vLocal = float3(dot(v, t), dot(v, b), dot(v, n));
    float3 vh = normalize(float3(alpha * vLocal.x, alpha * vLocal.y, vLocal.z));
    float lensq = dot(vh.xy, vh.xy);
    float3 t1 = lensq > 0.0 ? float3(-vh.y, vh.x, 0.0) * rsqrt(lensq) : float3(1, 0, 0);
    float3 t2 = cross(vh, t1);
    float r = sqrt(u.x);
    float phi = 2.0 * PI * u.y;
    float p1 = r * cos(phi);
    float p2 = r * sin(phi);
    float s = 0.5 * (1.0 + vh.z);
    p2 = (1.0 - s) * sqrt(max(0.0, 1.0 - p1 * p1)) + s * p2;
    float3 nh = p1 * t1 + p2 * t2 + sqrt(max(0.0, 1.0 - p1 * p1 - p2 * p2)) * vh;
    float3 h = normalize(float3(alpha * nh.x, alpha * nh.y, max(0.0, nh.z)));
    float3 hWorld = h.x * t + h.y * b + h.z * n;
    float3 r3 = reflect(-v, hWorld);
    return dot(r3, n) > 0.0 ? r3 : reflect(-v, n);
}

// Radiance arriving along direction from beyond origin, and the distance it came from. source
// tells where it came from, for the debug view: (screen, scene, environment) weights.
float3 TraceReflection(float3 origin, float3 direction, float perceptualRoughness, float jitter, out float hitDistance, out float3 source)
{
    hitDistance = 0.0;
    source = float3(0.0, 0.0, 1.0);
    float3 radiance = 0.0;
    float screenWeight = 0.0;
    if (_ReflectionTrace.y > 0.5)
    {
        GRRPScreenHit screen;
        GRRPScreenTraceOptions options = GRRPScreenTraceDefaults((uint)_ReflectionTrace.x);
        options.minThickness = _ReflectionScreenThickness;
        options.frontFaces = true;
        if (GRRPTraceScreenLinear(origin, direction, _ReflectionParams.z, options, jitter, screen))
        {
            float4 history = GRRPScreenHistoryRadiance(screen);
            radiance = history.rgb;
            screenWeight = history.a;
            hitDistance = screen.distance;
        }
    }
    source = float3(screenWeight, 0.0, 1.0 - screenWeight);
    if (screenWeight >= 0.999)
        return radiance;

    float3 fallback = GRRPSampleEnvironment(direction, perceptualRoughness);
    float fallbackDistance = 0.0;
    if (_ReflectionTrace.z > 0.5)
    {
        float limit = _ReflectionParams.y;
        GRRPSceneHit hit = GRRPSceneTrace(origin, direction, limit);
        float closest = hit.valid ? hit.distance : limit;
        float terrainDistance;
        int tile = GRRPTraceTerrain(origin, direction, closest, false, terrainDistance);
        if (tile >= 0)
        {
            GRRPTerrain terrain = _GRRPTerrains[tile];
            GRRPTracedSurface surface = (GRRPTracedSurface)0;
            surface.position = origin + direction * terrainDistance;
            float2 uv = GRRPTerrainTraceUV(terrain, surface.position);
            surface.normal = GRRPTerrainTraceNormal(terrain, uv);
            surface.diffuse = _GITerrainAlbedo.SampleLevel(sampler_LinearClamp, float3(uv, terrain.heightSlice), 0).rgb;
            surface.footprint = GRRPPixelFootprint(surface.position - _GRRPCameraOrigin);
            fallback = GRRPTracedSurfaceRadiance(surface, direction);
            fallbackDistance = terrainDistance;
            source = float3(screenWeight, 1.0 - screenWeight, 0.0);
        }
        else if (hit.valid)
        {
            // Rays starting inside closed geometry and back faces of opaque surfaces carry no light.
            GRRPTracedSurface surface = GRRPTracedSurfaceFromHit(hit, origin, direction);
            bool backFace = !hit.twoSided && dot(hit.normal, direction) > 0.05;
            fallback = hit.inside || backFace ? 0.0 : GRRPTracedSurfaceRadiance(surface, direction);
            fallbackDistance = hit.distance;
            source = float3(screenWeight, 1.0 - screenWeight, 0.0);
        }
    }
    // Use the same blend for the denoising distance as for reflected radiance.
    hitDistance = lerp(fallbackDistance, hitDistance, screenWeight);
    return lerp(fallback, radiance, screenWeight);
}

bool ReflectionHasReceiver(float depth, float roughness, uint shadingModel)
{
    return depth > 0.0 && roughness <= _ReflectionParams.x &&
        shadingModel != GRRP_SHADING_UNLIT && shadingModel != GRRP_SHADING_NONE;
}

void ReflectionTraceKernel(uint2 id)
{
    if (any(id >= (uint2)_ReflectionSize.xy))
        return;
    uint2 pixel = ReflectionSourcePixel(id);
    float depth = _GRRPDepth[pixel];
    GBufferData g = GRRPDecodeGBuffer(_GRRPGBuffer0[pixel], _GRRPGBuffer1[pixel], _GRRPGBuffer2[pixel]);
    float roughness = 1.0 - g.smoothness;
    if (!ReflectionHasReceiver(depth, roughness, g.shadingModel))
    {
        _ReflectionOutput[id] = 0.0;
        return;
    }
    float2 uv = (pixel + 0.5) * _GRRPScreenSize.zw;
    float3 relative = GRRPReconstructCameraRelativePosition(uv, depth);
    float3 position = relative + _GRRPCameraOrigin;
    float3 V = -normalize(relative);
    float3 N = g.normalWS;
    float3 R = SampleReflectionDirection(N, V, max(roughness * roughness, 1e-3), ReflectionRandom(id));
    float footprint = GRRPPixelFootprint(relative);
    float3 origin = position + N * clamp(footprint * 1.5, 0.005, 0.1);
    float hitDistance;
    float3 source;
    float3 radiance = TraceReflection(origin, R, roughness, ReflectionRandom(id.yx + 17u).x, hitDistance, source);
    if (_ReflectionDebug == 1)
        radiance = source;
    radiance = isfinite(radiance) ? max(radiance, 0.0) : 0.0;
    hitDistance = isfinite(hitDistance) ? max(hitDistance, 0.0) : 0.0;
    _ReflectionOutput[id] = float4(radiance, hitDistance);
}

#endif
