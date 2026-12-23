#ifndef GRRP_LOCAL_SHADOW_HISTORY_INCLUDED
#define GRRP_LOCAL_SHADOW_HISTORY_INCLUDED

// Eight visibility values, receiver depth, octahedral normal and a per-light validity mask.
Texture2D<uint4> _GRRPLocalShadowHistory;
RWTexture2D<uint4> _GRRPLocalShadowHistoryOutput;
Texture2D<float2> _GRRPVelocity;
float4 _GRRPLocalShadowTemporal; // history weight, UV jitter delta
float4 _GRRPLocalShadowVoxelDelta;
float4 _GRRPLocalShadowCameraDelta;
uint _GRRPLocalShadowHistoryMap; // previous slots + 1, one nibble per current slot

struct GRRPLocalShadowHistoryGather
{
    uint4 lowSlots;
    uint4 highSlots;
    uint4 validLights;
    float4 weights;
};

float GRRPLocalShadowEyeDepth(float depth)
{
    if (unity_OrthoParams.w < 0.5)
        return LinearEyeDepth(depth, _ZBufferParams);
#if UNITY_REVERSED_Z
    depth = 1.0 - depth;
#endif
    return lerp(_ProjectionParams.y, _ProjectionParams.z, depth);
}

uint3 GRRPReadLocalShadowTap(int2 pixel, float weight, float expectedDepth, float tolerance, float3 normal)
{
    if (weight <= 0.0 || any(pixel < 0) || any(pixel >= (int2)_GRRPScreenSize.xy))
        return 0u;

    uint4 history = _GRRPLocalShadowHistory.Load(int3(pixel, 0));
    uint validLights = history.w >> 16u;
    if (validLights == 0u || abs(asfloat(history.z) - expectedDepth) > tolerance)
        return 0u;

    float2 encoded = float2(history.w & 255u, (history.w >> 8u) & 255u) / 255.0;
    return dot(GRRPDecodeNormal(encoded), normal) >= 0.9 ? uint3(history.xy, validLights) : 0u;
}

GRRPLocalShadowHistoryGather GRRPReadLocalShadowHistory(uint2 pixel, float3 relative, float3 normal, bool voxel)
{
    GRRPLocalShadowHistoryGather history = (GRRPLocalShadowHistoryGather)0;
    if (_GRRPLocalShadowTemporal.x <= 0.0 || _GRRPLocalShadowHistoryMap == 0u)
        return history;

    float2 jitterDelta = _GRRPLocalShadowTemporal.yz + (voxel ? _GRRPLocalShadowVoxelDelta.xy : 0.0);
    // Integer coordinates are texel centers. Rounding motion separately on every frame
    // makes a closed jitter cycle accumulate a nonzero displacement.
    float2 previous = float2(pixel) + (jitterDelta - _GRRPVelocity[pixel]) * _GRRPScreenSize.xy;
    if (!all(previous >= -0.5) || !all(previous < _GRRPScreenSize.xy - 0.5))
        return history;

    float4 oldClip = mul(_GRRPRelativePrevViewProj, float4(relative + _GRRPLocalShadowCameraDelta.xyz, 1.0));
    if (oldClip.w <= 0.0)
        return history;
    float oldDepth = oldClip.z / oldClip.w;
    if (oldDepth <= 0.0 || oldDepth >= 1.0)
        return history;
    float expected = GRRPLocalShadowEyeDepth(oldDepth);
    float footprint = (unity_OrthoParams.w > 0.5 ? 1.0 : expected) *
        (2.0 * _GRRPScreenSize.w / max(0.01, abs(UNITY_MATRIX_P[1].y)));
    float tolerance = max(0.02, 2.0 * footprint);

    int2 base = (int2)floor(previous);
    float2 f = frac(previous);
    history.weights = float4(1.0 - f.x, f.x, 1.0 - f.x, f.x) * float4(1.0 - f.y, 1.0 - f.y, f.y, f.y);
    uint3 tap00 = GRRPReadLocalShadowTap(base,              history.weights.x, expected, tolerance, normal);
    uint3 tap10 = GRRPReadLocalShadowTap(base + int2(1, 0), history.weights.y, expected, tolerance, normal);
    uint3 tap01 = GRRPReadLocalShadowTap(base + int2(0, 1), history.weights.z, expected, tolerance, normal);
    uint3 tap11 = GRRPReadLocalShadowTap(base + int2(1, 1), history.weights.w, expected, tolerance, normal);
    history.lowSlots = uint4(tap00.x, tap10.x, tap01.x, tap11.x);
    history.highSlots = uint4(tap00.y, tap10.y, tap01.y, tap11.y);
    history.validLights = uint4(tap00.z, tap10.z, tap01.z, tap11.z);
    return history;
}

float GRRPAccumulateLocalShadow(float current, uint slot, GRRPLocalShadowHistoryGather previous, float dither,
    inout uint4 result)
{
    uint oldSlot = (_GRRPLocalShadowHistoryMap >> (slot * 4u)) & 15u;
    if (oldSlot != 0u)
    {
        oldSlot--;
        float4 weights = previous.weights * float4((previous.validLights & (1u << oldSlot)) != 0u);
        float coverage = dot(weights, float4(1.0, 1.0, 1.0, 1.0));
        if (coverage > 0.0)
        {
            uint4 words = oldSlot < 4u ? previous.lowSlots : previous.highSlots;
            float4 visibility = float4((words >> ((oldSlot & 3u) * 8u)) & 255u) / 255.0;
            float history = dot(visibility, weights) / coverage;
            // Fully lit/occluded transitions can come from an untracked Unity caster.
            float confidence = 1.0 - smoothstep(0.45, 0.95, abs(history - current));
            current = lerp(current, history, confidence * _GRRPLocalShadowTemporal.x * coverage);
        }
    }

    // Stochastic rounding preserves small changes at high history weights.
    uint packed = (uint)floor(saturate(current) * 255.0 + dither) << ((slot & 3u) * 8u);
    // Keep both words in fixed components so FXC can retain the enclosing light loop.
    result.x |= slot < 4u ? packed : 0u;
    result.y |= slot >= 4u ? packed : 0u;
    result.w |= 1u << (16u + slot);
    return current;
}

void GRRPWriteLocalShadowHistory(uint2 pixel, float depth, float2 encodedNormal, uint4 result)
{
    if (result.w != 0u)
    {
        uint2 encoded = (uint2)round(saturate(encodedNormal) * 255.0);
        result.z = asuint(GRRPLocalShadowEyeDepth(depth));
        result.w |= encoded.x | (encoded.y << 8u);
    }
    _GRRPLocalShadowHistoryOutput[pixel] = result;
}

#endif
