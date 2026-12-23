#ifndef GRRP_CLOUD_LAYER_INCLUDED
#define GRRP_CLOUD_LAYER_INCLUDED

// Volumetric cloud layer shared by the cloud renderer and deferred lighting. The layer is a
// spherical shell around the earth below the camera, so distant clouds sink toward the horizon.
// Heights are world y; the earth center lies below the camera.

#define GRRP_CLOUD_EARTH_RADIUS 6360000.0

float4 _GRRPCloudLayer;        // base altitude, top altitude, max distance, unused
float4 _GRRPCloudFlags;        // composite enabled, shadows enabled, sky light factor, unused
float4 _GRRPCloudShadowParams; // shadow origin x, shadow origin z, shadow extent, shadow strength
Texture2D<float4> _GRRPCloudTexture;
Texture2D<float> _GRRPCloudShadow;
SamplerState sampler_GRRPCloudLinearClamp;

// Distances along a ray from radius r0 with vertical direction cosine mu to a sphere of radius
// r: near and far, or negative when it misses. Written to avoid cancellation of earth sized values.
float2 GRRPCloudSphere(float r0, float mu, float r)
{
    float rmu = r0 * mu;
    float discriminant = (r - r0) * (r + r0) + rmu * rmu;
    if (discriminant < 0.0)
        return -1.0;
    float s = sqrt(discriminant);
    return float2(-rmu - s, -rmu + s);
}

// Segment of a camera ray inside the layer, clamped to the max distance.
bool GRRPCloudRange(float3 direction, out float t0, out float t1)
{
    float cameraHeight = _WorldSpaceCameraPos.y;
    float base = _GRRPCloudLayer.x;
    float top = _GRRPCloudLayer.y;
    float r0 = GRRP_CLOUD_EARTH_RADIUS + cameraHeight;
    float2 inner = GRRPCloudSphere(r0, direction.y, GRRP_CLOUD_EARTH_RADIUS + base);
    float2 outer = GRRPCloudSphere(r0, direction.y, GRRP_CLOUD_EARTH_RADIUS + top);
    if (cameraHeight < base)
    {
        t0 = inner.y;
        t1 = outer.y;
    }
    else if (cameraHeight > top)
    {
        t0 = outer.x;
        t1 = inner.x > 0.0 ? inner.x : outer.y;
    }
    else
    {
        t0 = 0.0;
        t1 = inner.x > 0.0 ? inner.x : outer.y;
    }
    t0 = max(t0, 0.0);
    t1 = min(t1, _GRRPCloudLayer.z);
    return t1 > t0;
}

// Height of a camera relative point within the layer, 0 at the base and 1 at the top.
float GRRPCloudHeightFraction(float3 relative)
{
    float3 fromCenter = relative + float3(0.0, GRRP_CLOUD_EARTH_RADIUS + _WorldSpaceCameraPos.y, 0.0);
    float altitude = length(fromCenter) - GRRP_CLOUD_EARTH_RADIUS;
    return saturate((altitude - _GRRPCloudLayer.x) / max(_GRRPCloudLayer.y - _GRRPCloudLayer.x, 1.0));
}

// Fraction of the main light passing the clouds above a world position.
float GRRPCloudShadow(float3 positionWS, float3 lightDirection)
{
    if (_GRRPCloudFlags.y <= 0.0)
        return 1.0;
    float rise = max(lightDirection.y, 0.05);
    float3 atBase = positionWS + lightDirection * max(_GRRPCloudLayer.x - positionWS.y, 0.0) / rise;
    float2 uv = (atBase.xz - _GRRPCloudShadowParams.xy) / _GRRPCloudShadowParams.z + 0.5;
    float edge = saturate(min(min(uv.x, uv.y), min(1.0 - uv.x, 1.0 - uv.y)) * 20.0);
    float transmittance = _GRRPCloudShadow.SampleLevel(sampler_GRRPCloudLinearClamp, saturate(uv), 0);
    return lerp(1.0, lerp(1.0, transmittance, edge), _GRRPCloudShadowParams.w);
}

// Scale of the sky light reaching the scene under the clouds.
float GRRPCloudSkyLight()
{
    return _GRRPCloudFlags.y > 0.0 ? _GRRPCloudFlags.z : 1.0;
}

// Composites the clouds in front of a surface at distance along direction from the camera.
float3 GRRPApplyClouds(float3 color, float3 direction, float distance, float2 uv)
{
    if (_GRRPCloudFlags.x <= 0.0)
        return color;
    float t0, t1;
    if (!GRRPCloudRange(direction, t0, t1) || t0 >= distance)
        return color;
    float4 clouds = _GRRPCloudTexture.SampleLevel(sampler_GRRPCloudLinearClamp, uv, 0);
    return color * clouds.a + clouds.rgb;
}

#endif
