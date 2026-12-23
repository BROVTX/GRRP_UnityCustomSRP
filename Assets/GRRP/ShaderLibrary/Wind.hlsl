#ifndef GRRP_WIND_INCLUDED
#define GRRP_WIND_INCLUDED

// Public global wind getters usable from any GRRP shader that includes Core.hlsl.
// Populated per-frame from the active Environment/Wind VolumeComponent.
//   _GRRPWindParams0: x = globalStrength, y = globalSpeed, z = globalTurbulence, w = maxDistance (0 = infinite)
//   _GRRPWindParams1: x = worldDirX, y = worldDirZ, z = time, w = prevTime
#if defined(GRRP_CORE_INCLUDED)
float2 GRRPGetWindDirectionXZ() { return _GRRPWindParams1.xy; }
float3 GRRPGetWindDirectionWS() { return float3(_GRRPWindParams1.x, 0.0, _GRRPWindParams1.y); }
float GRRPGetWindStrength()     { return _GRRPWindParams0.x; }
float GRRPGetWindSpeed()        { return _GRRPWindParams0.y; }
float GRRPGetWindTurbulence()   { return _GRRPWindParams0.z; }
float GRRPGetWindMaxDistance()  { return _GRRPWindParams0.w; }
float GRRPGetWindTime()         { return _GRRPWindParams1.z; }
float GRRPGetPrevWindTime()     { return _GRRPWindParams1.w; }
#endif

// Deterministic per-instance spatial phase in [0, 1] so thousands of trees/bushes sway out of phase
// without needing duplicate mesh variants or dynamic buffers.
float GRRPWindInstancePhase(float3 worldPos, float phaseSpread)
{
    if (phaseSpread <= 1e-4)
        return 0.0;
    float h = frac(sin(dot(floor(worldPos.xz * 0.5), float2(127.1, 311.7))) * 43758.5453);
    return h * saturate(phaseSpread);
}

// Evaluates fallback vertex wind mask in [0, 1] when not using baked RGBA wind data.
// maskMode: 0 = normalized local height (auto Y), 1 = vertex color R, 2 = UV.y, 3 = baked RGBA
float GRRPWindMask(float3 posOS, float2 uv0, float4 color, float boundsMinY, float boundsHeight, float maskMode)
{
    if (maskMode > 2.5)
        return saturate(color.r);
    if (maskMode > 1.5)
        return saturate(uv0.y);
    if (maskMode > 0.5)
        return saturate(color.r);
    return saturate((posOS.y - boundsMinY) / max(boundsHeight, 0.01));
}

// Converts a world-space displacement vector into object space using the exact 3x3 inverse of
// the instance's object-to-world rows (m0, m1, m2), supporting arbitrary rotation, non-uniform scale,
// and negative/mirrored scale.
float3 GRRPWorldToObjectVector(float4 m0, float4 m1, float4 m2, float3 vecWS)
{
    float3 a = float3(m0.x, m1.x, m2.x);
    float3 b = float3(m0.y, m1.y, m2.y);
    float3 c = float3(m0.z, m1.z, m2.z);
    float3 bxC = cross(b, c);
    float det = dot(a, bxC);
    if (abs(det) < 1e-12)
        return float3(0.0, 0.0, 0.0);
    return float3(dot(bxC, vecWS), dot(cross(c, a), vecWS), dot(cross(a, b), vecWS)) / det;
}

// Zero-inflation 3-layer wind offset in WORLD SPACE (strict HLSL 2021):
//   - Wind direction and travelling gust waves are evaluated in world space so every tree/bush/grass
//     sways in the same world direction regardless of object rotation or scale.
//   - When bakedData is present (R=MainBend, G=BranchBend, B=LeafFlutter, A=IslandPhase):
//       1) Primary trunk/stem sway driven by R
//       2) Secondary coherent branch sway driven by G (zero thickness distortion)
//       3) Leaf-only coherent flutter driven by B (strictly 0 on wood/branches) & per-island phase A
//   - When unbaked (bakedData == 0):
//       Falls back to mask without pushing along normalOS, preventing branch inflation.
float3 GRRPComputeWindOffsetWS(
    float3 posWS,
    float mask,
    float4 bakedData,
    float time,
    float phase,
    float strength,
    float speed,
    float turbulence,
    float2 windDirXZ)
{
    if (strength <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    bool hasBaked = dot(bakedData, float4(1.0, 1.0, 1.0, 1.0)) > 1e-4;
    float mainBend = hasBaked ? bakedData.r : (mask * mask);
    float branchBend = hasBaked ? bakedData.g : 0.0;
    float leafFlutter = hasBaked ? bakedData.b : (mask * 0.35);
    float islandPhase = hasBaked ? bakedData.a : 0.0;

    if (mainBend + branchBend + leafFlutter <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float dirLen = length(windDirXZ);
    float2 dir = dirLen > 1e-5 ? (windDirXZ / dirLen) : float2(1.0, 0.0);
    float2 perp = float2(-dir.y, dir.x);

    float t = time * speed;
    float phaseRad = phase * 6.2831853;
    float islandRad = islandPhase * 6.2831853;
    float alongWind = dot(posWS.xz, dir);

    // 1. Primary whole-plant / trunk sway with travelling world-space gust wave
    float primaryPhase = t - alongWind * 0.25 + phaseRad;
    float gust = 0.65 + 0.35 * sin(t * 0.37 - alongWind * 0.08 + phaseRad * 0.5);
    float sway = (sin(primaryPhase) + 0.32 * sin(primaryPhase * 2.07 + 1.1)) * gust;
    float side = sin(primaryPhase * 0.79 + 1.7) * 0.22 * gust;

    float3 dispWS = float3(dir.x * sway + perp.x * side, 0.0, dir.y * sway + perp.y * side) * (strength * mainBend);

    // 2. Secondary branch sway (100% continuous across submeshes & LODs — no per-island phase jump)
    if (branchBend > 1e-5)
    {
        float branchPhase = t * 1.45 - alongWind * 0.55 + phaseRad;
        float bWave = sin(branchPhase) * gust;
        float bSide = cos(branchPhase * 0.87 + 0.9) * 0.45 * gust;
        float bLift = sin(branchPhase * 1.15 + 0.5) * 0.18 * gust;
        dispWS += float3(dir.x * bWave + perp.x * bSide, bLift, dir.y * bWave + perp.y * bSide) * (strength * 0.45 * branchBend);
    }

    // Arc-length drop so trunks and stems bend naturally instead of stretching vertically.
    float horizSq = dot(dispWS.xz, dispWS.xz);
    dispWS.y -= min(horizSq * 0.22, strength * (mainBend + branchBend * 0.5) * 0.32);

    // 3. Leaf / tip flutter (strictly 0 on baked wood/branches; coherent per leaf island)
    if (turbulence > 1e-5 && leafFlutter > 1e-5)
    {
        float flutterArg = hasBaked
            ? (t * 3.8 + phaseRad * 2.0 + islandRad * 3.0)
            : (t * 3.2 - alongWind * 0.85 + phaseRad * 2.0);
        float f1 = sin(flutterArg);
        float f2 = cos(flutterArg * 1.37 + islandRad);
        float3 flutterAxis = float3(perp.x * f1 + dir.x * (0.45 * f2), 0.35 * f2, perp.y * f1 + dir.y * (0.45 * f2));
        dispWS += flutterAxis * (strength * turbulence * 0.22 * leafFlutter);
    }

    return dispWS;
}

// Shared entry point for native Mesh Shaders (MSCluster/MSClusterMasked), Software Rasterizer,
// and Visibility Buffer resolve/motion vectors so all stages match bit-for-bit.
//   wpoParams0:  x = materialStrength, y = materialSpeed, z = materialTurbulence, w = maskMode (3 = baked RGBA)
//   wpoParams1:  x = phaseSpread, yzw = reserved
//   globalWind0: x = globalStrength, y = globalSpeed, z = globalTurbulence, w = maxDistance (0 = infinite)
//   globalWind1: x = worldDirX, y = worldDirZ, z = time, w = prevTime
// Evaluates world-space WPO in a shared root frame so expanded GRRPAssembly parts
// (Megaplants) use the root plant's world position (phase/fade) and root AABB height,
// matching the assembly proxy mesh bit-for-bit across the assembly switch distance.
float3 GRRPEvaluateMaterialWPOInFrame(
    float3 posOS,
    float3 normalOS,
    float2 uv0,
    float4 color,
    float3 rootAabbMin,
    float3 rootAabbMax,
    float4 m0,
    float4 m1,
    float4 m2,
    float4 rootM0,
    float4 rootM1,
    float4 rootM2,
    bool useRootHeight,
    float3 viewPos,
    float4 wpoParams0,
    float4 wpoParams1,
    float4 globalWind0,
    float4 globalWind1,
    float time,
    float maxDistanceOverride)
{
    float strength = wpoParams0.x * globalWind0.x;
    if (strength <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float3 rootWorldPos = float3(rootM0.w, rootM1.w, rootM2.w);
    float maxDist = globalWind0.w;
    if (maxDistanceOverride > 0.0)
        maxDist = maxDist > 0.0 ? min(maxDist, maxDistanceOverride) : maxDistanceOverride;

    if (maxDist > 0.0)
    {
        float3 d = rootWorldPos - viewPos;
        float distSq = dot(d, d);
        if (distSq >= maxDist * maxDist)
            return float3(0.0, 0.0, 0.0);
        float dist = sqrt(distSq);
        float fade = saturate((maxDist - dist) / max(maxDist * 0.25, 1.0));
        strength *= fade;
    }

    float3 posWS = float3(
        dot(m0.xyz, posOS) + m0.w,
        dot(m1.xyz, posOS) + m1.w,
        dot(m2.xyz, posOS) + m2.w);

    float3 maskPos = posOS;
    if (useRootHeight)
        maskPos = GRRPWorldToObjectVector(rootM0, rootM1, rootM2, posWS - rootWorldPos);

    float maskMode = wpoParams0.w;
    float boundsHeight = max(rootAabbMax.y - rootAabbMin.y, 0.01);
    float mask = GRRPWindMask(maskPos, uv0, color, rootAabbMin.y, boundsHeight, maskMode);
    float4 bakedData = (maskMode > 2.5) ? color : float4(0.0, 0.0, 0.0, 0.0);
    float phase = GRRPWindInstancePhase(rootWorldPos, wpoParams1.x);

    float3 dispWS = GRRPComputeWindOffsetWS(
        posWS, mask, bakedData,
        time, phase,
        strength, wpoParams0.y * globalWind0.y, wpoParams0.z * globalWind0.z,
        globalWind1.xy);

    return GRRPWorldToObjectVector(m0, m1, m2, dispWS);
}

float3 GRRPEvaluateMaterialWPO(
    float3 posOS,
    float3 normalOS,
    float2 uv0,
    float4 color,
    float3 aabbMin,
    float3 aabbMax,
    float4 m0,
    float4 m1,
    float4 m2,
    float3 viewPos,
    float4 wpoParams0,
    float4 wpoParams1,
    float4 globalWind0,
    float4 globalWind1,
    float time,
    float maxDistanceOverride)
{
    return GRRPEvaluateMaterialWPOInFrame(
        posOS, normalOS, uv0, color,
        aabbMin, aabbMax,
        m0, m1, m2,
        m0, m1, m2, false,
        viewPos, wpoParams0, wpoParams1,
        globalWind0, globalWind1, time, maxDistanceOverride);
}

#endif
