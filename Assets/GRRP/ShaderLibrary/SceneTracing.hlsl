#ifndef GRRP_SCENE_TRACING_INCLUDED
#define GRRP_SCENE_TRACING_INCLUDED

// Scene tracing API shared by every effect that casts rays into the scene (GI, reflections and
// custom effects). The camera's SceneTracing service prepares the scene representations once
// per frame and binds them (SceneTracing.Bind on the C# side); effects only call:
//
//   GRRPSceneHit GRRPSceneTrace(origin, direction, maxDistance)   closest hit with surface data
//   bool GRRPSceneOccluded(origin, direction, distance)           any hit
//   bool GRRPTraceScreen(origin, direction, maxDistance, options, out GRRPScreenHit)
//        hierarchical march for short diffuse rays (GRRPScreenTraceDefaults(steps))
//   bool GRRPTraceScreenLinear(origin, direction, maxDistance, options, jitter, out GRRPScreenHit)
//        constant stride march for long specular rays
//   float3 GRRPScreenHistoryRadiance(GRRPScreenHit hit)           lit color of a screen hit
//
// The backend is chosen at compile time: distance fields by default, ray tracing proxies when
// GRRP_SCENE_TRACE_HARDWARE is defined before including. GRRP_SCENE_SCREEN_TRACES tells whether
// screen traces should run before the scene trace (the distance field backend cannot resolve
// small visible detail on its own).

#include "Assets/GRRP/ShaderLibrary/ScreenTrace.hlsl"

#define GRRP_SCENE_UNKNOWN_OWNER 0xffffffffu
#define GRRP_SCENE_TRACE_NO_MESH_FIELDS 1u
#define GRRP_SCENE_TRACE_NO_CLIPMAPS 2u

// x: maximum hardware ray length, y: screen trace distance of occlusion queries.
float4 _GRRPSceneTraceParams;
// GRRP_SCENE_TRACE_* bits that disable parts of the software scene, for profiling.
uint _GRRPSceneTraceFlags;

struct GRRPSceneHit
{
    bool valid;
    bool inside;       // the ray started inside a closed surface
    float distance;
    float footprint;   // world size of the hit sample
    uint owner;        // visibility buffer owner, or GRRP_SCENE_UNKNOWN_OWNER
    float3 normal;
    float3 diffuse;
    float3 emission;
    float translucency;
    bool twoSided;
};

#if defined(GRRP_SCENE_TRACE_HARDWARE)
#include "Assets/GRRP/ShaderLibrary/SceneTraceHardware.hlsl"
#else
#include "Assets/GRRP/ShaderLibrary/SceneTraceSoftware.hlsl"
#endif

#endif
