#ifndef GRRP_SCENE_HIT_LIGHTING_INCLUDED
#define GRRP_SCENE_HIT_LIGHTING_INCLUDED

// Direct lighting of a traced hit, part of the scene tracing API: emission, the main light with
// its shadow (shadow maps where they cover the hit, a scene occlusion ray elsewhere) and the sky
// through the ambient probe. Include after Lighting.hlsl and SceneTracing.hlsl.

struct GRRPTracedSurface
{
    float3 position;
    float3 normal;     // facing the incoming ray for two-sided surfaces
    float3 diffuse;
    float3 emission;
    float translucency;
    float footprint;   // world size of the hit sample
};

GRRPTracedSurface GRRPTracedSurfaceFromHit(GRRPSceneHit hit, float3 origin, float3 direction)
{
    GRRPTracedSurface surface;
    surface.position = origin + direction * hit.distance;
    surface.normal = hit.twoSided && dot(hit.normal, direction) > 0.0 ? -hit.normal : hit.normal;
    surface.diffuse = hit.diffuse;
    surface.emission = hit.emission;
    surface.translucency = hit.twoSided ? hit.translucency : 0.0;
    surface.footprint = max(hit.footprint, GRRPPixelFootprint(surface.position - _GRRPCameraOrigin));
    return surface;
}

// Radiance the surface sends back along -direction.
float3 GRRPTracedSurfaceRadiance(GRRPTracedSurface surface, float3 direction)
{
    float3 n = surface.normal;
    float3 L = _GRRPMainLightDirection.xyz;
    float cosine = dot(n, L);
    float response = lerp(saturate(cosine), saturate(-cosine), 0.5 * saturate(surface.translucency));
    float3 light = _GRRPMainLightColor.rgb * response;
    if (any(light > 0.0))
    {
        float3 incident = cosine >= 0.0 ? n : -n;
        float bias = clamp(surface.footprint * 0.3, 0.003, 0.06);
        bool covered = false;
        float visibility = GRRPMainLightShadow(surface.position + incident * surface.footprint, incident, L, covered);
        if (!covered)
            visibility = GRRPSceneOccluded(surface.position + incident * bias, L, 1e4) ? 0.0 : 1.0;
        light *= visibility;
    }
    return surface.emission + surface.diffuse * (light / PI + GRRPSampleSH(n));
}

#endif
