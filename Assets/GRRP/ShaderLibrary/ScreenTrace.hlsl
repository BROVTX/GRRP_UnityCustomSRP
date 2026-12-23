#ifndef GRRP_SCREEN_TRACE_INCLUDED
#define GRRP_SCREEN_TRACE_INCLUDED

// Screen space ray marching against the depth hierarchy of the camera, bound by the camera's
// SceneTracing service. Part of the scene tracing API (SceneTracing.hlsl).

Texture2D<float> _GRRPDepth;
Texture2D<float4> _GRRPGBuffer1;
Texture2D<float2> _GRRPScreenDepthHierarchy;
int4 _GRRPScreenDepthConfig; // hierarchy width, height, levels (0 when unavailable)
// Perspective and orthographic world size of one pixel, per meter of distance and constant.
float2 _GRRPPixelFootprint;
// Lit color of the previous frame and its world to clip transform, for the radiance of screen hits.
Texture2D<float4> _GRRPScreenHistoryColor;
SamplerState sampler_GRRPScreenHistoryColor_LinearClamp;
float4x4 _GRRPScreenHistoryViewProj;
int _GRRPScreenHistoryValid;

// How a screen trace marches and what it accepts as a hit.
struct GRRPScreenTraceOptions
{
    uint steps;            // hierarchical march iterations
    float minThickness;    // minimum surface thickness in meters; about one pixel footprint otherwise
    bool frontFaces;       // skip samples whose surface does not face the ray
    // How far in front of a surface, relative to its depth, the ray may pass and still test it.
    // Generous for short diffuse rays; near zero for long rays that run along surfaces, which
    // otherwise spend their steps on every pixel of the surface beside them.
    float frontTolerance;
    // When true, only accept hits where the ray actually reaches or crosses behind raster depth
    // (reversed-Z: min(z0, z1) <= depths.x), eliminating false self-hits on camera-facing surfaces.
    bool requireBehindDepth;
};

GRRPScreenTraceOptions GRRPScreenTraceDefaults(uint steps)
{
    GRRPScreenTraceOptions options;
    options.steps = steps;
    options.minThickness = 0.0;
    options.frontFaces = false;
    options.frontTolerance = 0.015;
    options.requireBehindDepth = false;
    return options;
}

struct GRRPScreenHit
{
    float3 position;
    float distance;
    uint2 pixel;
};

float GRRPPixelFootprint(float3 relativePosition)
{
    return max(0.002, _GRRPPixelFootprint.y + length(relativePosition) * _GRRPPixelFootprint.x);
}

float2 GRRPScreenTracePixel(float4 clip)
{
    float2 ndc = clip.xy / clip.w;
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    return (ndc * 0.5 + 0.5) * _GRRPScreenSize.xy;
}

// Test whole depth intervals at coarse levels. At mip -1 use the original raster depth. A sample
// counts as hit when the ray passes it closer than the surface thickness (options).
bool GRRPTraceScreenEx(float3 origin, float3 direction, float maxDistance, GRRPScreenTraceOptions options, out GRRPScreenHit hit, out float clearedDistance)
{
    uint budget = options.steps;
    hit = (GRRPScreenHit)0;
    clearedDistance = 0.0;
    float distance = maxDistance;
    if (distance <= 0.04 || _GRRPScreenDepthConfig.z == 0)
        return false;

    float3 relative = origin - _GRRPCameraOrigin;
    float4 start = mul(_GRRPRelativeViewProj, float4(relative, 1.0));
    if (start.w <= 1e-4 || start.z > start.w)
        return false;
    float4 end = mul(_GRRPRelativeViewProj, float4(relative + direction * distance, 1.0));
    float endFraction = 1.0;
    if (end.w <= 1e-4 || end.z > end.w)
    {
        float nearLimit = (start.w - start.z) / max(1e-5, (start.w - start.z) - (end.w - end.z));
        float eyeLimit = (start.w - 1e-4) / max(1e-5, start.w - end.w);
        endFraction = saturate(min(nearLimit, eyeLimit) * 0.995);
        end = lerp(start, end, endFraction);
    }

    float2 pixel = GRRPScreenTracePixel(start);
    float2 projected = GRRPScreenTracePixel(end) - pixel;
    float lengthPixels = max(abs(projected.x), abs(projected.y));
    if (lengthPixels < 1.1)
    {
        // Ray heads nearly straight toward the camera inside the visible pixel (reversed-Z: larger z is closer).
        if (end.z / end.w > start.z / start.w)
            clearedDistance = distance * endFraction;
        return false;
    }

    float2 delta = projected / lengthPixels;
    float2 inverse = float2(delta.x < 0.0 ? -1.0 : 1.0, delta.y < 0.0 ? -1.0 : 1.0) / max(abs(delta), 1e-6);
    float2 a = (0.01 - pixel) * inverse;
    float2 b = (_GRRPScreenSize.xy - 0.01 - pixel) * inverse;
    float2 enter = min(a, b), exit = max(a, b);
    float t = max(1.0, max(enter.x, enter.y)) + 1e-3;
    float last = min(lengthPixels, min(exit.x, exit.y));
    float za = start.z / start.w;
    float slope = (end.z / end.w - za) / lengthPixels;
    int top = min(_GRRPScreenDepthConfig.z - 1, 5);
    int mip = min(top, 1);
    float openAirT = 0.0;
    bool openAirBlocked = false;
    [loop]
    for (uint i = 0; i < budget && t < last; i++)
    {
        float2 p = pixel + t * delta;
        int scale = 1 << (mip + 1);
        int2 dimensions = mip < 0 ? (int2)_GRRPScreenSize.xy : max(1, _GRRPScreenDepthConfig.xy >> max(0, mip));
        int2 cell = clamp((int2)floor(p / scale), 0, dimensions - 1);
        float2 lo = cell * scale;
        float2 hi = (cell + 1) * scale;
        hi.x = cell.x == dimensions.x - 1 ? _GRRPScreenSize.x : hi.x;
        hi.y = cell.y == dimensions.y - 1 ? _GRRPScreenSize.y : hi.y;
        float2 boundary = float2(delta.x < 0.0 ? lo.x : hi.x, delta.y < 0.0 ? lo.y : hi.y);
        float2 crossing = (boundary - pixel) * inverse;
        crossing.x = abs(delta.x) <= 1e-6 ? 1e8 : crossing.x;
        crossing.y = abs(delta.y) <= 1e-6 ? 1e8 : crossing.y;
        float next = min(last, max(t + 1e-3, min(crossing.x, crossing.y)));
        float z0 = za + slope * t;
        float z1 = za + slope * next;
        float2 depths;
        if (mip < 0)
            depths = _GRRPDepth[cell].xx;
        else
            depths = _GRRPScreenDepthHierarchy.Load(int3(cell, mip));
        float behind = max(abs(slope) * 1.5, depths.y * 0.015);
        float front = options.requireBehindDepth ? 0.0 : max(abs(slope) * 1.5, depths.y * options.frontTolerance);
        bool candidate = depths.y > 0.0 && depths.x <= max(z0, z1) + behind && depths.y >= min(z0, z1) - front;
        if (candidate && mip >= 0)
        {
            mip--;
            continue;
        }
        if (candidate)
        {
            bool crossedBehind = !options.requireBehindDepth || (min(z0, z1) <= depths.x);
            if (crossedBehind)
            {
                float3 position = GRRPReconstructCameraRelativePosition((cell + 0.5) * _GRRPScreenSize.zw, depths.x);
                float3 offset = position - relative;
                float along = dot(offset, direction);
                float thickness = max(clamp(GRRPPixelFootprint(position) * 1.45, 0.009, 0.15), options.minThickness);
                float3 residual = offset - direction * along;
                bool facing = !options.frontFaces || dot(GRRPDecodeNormal(_GRRPGBuffer1[cell].rg), direction) < -0.02;
                if (facing && along > max(0.02, thickness) && along < distance && dot(residual, residual) <= thickness * thickness)
                {
                    hit.position = position + _GRRPCameraOrigin;
                    hit.distance = along;
                    hit.pixel = (uint2)cell;
                    if (openAirT > 0.0)
                    {
                        float uHit = saturate(openAirT / lengthPixels);
                        float alphaHit = (uHit * start.w) / max(1e-5, lerp(end.w, start.w, uHit));
                        clearedDistance = min(along, distance * endFraction * alphaHit);
                    }
                    return true;
                }
            }
            if (!openAirBlocked)
            {
                // Reversed-Z: larger z is closer to camera. Staying strictly in front of raster depth is open air.
                if (min(z0, z1) > depths.x)
                    openAirT = next;
                else
                    openAirBlocked = true;
            }
        }
        else if (!openAirBlocked)
        {
            // Strictly in front of all depth occluders in this tile (reversed-Z: larger z is closer to camera).
            if (depths.y <= 0.0 || min(z0, z1) > depths.y)
                openAirT = next;
            else
                openAirBlocked = true;
        }
        t = next + 1e-3;
        mip = min(mip + 1, top);
    }
    if (openAirT > 0.0)
    {
        float u = saturate(openAirT / lengthPixels);
        float alpha = (u * start.w) / max(1e-5, lerp(end.w, start.w, u));
        clearedDistance = distance * endFraction * alpha;
    }
    return false;
}

bool GRRPTraceScreen(float3 origin, float3 direction, float maxDistance, GRRPScreenTraceOptions options, out GRRPScreenHit hit)
{
    float unusedCleared;
    return GRRPTraceScreenEx(origin, direction, maxDistance, options, hit, unusedCleared);
}

// View depth (clip w) of a camera relative position. Perspective projections only.
float GRRPScreenViewDepth(float3 relative)
{
    return dot(_GRRPRelativeViewProj[3], float4(relative, 1.0));
}

// Classic screen space ray march for long specular rays. The ray is projected once and walked
// in screen space with a constant pixel stride; its view depth is interpolated perspective
// correctly (1/w is linear in screen space) and compared to the depth buffer. The ray hits where
// it first passes behind a surface by less than the thickness, refined by a binary search.
// options.steps bounds the march, options.minThickness is the surface thickness in meters and
// options.frontFaces skips surfaces that do not face the ray. jitter in [0, 1) offsets the first
// step to hide stepping bands. Orthographic views return no hits.
bool GRRPTraceScreenLinear(float3 origin, float3 direction, float maxDistance, GRRPScreenTraceOptions options, float jitter, out GRRPScreenHit hit)
{
    hit = (GRRPScreenHit)0;
    float4 depthRow = _GRRPRelativeViewProj[3];
    if (maxDistance <= 0.01 || dot(abs(depthRow.xyz), 1.0) < 1e-6)
        return false;

    float3 p0 = origin - _GRRPCameraOrigin;
    float4 c0 = mul(_GRRPRelativeViewProj, float4(p0, 1.0));
    const float kNear = 0.05;
    if (c0.w <= kNear)
        return false;
    // Rays toward the camera stop before the near plane.
    float rayLength = maxDistance;
    float depthRate = dot(depthRow.xyz, direction);
    if (depthRate < 0.0)
        rayLength = min(rayLength, (kNear - c0.w) / depthRate);
    float4 c1 = mul(_GRRPRelativeViewProj, float4(p0 + direction * rayLength, 1.0));

    float2 s0 = GRRPScreenTracePixel(c0);
    float2 s1 = GRRPScreenTracePixel(c1);
    float k0 = 1.0 / c0.w, k1 = 1.0 / c1.w;
    float2 delta = s1 - s0;
    float pixels = max(abs(delta.x), abs(delta.y));
    if (pixels < 1.0)
        return false;

    // Part of the segment inside the screen.
    float2 size = _GRRPScreenSize.xy;
    float2 safeDelta = float2(abs(delta.x) > 1e-6 ? delta.x : 1e-6, abs(delta.y) > 1e-6 ? delta.y : 1e-6);
    float2 inverse = 1.0 / safeDelta;
    float2 a = (0.5 - s0) * inverse;
    float2 b = (size - 0.5 - s0) * inverse;
    float exit = min(1.0, min(max(a.x, b.x), max(a.y, b.y)));
    if (exit <= 0.0)
        return false;

    float stride = max(1.0, pixels * exit / max(1.0, (float)options.steps));
    float stepT = stride / pixels;
    float previousT = 0.0;
    float previousDepth = c0.w;
    float t = stepT * (1.0 + jitter);
    [loop]
    for (uint i = 0; i < options.steps && t <= exit; i++)
    {
        float rayDepth = 1.0 / lerp(k0, k1, t);
        int2 pixel = (int2)(s0 + delta * t);
        float deviceDepth = _GRRPDepth[pixel];
        if (deviceDepth > 0.0)
        {
            float2 uv = (pixel + 0.5) * _GRRPScreenSize.zw;
            float sceneDepth = GRRPScreenViewDepth(GRRPReconstructCameraRelativePosition(uv, deviceDepth));
            float behind = rayDepth - sceneDepth;
            float thickness = max(options.minThickness, abs(rayDepth - previousDepth) * 1.5);
            if (behind > 0.0 && behind < thickness)
            {
                // Refine to the first point behind the surface.
                float lo = previousT, hi = t;
                [unroll]
                for (int r = 0; r < 5; r++)
                {
                    float mid = 0.5 * (lo + hi);
                    int2 p = (int2)(s0 + delta * mid);
                    float d = _GRRPDepth[p];
                    float scene = d > 0.0 ? GRRPScreenViewDepth(GRRPReconstructCameraRelativePosition((p + 0.5) * _GRRPScreenSize.zw, d)) : 1e30;
                    if (1.0 / lerp(k0, k1, mid) > scene)
                        hi = mid;
                    else
                        lo = mid;
                }
                int2 refined = (int2)(s0 + delta * hi);
                float refinedDepth = _GRRPDepth[refined];
                if (refinedDepth > 0.0)
                {
                    pixel = refined;
                    deviceDepth = refinedDepth;
                }
                bool facing = !options.frontFaces || dot(GRRPDecodeNormal(_GRRPGBuffer1[pixel].rg), direction) < 0.0;
                if (facing)
                {
                    float3 position = GRRPReconstructCameraRelativePosition((pixel + 0.5) * _GRRPScreenSize.zw, deviceDepth);
                    hit.position = position + _GRRPCameraOrigin;
                    hit.distance = distance(position, p0);
                    hit.pixel = (uint2)pixel;
                    return true;
                }
            }
        }
        previousT = t;
        previousDepth = rayDepth;
        t += stepT;
    }
    return false;
}

bool GRRPTraceScreen(float3 origin, float3 direction, float maxDistance, uint budget, out GRRPScreenHit hit)
{
    return GRRPTraceScreen(origin, direction, maxDistance, GRRPScreenTraceDefaults(budget), hit);
}

// Lit color of a screen hit in the previous frame, and how much to trust it: zero when the hit
// left the previous view or no history exists, fading toward the screen edges.
float4 GRRPScreenHistoryRadiance(GRRPScreenHit hit)
{
    if (_GRRPScreenHistoryValid == 0)
        return 0.0;
    float4 clip = mul(_GRRPScreenHistoryViewProj, float4(hit.position, 1.0));
    if (clip.w <= 1e-4)
        return 0.0;
    float2 uv = clip.xy / clip.w * 0.5 + 0.5;
#if UNITY_UV_STARTS_AT_TOP
    uv.y = 1.0 - uv.y;
#endif
    if (any(uv <= 0.0) || any(uv >= 1.0))
        return 0.0;
    float2 edge = saturate(min(uv, 1.0 - uv) * 12.0);
    float3 color = _GRRPScreenHistoryColor.SampleLevel(sampler_GRRPScreenHistoryColor_LinearClamp, uv, 0).rgb;
    return float4(color, edge.x * edge.y);
}

#endif
