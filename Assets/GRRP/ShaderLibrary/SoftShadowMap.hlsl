#ifndef GRRP_SOFT_SHADOW_MAP_INCLUDED
#define GRRP_SOFT_SHADOW_MAP_INCLUDED

#include "Assets/GRRP/ShaderLibrary/Shadows.hlsl"

#define GRRP_SOFT_SHADOW_SMRT 2.0

float4 _SoftShadowSampling; // blocker search radius, maximum penumbra, SMRT rays and steps
float4 _SoftShadowQuality; // blocker samples, PCSS penumbra samples, SMRT gap filling, PCSS penumbra offset

struct GRRPSoftShadowTile
{
    float2 texel;
    float2 receiverSlope;
    float reference;
    float texelWorld;
    float depthToWorld;
    float fade;
    int level;
    int2 origin;
    int2 limit;
    int2 centerPage;
    uint2 physical;
};

struct GRRPShadowBlockers
{
    float mean;
    float center;
    float nearest;
    float farthest;
};

void GRRPSoftShadowPlane(inout GRRPSoftShadowTile tile, float4x4 worldToShadow, float3 normal, float ySign)
{
    float3 z = worldToShadow[2].xyz;
    tile.depthToWorld = rcp(max(length(z), 1e-6));
    float3 axis = z * tile.depthToWorld;
    float facing = dot(normal, axis);
    float denom = facing >= 0.0 ? max(facing, 0.25) : min(facing, -0.25);
    float2 tilt = float2(dot(normal, normalize(worldToShadow[0].xyz)), ySign * dot(normal, normalize(worldToShadow[1].xyz)));
    tile.receiverSlope = clamp(-tilt / denom, -2.0, 2.0) * (tile.texelWorld / tile.depthToWorld);
}

bool GRRPSelectSoftShadowTile(float3 position, float3 normal, float3 light, out GRRPSoftShadowTile tile)
{
    tile = (GRRPSoftShadowTile)0;
    tile.level = -1;
    if (_GRRPShadowParams.z <= 0.0) return false;
    float distance = length(position - _GRRPVsmCamera.xyz);
    if (_GRRPShadowParams.y > 0.5)
    {
        if (distance >= _GRRPVsmCamera.w) return false;
        int count = (int)_GRRPVsmSelect.w;
        [loop]
        for (int level = GRRPVsmSelectLevel(distance, _GRRPVsmSelect); level < count; level++)
        {
            float4 info = _GRRPVsmLevels[level];
            float4x4 worldToShadow = _GRRPVsmMatrices[level];
            float2 center;
            if (!GRRPVsmReceiverInside(mul(worldToShadow, float4(position, 1.0)), info.w, center)) continue;

            float bias = info.z * _GRRPVsmParams.w * (1.0 - 0.5 * saturate(dot(normal, light)));
            float3 origin = position + normal * bias + light * (info.z * _GRRPVsmParams.z);
            float4 clip = mul(worldToShadow, float4(origin, 1.0));
            if (clip.z < 0.0 || clip.z > 1.0) continue;
            float2 texel = GRRPVsmTexelFromClip(clip) - 0.5;
            int2 centerPage = (int2)floor(texel + 0.5) >> GRRP_VSM_PAGE_SHIFT;
            float radius = 1.5 + max(_SoftShadowSampling.x, _SoftShadowSampling.y);
            int2 lo = (int2)floor(texel - radius) >> GRRP_VSM_PAGE_SHIFT;
            int2 hi = (int2)floor(texel + radius) >> GRRP_VSM_PAGE_SHIFT;
            uint2 p00, p10, p01, p11;
            if (!GRRPVsmResidentFootprint(level, lo, hi, (int2)info.xy, p00, p10, p01, p11)) continue;
            uint2 physical = centerPage.y != lo.y ? (centerPage.x != lo.x ? p11 : p01) :
                (centerPage.x != lo.x ? p10 : p00);

            tile.level = level;
            tile.origin = (int2)info.xy;
            tile.texel = texel;
            tile.reference = saturate(clip.z);
            tile.texelWorld = info.z;
            tile.centerPage = centerPage;
            tile.physical = physical;
            tile.fade = saturate(10.0 * (_GRRPVsmCamera.w - distance) / _GRRPVsmCamera.w);
            GRRPSoftShadowPlane(tile, worldToShadow, normal, -1.0);
            return true;
        }
        return false;
    }

    int cascade = GRRPSelectCascade(position);
    if (cascade < 0) return false;
    float3 coord = GRRPShadowCoord(position, normal, light, cascade);
    int2 size = (int2)_GRRPShadowAtlasSize.xy;
    int2 extent = _GRRPShadowParams.x > 1.5 ? size / 2 : size;
    tile.origin = int2(cascade & 1, cascade >> 1) * extent;
    tile.limit = tile.origin + extent - 1;
    tile.texel = coord.xy * _GRRPShadowAtlasSize.xy - 0.5;
    tile.reference = saturate(coord.z);
    tile.texelWorld = _GRRPCascadeData[cascade].x;
    tile.fade = 1.0;
    if (cascade == (int)_GRRPShadowParams.x - 1)
    {
        float3 delta = position - _GRRPCascadeSpheres[cascade].xyz;
        tile.fade = saturate((1.0 - dot(delta, delta) / _GRRPCascadeSpheres[cascade].w) * 5.0);
    }
    GRRPSoftShadowPlane(tile, _GRRPShadowMatrices[cascade], normal, 1.0);
    return all(tile.texel >= (float2)tile.origin - 0.5) && all(tile.texel <= (float2)tile.limit + 0.5);
}

bool GRRPReadSoftShadowDepth(GRRPSoftShadowTile tile, int2 texel, out float depth)
{
    depth = 0.0;
    if (tile.level < 0)
    {
        if (any(texel < tile.origin) || any(texel > tile.limit)) return false;
        depth = _GRRPShadowAtlas.Load(int3(texel, 0));
        return true;
    }
    if (any(texel < 0) || any(texel >= (int)GRRP_VSM_VIRTUAL_SIZE)) return false;
    int2 page = texel >> GRRP_VSM_PAGE_SHIFT;
    uint2 physical = tile.physical;
    if (any(page != tile.centerPage) && !GRRPVsmPhysicalPage((uint)tile.level, page, tile.origin, physical))
        return false;
    depth = asfloat(_GRRPVsmPool.Load(int3(physical + ((uint2)texel & (GRRP_VSM_PAGE_SIZE - 1u)), 0)));
    return true;
}

float GRRPShadowGap(GRRPSoftShadowTile tile, float stored, float reference)
{
#if UNITY_REVERSED_Z
    return (stored - reference) * tile.depthToWorld;
#else
    return (reference - stored) * tile.depthToWorld;
#endif
}

bool GRRPSoftShadowDepth(GRRPSoftShadowTile tile, float2 offset, out float clearance, out float travel)
{
    int2 pixel = (int2)floor(tile.texel + offset + 0.5);
    float reference = saturate(tile.reference + dot(float2(pixel) - tile.texel, tile.receiverSlope));
    float stored;
    bool valid = GRRPReadSoftShadowDepth(tile, pixel, stored);
    clearance = valid ? GRRPShadowGap(tile, stored, reference) : 0.0;
    travel = valid ? GRRPShadowGap(tile, stored, tile.reference) : 0.0;
    return valid;
}

bool GRRPSoftShadowTap(GRRPSoftShadowTile tile, float2 offset, out float distance)
{
    float travel;
    return GRRPSoftShadowDepth(tile, offset, distance, travel);
}

float GRRPContactShadow(GRRPSoftShadowTile tile)
{
    float2 f = frac(tile.texel);
    int2 base = (int2)floor(tile.texel);
    float sum = 0.0, weights = 0.0;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        int2 offset = int2(i & 1, i >> 1);
        float blocker;
        if (!GRRPSoftShadowTap(tile, float2(base + offset) - tile.texel, blocker)) continue;
        float2 b = lerp(1.0 - f, f, float2(offset));
        float w = b.x * b.y;
        sum += w * step(blocker, 0.0);
        weights += w;
    }
    return weights > 0.0 ? sum / weights : 1.0;
}

float2 GRRPNextShadowDisc(inout float2 direction, uint index, float invCount, float radialPhase)
{
    float radius = sqrt((index + radialPhase) * invCount);
    float2 samplePosition = direction * radius;
    const float2 goldenAngle = float2(-0.7373689, 0.6754903);
    direction = goldenAngle.x * direction + goldenAngle.y * float2(-direction.y, direction.x);
    return samplePosition;
}

GRRPShadowBlockers GRRPSearchShadowBlockers(GRRPSoftShadowTile tile, bool smrt, float2 direction, float radialPhase)
{
    GRRPShadowBlockers blockers = (GRRPShadowBlockers)0;
    float clearance, travel;
    GRRPSoftShadowDepth(tile, 0.0, clearance, travel);
    blockers.center = max(clearance, 0.0);
    float amount = blockers.center > 0.0 ? 1.0 : 0.0;
    float total = blockers.center;
    float tolerance = 0.35 * tile.texelWorld;
    blockers.farthest = blockers.center > tolerance ? max(travel, 0.0) : 0.0;
    blockers.nearest = blockers.farthest > 0.0 ? blockers.farthest : tile.depthToWorld;

    uint count = (uint)_SoftShadowQuality.x;
    float invCount = rcp((float)count);
    [loop]
    for (uint i = 0; i < count; i++)
    {
        float2 offset = GRRPNextShadowDisc(direction, i, invCount, radialPhase) * _SoftShadowSampling.x;
        if (GRRPSoftShadowDepth(tile, offset, clearance, travel) && clearance > 0.0)
        {
            total += clearance;
            amount += 1.0;
            if (smrt && clearance > tolerance && travel > tolerance)
            {
                blockers.nearest = min(blockers.nearest, travel);
                blockers.farthest = max(blockers.farthest, travel);
            }
        }
    }
    blockers.mean = total / max(amount, 1.0);
    return blockers;
}

float GRRPFilterPCSS(GRRPSoftShadowTile tile, float radius, float2 direction, float radialPhase)
{
    float sum = 0.0, valid = 0.0;
    uint count = (uint)_SoftShadowQuality.y;
    float invCount = rcp((float)count);
    [loop]
    for (uint i = 0; i < count; i++)
    {
        float2 offset = GRRPNextShadowDisc(direction, i, invCount, radialPhase) * radius;
        float distance;
        if (GRRPSoftShadowTap(tile, offset, distance))
        {
            sum += step(distance, 0.0);
            valid += 1.0;
        }
    }
    return valid > 0.0 ? sum / valid : GRRPContactShadow(tile);
}

bool GRRPReadSMRTBlocker(GRRPSoftShadowTile tile, float2 offset, float tolerance, out float travel)
{
    float clearance;
    bool valid = GRRPSoftShadowDepth(tile, offset, clearance, travel);
    travel = clearance > tolerance && travel > tolerance ? travel : 0.0;
    return valid;
}

bool GRRPFillSMRTGap(GRRPSoftShadowTile tile, float2 slope, float rayLimit, float nearest, float farthest, float ahead)
{
    float nearTolerance = max(0.75 * tile.texelWorld, 0.06 * nearest);
    float farTolerance = max(0.75 * tile.texelWorld, 0.06 * farthest);
    [branch]
    if (farthest - nearest <= nearTolerance + farTolerance) return false;

    float travel;
    float tolerance = 0.35 * tile.texelWorld;
    if (GRRPReadSMRTBlocker(tile, slope * min(nearest, rayLimit), tolerance, travel) && travel > 0.0)
    {
        if (abs(travel - nearest) <= nearTolerance) return true;
        // A layer seen ahead of the ray can be hidden by a farther layer at its intersection.
        if (abs(ahead - nearest) <= nearTolerance && abs(travel - farthest) <= farTolerance) return true;
    }
    return GRRPReadSMRTBlocker(tile, slope * min(farthest, rayLimit), tolerance, travel) &&
        travel > 0.0 && abs(travel - farthest) <= farTolerance;
}

float GRRPFilterSMRT(GRRPSoftShadowTile tile, GRRPShadowBlockers blockers, float sunTangent, float2 direction, float radialPhase)
{
    float end = min(tile.depthToWorld, blockers.farthest + max(0.25 * blockers.farthest, 4.0 * tile.texelWorld));
    float sunSlope = sunTangent / tile.texelWorld;
    float tolerance = 0.35 * tile.texelWorld;
    float gapFill = _SoftShadowQuality.z;
    uint rays = (uint)_SoftShadowSampling.z;
    uint steps = (uint)_SoftShadowSampling.w;
    float invRays = rcp((float)rays), invSteps = rcp((float)steps);
    float visible = 0.0, validRays = 0.0;
    [loop]
    for (uint r = 0; r < rays; r++)
    {
        float phase = frac(radialPhase + r * 0.618033989);
        float2 slope = GRRPNextShadowDisc(direction, r, invRays, radialPhase) * sunSlope;
        float rayLimit = _SoftShadowSampling.y / max(length(slope), 1e-5);
        bool occluded = false;
        bool valid = true;
        float previous = 0.0;
        float nearest = blockers.nearest, farthest = blockers.farthest;
        float anchor = blockers.center > 0.0 ? clamp(blockers.center, nearest, farthest) : 0.5 * (nearest + farthest);
        float ahead = tile.depthToWorld;
        [loop]
        for (uint s = 0; s < steps; s++)
        {
            float fraction = (s + 1.0) * invSteps;
            float next = end * fraction * fraction;
            float sampleTravel = anchor >= previous && anchor <= next ? anchor : lerp(previous, next, lerp(0.35, 0.65, phase));
            float travel;
            if (!GRRPReadSMRTBlocker(tile, slope * min(sampleTravel, rayLimit), tolerance, travel))
            {
                valid = false;
                break;
            }
            // Test the represented blocker against this segment of the cone ray.
            // A blocker behind the ray's current segment must not cast into it.
            if (travel > 0.0)
            {
                if (travel >= previous - tolerance && travel <= next + tolerance)
                {
                    occluded = true;
                    break;
                }
                nearest = min(nearest, travel);
                farthest = max(farthest, travel);
                if (travel > next)
                {
                    ahead = min(ahead, travel);
                    anchor = travel;
                }
            }
            previous = next;
        }
        if (valid)
        {
            validRays += 1;
            if (occluded) continue;
            float rayVisibility = 1.0;
            [branch]
            if (gapFill > 0.0)
            {
                if (GRRPFillSMRTGap(tile, slope, rayLimit, nearest, farthest, ahead))
                    rayVisibility -= gapFill;
            }
            visible += rayVisibility;
        }
    }
    return validRays > 0.0 ? visible / validRays : GRRPContactShadow(tile);
}

float2 GRRPEvaluateSoftShadow(GRRPSoftShadowTile tile, float mode, float sunTangent, float2 jitter)
{
    float2 rotation;
    sincos(2.0 * PI * jitter.x, rotation.y, rotation.x);
    bool smrt = mode == GRRP_SOFT_SHADOW_SMRT && tile.level >= 0;
    GRRPShadowBlockers blockers = (GRRPShadowBlockers)0;
    if (sunTangent > 0.0)
        blockers = GRRPSearchShadowBlockers(tile, smrt, rotation, jitter.y);
    float pcssOffset = smrt ? 0.0 : _SoftShadowQuality.w;
    float meanBlocker = max(0.0, blockers.mean - pcssOffset);
    float centerBlocker = max(0.0, blockers.center - pcssOffset);
    float radius = min(_SoftShadowSampling.y, (smrt ? blockers.farthest : meanBlocker) * sunTangent / tile.texelWorld);
    float blocker = meanBlocker;
    float shadow;
    if (radius < 0.75 || (blockers.center > 0.0 && centerBlocker * sunTangent < 0.6 * tile.texelWorld))
    {
        shadow = GRRPContactShadow(tile);
        if (blockers.center > 0.0) blocker = centerBlocker;
    }
    else if (smrt)
        shadow = GRRPFilterSMRT(tile, blockers, sunTangent, rotation, jitter.y);
    else
        shadow = GRRPFilterPCSS(tile, radius, float2(-rotation.y, rotation.x), frac(jitter.y + 0.71));
    return float2(lerp(1.0, shadow, _GRRPShadowParams.z * tile.fade), blocker);
}

#endif
