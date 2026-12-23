#ifndef GRRP_GI_SCENE_SOFTWARE_INCLUDED
#define GRRP_GI_SCENE_SOFTWARE_INCLUDED

// GI scene queries against mesh distance fields and clipmaps. Screen traces find visible hits
// first; the fields then confirm the ray up to them.

#include "Assets/GRRP/ShaderLibrary/DistanceFieldTrace.hlsl"

#define GI_SCENE_SCREEN_TRACES 1

GISceneHit GISceneTrace(float3 origin, float3 direction, float limit)
{
    GISceneHit hit = (GISceneHit)0;
    hit.owner = kGIUnknownOwner;
    float3 grid;
    int field = GRRPTraceDistanceField(origin, direction, limit, false, hit.distance, grid, hit.footprint,
        (_GIDebugMask & 8u) ? 0.0 : _SdfTraversal.x, (_GIDebugMask & 16u) ? 0u : 384u);
    if (field < 0)
        return hit;
    SdfSurface surface = _SdfSurfaces[field];
    hit.valid = true;
    hit.inside = hit.footprint < 0.0;
    hit.owner = (uint)surface.owner;
    hit.normal = GRRPDistanceFieldNormal(surface, grid, direction);
    hit.diffuse = _SdfMaterials[surface.fallbackMaterial].bounceAlbedo.rgb;
    SdfMaterial material = SdfMaterialAtHit(surface, grid);
    hit.emission = material.emission.rgb;
    hit.translucency = material.emission.a;
    hit.twoSided = material.albedo.w > 0.5;
    return hit;
}

bool GISceneOccluded(float3 origin, float3 direction, float distance)
{
    if (GRRPDistanceFieldOccludedCoarse(origin, direction, distance))
        return true;
    GIScreenHit screen;
    return GRRPTraceScreen(origin, direction, distance, 24u, screen);
}

#endif
