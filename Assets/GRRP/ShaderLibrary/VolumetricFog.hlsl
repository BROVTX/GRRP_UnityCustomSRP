#ifndef GRRP_VOLUMETRIC_FOG_INCLUDED
#define GRRP_VOLUMETRIC_FOG_INCLUDED

float4 _GRRPFogParams; // density per km, falloff in meters, start distance, camera far
float4 _GRRPFogColor; // scattering albedo, base height
float4 _GRRPFogSunParams; // anisotropy, ambient intensity
float4 _GRRPFogVolumeParams; // slices, integrated distance, orthographic, camera near
Texture2DArray<float4> _GRRPFogVolume;

void GRRPFogRay(float2 uv, out float3 origin, out float3 direction)
{
    float3 nearPosition = GRRPReconstructCameraRelativePosition(uv, UNITY_NEAR_CLIP_VALUE);
    float3 inner = GRRPReconstructCameraRelativePosition(uv, 0.5);
    if (_GRRPFogVolumeParams.z > 0.5)
    {
        direction = normalize(inner - nearPosition);
        origin = _GRRPCameraOrigin + nearPosition - direction * _GRRPFogVolumeParams.w;
    }
    else
    {
        direction = normalize(inner);
        origin = _GRRPCameraOrigin;
    }
}

float GRRPFogDensity(float y)
{
    return _GRRPFogParams.x * 0.001 * exp(clamp((_GRRPFogColor.w - y) / _GRRPFogParams.y, -60.0, 20.0));
}

float GRRPFogOpticalDepth(float y, float slope, float distance)
{
    float k = slope * distance / _GRRPFogParams.y;
    // Evaluating from the dense end keeps the exponential bounded even below the camera.
    float ratio = abs(k);
    float integral = ratio > 1e-3 ? (1.0 - exp(-ratio)) / ratio : 1.0 - 0.5 * ratio;
    return min(80.0, GRRPFogDensity(y + min(0.0, slope * distance)) * distance * integral);
}

float3 GRRPFogSun(float3 direction)
{
    float g = _GRRPFogSunParams.x;
    float theta = dot(direction, _GRRPMainLightDirection.xyz);
    float phase = (1.0 - g * g) / (4.0 * PI * pow(max(1e-4, 1.0 + g * g - 2.0 * g * theta), 1.5));
    return _GRRPFogColor.rgb * _GRRPMainLightColor.rgb * phase;
}

float3 GRRPFogAmbient()
{
    return _GRRPFogColor.rgb * GRRPSampleSH(float3(0, 1, 0)) * _GRRPFogSunParams.y;
}

float4 GRRPSampleFogVolume(float2 uv, float distance)
{
    float layer = sqrt(saturate(distance / _GRRPFogVolumeParams.y)) * _GRRPFogVolumeParams.x;
    float nearest = floor(layer);
    float4 a = nearest >= 1.0 ? _GRRPFogVolume.SampleLevel(sampler_LinearClamp, float3(uv, nearest - 1.0), 0) : float4(0, 0, 0, 1);
    float4 b = _GRRPFogVolume.SampleLevel(sampler_LinearClamp,
        float3(uv, min(nearest, _GRRPFogVolumeParams.x - 1.0)), 0);
    return lerp(a, b, frac(layer));
}

float3 GRRPApplyFog(float3 color, float3 position, float2 uv, bool sky, float opacity = 1.0)
{
    if (_GRRPFogParams.x <= 0.0)
        return color;
    float3 origin, direction;
    GRRPFogRay(uv, origin, direction);
    float distance = sky ? _GRRPFogParams.w : clamp(dot(position - origin, direction), 0.0, _GRRPFogParams.w);
    float start = max(0.0, _GRRPFogParams.z);
    if (distance <= start)
        return color;
    float end = _GRRPFogVolumeParams.x > 0.0 ? _GRRPFogVolumeParams.y : 0.0;
    float4 accum = float4(0, 0, 0, 1);
    if (end > start)
        accum = GRRPSampleFogVolume(uv, distance);
    start = max(start, end);
    if (distance > start)
    {
        float transmittance = exp(-GRRPFogOpticalDepth(origin.y + start * direction.y, direction.y, distance - start));
        accum.rgb += accum.a * (1.0 - transmittance) * (GRRPFogSun(direction) + GRRPFogAmbient());
        accum.a *= transmittance;
    }
    return color * accum.a + accum.rgb * opacity;
}

#endif
