#ifndef GRRP_SOFTWARE_RASTER_SELECTION_INCLUDED
#define GRRP_SOFTWARE_RASTER_SELECTION_INCLUDED

bool ShouldRasterInSoftware(float3 center, float radius, uint triangleCount, float threshold)
{
    // Approximate the average edge extent from the projected cluster diameter and triangle
    // density. The raster group checks the actual triangles before committing to compute.
    float4 clip = mul(_ViewProj, float4(center, 1.0));
    float wMin = clip.w - radius * length(_ViewProj[3].xyz);
    float nearExtent = radius * length(_ViewProj[3].xyz - _ViewProj[2].xyz);
    if (wMin <= 0.0 || clip.w - clip.z <= nearExtent)
        return false;

    float2 ndc = clip.xy / clip.w;
    float2 diameter = radius / wMin * _ViewportSize.xy * float2(
        length(_ViewProj[0].xyz - ndc.x * _ViewProj[3].xyz),
        length(_ViewProj[1].xyz - ndc.y * _ViewProj[3].xyz));
    float estimatedExtent = max(diameter.x, diameter.y) * rsqrt(max(1.0, (float)triangleCount));
    return estimatedExtent <= threshold;
}

#endif
