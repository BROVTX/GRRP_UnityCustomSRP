#ifndef GRRP_GI_SCENE_HARDWARE_INCLUDED
#define GRRP_GI_SCENE_HARDWARE_INCLUDED

// GI scene queries against triangles through inline ray queries. Triangles answer visibility
// exactly, so no screen trace precedes them; visible hits still reuse the G-buffer.

#include "Assets/GRRP/ShaderLibrary/RayTracing.hlsl"

#define GI_SCENE_SCREEN_TRACES 0

float _GIRayLength;

GISceneHit GISceneTrace(float3 origin, float3 direction, float limit)
{
    GISceneHit hit = (GISceneHit)0;
    hit.owner = kGIUnknownOwner;
    float start = GRRPRtRayStart(GIPixelFootprint(origin - _GRRPCameraOrigin));
    GRRPRtHit rt;
    if (!GRRPRtTraceClosest(origin, direction, start, min(limit, _GIRayLength), GRRP_RT_MASK_GI, rt))
        return hit;
    GRRPRtSurface surface = GRRPRtHitSurface(rt);
    hit.valid = true;
    hit.distance = rt.distance;
    hit.footprint = GIPixelFootprint(origin + direction * rt.distance - _GRRPCameraOrigin);
    hit.normal = surface.normal;
    hit.diffuse = surface.albedo;
    hit.emission = surface.emission;
    hit.translucency = surface.translucency;
    hit.twoSided = surface.twoSided;
    return hit;
}

bool GISceneOccluded(float3 origin, float3 direction, float distance)
{
    float blocker;
    return GRRPRtTraceOcclusion(origin, direction, GRRPRtSecondaryRayStart(), min(distance, _GIRayLength), GRRP_RT_MASK_GI, blocker);
}

#endif
