#ifndef GRRP_SCENE_TRACE_SOFTWARE_INCLUDED
#define GRRP_SCENE_TRACE_SOFTWARE_INCLUDED

// Scene tracing backend over mesh distance fields and the global distance field clipmaps.
// Included by SceneTracing.hlsl; screen traces should find visible hits first, the fields then
// confirm the ray up to them.

#include "Assets/GRRP/ShaderLibrary/DistanceFieldTrace.hlsl"

#define GRRP_SCENE_SCREEN_TRACES 1

GRRPSceneHit GRRPSceneTrace(float3 origin, float3 direction, float limit)
{
    GRRPSceneHit hit = (GRRPSceneHit)0;
    hit.owner = GRRP_SCENE_UNKNOWN_OWNER;
    float3 grid;
#if defined(GRRP_SCENE_TRACE_GI_FAST)
    const uint kPrimaryGlobalSteps = 96u;
#else
    const uint kPrimaryGlobalSteps = 384u;
#endif
    int field = GRRPTraceDistanceField(origin, direction, limit, false, hit.distance, grid, hit.footprint,
        (_GRRPSceneTraceFlags & GRRP_SCENE_TRACE_NO_MESH_FIELDS) ? 0.0 : _SdfTraversal.x,
        (_GRRPSceneTraceFlags & GRRP_SCENE_TRACE_NO_CLIPMAPS) ? 0u : kPrimaryGlobalSteps);
    if (field < 0)
        return hit;
    SdfSurface surface = _SdfSurfaces[field];
    hit.valid = true;
    hit.inside = hit.footprint < 0.0;
    hit.owner = (uint)surface.owner;
    hit.normal = GRRPDistanceFieldNormal(surface, grid, direction);
    SdfMaterial material = SdfMaterialAtHit(surface, grid);
#if defined(GRRP_SCENE_TRACE_SDF_BOUNCE_ALBEDO)
    hit.diffuse = material.bounceAlbedo.w > 0.5 ? material.bounceAlbedo.rgb :
        _SdfMaterials[surface.fallbackMaterial].bounceAlbedo.rgb;
#else
    hit.diffuse = material.albedo.rgb;
#endif
    hit.emission = material.emission.rgb;
    hit.translucency = material.emission.a;
    hit.twoSided = material.albedo.w > 0.5;
    return hit;
}

bool GRRPSceneOccluded(float3 origin, float3 direction, float distance)
{
#if defined(GRRP_SCENE_TRACE_GI_FAST)
    // Secondary diffuse bounce sky/sun occlusion: coarse global clipmap march avoids redundant
    // mesh-SDF BVH traversal and secondary screen traces.
    float occDist, occFootprint;
    float3 occGrid;
    return GRRPTraceDistanceField(origin, direction, distance, true, occDist, occGrid, occFootprint, 0.0, 48u) >= 0;
#else
    if (GRRPDistanceFieldOccludedCoarse(origin, direction, distance))
        return true;
    GRRPScreenHit screen;
    return GRRPTraceScreen(origin, direction, min(distance, _GRRPSceneTraceParams.y), 24u, screen);
#endif
}

#endif
