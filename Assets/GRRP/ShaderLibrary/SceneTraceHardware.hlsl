#ifndef GRRP_SCENE_TRACE_HARDWARE_INCLUDED
#define GRRP_SCENE_TRACE_HARDWARE_INCLUDED

// Scene tracing backend over the hardware ray tracing acceleration structure through inline ray
// queries (proxies or direct source meshes). Included by SceneTracing.hlsl; the compute shader
// needs #pragma require inlineraytracing and #pragma use_dxc.

#include "Assets/GRRP/ShaderLibrary/RayTracing.hlsl"

#define GRRP_SCENE_SCREEN_TRACES 0

GRRPSceneHit GRRPSceneTraceHardwareEx(float3 origin, float3 direction, float tMin, float limit, float nearProxyBackfaceWindow)
{
    GRRPSceneHit hit = (GRRPSceneHit)0;
    hit.owner = GRRP_SCENE_UNKNOWN_OWNER;
    float maxDist = min(limit, _GRRPSceneTraceParams.x);
    GRRPRtHit rt;
    if (!GRRPRtTraceClosest(origin, direction, tMin, maxDist, GRRP_RT_MASK_GI, rt))
        return hit;
#if defined(GRRP_SCENE_TRACE_RT_BOUNCE_ALBEDO)
    GRRPRtSurface surface = GRRPRtHitSurface(rt, true);
#else
    GRRPRtSurface surface = GRRPRtHitSurface(rt);
#endif
    // In Proxies mode, a simplified proxy can protrude slightly past the rasterized G-buffer
    // surface so a leaving ray hits the inside backface of its own proxy shell. Skip that single
    // near backface once. In SourceMeshes mode the BVH matches the rasterized mesh directly.
    if (!GRRPRtUsesSourceMeshes() && nearProxyBackfaceWindow > 0.0 && !surface.twoSided &&
        dot(surface.normal, direction) > 0.05 && rt.distance < nearProxyBackfaceWindow)
    {
        float retryMin = rt.distance + 0.008;
        if (!GRRPRtTraceClosest(origin, direction, retryMin, maxDist, GRRP_RT_MASK_GI, rt))
            return hit;
#if defined(GRRP_SCENE_TRACE_RT_BOUNCE_ALBEDO)
        surface = GRRPRtHitSurface(rt, true);
#else
        surface = GRRPRtHitSurface(rt);
#endif
    }
    hit.valid = true;
    hit.distance = rt.distance;
    hit.footprint = GRRPPixelFootprint(origin + direction * rt.distance - _GRRPCameraOrigin);
    hit.normal = surface.normal;
    hit.diffuse = surface.albedo;
    hit.emission = surface.emission;
    hit.translucency = surface.translucency;
    hit.twoSided = surface.twoSided;
    return hit;
}

GRRPSceneHit GRRPSceneTrace(float3 origin, float3 direction, float limit)
{
    float start = GRRPRtRayStart(GRRPPixelFootprint(origin - _GRRPCameraOrigin));
    return GRRPSceneTraceHardwareEx(origin, direction, start, limit, 0.0);
}

bool GRRPSceneOccluded(float3 origin, float3 direction, float distance)
{
    return GRRPRtTraceAnyHit(origin, direction, GRRPRtSecondaryRayStart(), min(distance, _GRRPSceneTraceParams.x), GRRP_RT_MASK_GI);
}

#endif
