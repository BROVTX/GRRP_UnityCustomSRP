#ifndef GRRP_SCREEN_SPACE_SAMPLING_INCLUDED
#define GRRP_SCREEN_SPACE_SAMPLING_INCLUDED

// Maps a pixel index to the grid of probes spaced by spacing pixels. Probes are chosen
// symmetrically around their tile center, so a probe sits at pixel (spacing - 1) / 2 of its tile
// on average. Using floor(spacing / 2) instead biases even spacings by half a pixel, which makes
// reprojected history drift a little every frame.
float2 GRRPScreenGridCoord(float2 pixel, float2 size, float spacing)
{
    float offset = (spacing - 1.0) * 0.5;
    float2 lastStart = (size - 2.0) * spacing + offset;
    float2 lastEnd = min(lastStart + spacing, _GRRPScreenSize.xy - 1.0);
    float2 tail = size - 2.0 + (pixel - lastStart) / max(1.0, lastEnd - lastStart);
    return clamp(lerp((pixel - offset) / spacing, tail, step(lastStart, pixel)), 0.0, size - 1.0);
}

float GRRPPackScreenGuide(float2 encoded, uint2 offset)
{
    uint2 normal = (uint2)round(saturate(encoded) * 255.0);
    uint2 clamped = min(offset, 15u);
    return 1.0 + (normal.x | (normal.y << 8) | (clamped.x << 16) | (clamped.y << 20));
}

uint2 GRRPScreenGuideOffset(float packed)
{
    uint offset = (uint)max(packed - 1.0, 0.0) >> 16;
    return uint2(offset & 15u, (offset >> 4) & 15u);
}

float3 GRRPUnpackScreenNormal(float packed)
{
    uint q = (uint)max(packed - 1.0, 0.0);
    return GRRPDecodeNormal(float2(q & 255u, (q >> 8) & 255u) / 255.0);
}

float GRRPScreenGeometryWeight(float3 n, float3 position, float4 guide, float tolerance, bool foliage)
{
    if (guide.w <= 0.0)
        return 0.0;
    float3 offset = guide.xyz - position;
    float3 sampleNormal = GRRPUnpackScreenNormal(guide.w);
    if (foliage)
    {
        float separation = length(offset) / (4.0 * tolerance);
        return saturate(1.0 - separation * separation) * lerp(0.45, 1.0, abs(dot(n, sampleNormal)));
    }
    // Adjacent points on a grazing surface can have very different eye depths.
    float planeError = max(abs(dot(n, offset)), abs(dot(sampleNormal, offset)));
    float error = planeError / tolerance;
    return pow(saturate(dot(n, sampleNormal)), 12.0) * saturate(1.0 - error * error);
}

// Geometric acceptance is separate from reconstruction weight. A valid sample on a
// thin surface can have a small bilinear coefficient and still carry a long history.
float GRRPScreenHistoryGeometry(float3 n, float3 position, float4 guide, float tolerance, bool foliage)
{
    if (guide.w <= 0.0)
        return 0.0;

    float3 offset = (guide.xyz - position) / tolerance;
    float distanceSquared = dot(offset, offset);
    float3 oldNormal = GRRPUnpackScreenNormal(guide.w);
    float agreement = dot(n, oldNormal);
    float depthError = abs(dot(UNITY_MATRIX_V[2].xyz, offset));

    if (foliage)
    {
        // Nearby leaves may have unrelated normals. Keep a tighter depth bound than
        // the lateral footprint to avoid pulling history from a deeper layer.
        if (distanceSquared >= 16.0 || depthError >= 1.75)
            return 0.0;
        return max(0.08, (1.0 - distanceSquared / 16.0) * lerp(0.45, 1.0, abs(agreement)));
    }

    if (agreement <= 0.15)
        return 0.0;
    float planeError = max(abs(dot(n, offset)), abs(dot(oldNormal, offset)));
    float weight = planeError < 1.0 ? pow(agreement, 12.0) * (1.0 - planeError * planeError) : 0.0;
    // A thin branch can sample a different normal-map slope within the same footprint.
    if (distanceSquared < 0.75)
        weight = max(weight, 0.4 * agreement * (1.0 - distanceSquared / 0.75));
    return weight >= 0.04 ? weight : 0.0;
}

float GRRPDynamicGeometryWeight(float3 n, float3 position, float4 guide, float tolerance)
{
    if (guide.w <= 0.0)
        return 0.0;
    float3 offset = guide.xyz - position;
    float radius = max(tolerance * 2.5, 0.16);
    float distSq = dot(offset, offset) / (radius * radius);
    if (distSq >= 1.0)
        return 0.0;
    float3 sampleNormal = GRRPUnpackScreenNormal(guide.w);
    float agreement = saturate(dot(n, sampleNormal));
    return pow(agreement, 3.0) * (1.0 - distSq);
}

float GRRPDynamicHistoryGeometry(float3 n, float3 position, float4 guide, float tolerance)
{
    if (guide.w <= 0.0)
        return 0.0;
    float3 offset = guide.xyz - position;
    float radius = max(tolerance * 4.0, 0.22);
    float distSq = dot(offset, offset) / (radius * radius);
    if (distSq >= 1.0)
        return 0.0;
    float3 oldNormal = GRRPUnpackScreenNormal(guide.w);
    float agreement = dot(n, oldNormal);
    if (agreement <= 0.35)
        return 0.0;
    float weight = pow(agreement, 4.0) * (1.0 - distSq);
    return weight >= 0.04 ? weight : 0.0;
}

float GRRPScreenHistorySpatial(int2 cell, float packed, float2 pixel, float spacing)
{
    float2 actual = float2(cell) * spacing + float2(GRRPScreenGuideOffset(packed));
    float2 delta = (actual - pixel) / spacing;
    // Compact falloff: a neighbor one tile away keeps 1/16 of the weight, so repeated history
    // gathers do not blur the signal across tiles.
    return exp2(-4.0 * dot(delta, delta));
}

float2 GRRPReprojectScreenPixel(uint2 pixel, float2 velocity, float2 jitterDelta)
{
    return (pixel + 0.5) * _GRRPScreenSize.zw - velocity + jitterDelta;
}

uint2 GRRPScreenQuadPhase(uint frame)
{
    static const uint2 offsets[4] = { uint2(0, 0), uint2(1, 1), uint2(1, 0), uint2(0, 1) };
    return offsets[frame & 3u];
}

uint2 GRRPScreenTilePhase(uint frame, uint spacing)
{
    if (spacing <= 1u)
        return uint2(0, 0);
    uint2 phase = GRRPScreenQuadPhase(frame);
    if (spacing == 2u)
        return phase;
    if (spacing == 4u)
        return phase * 2u + GRRPScreenQuadPhase(frame >> 2u);
    if (spacing == 8u)
        return phase * 4u + GRRPScreenQuadPhase(frame >> 2u) * 2u + GRRPScreenQuadPhase(frame >> 4u);
    return phase * 8u + GRRPScreenQuadPhase(frame >> 2u) * 4u + GRRPScreenQuadPhase(frame >> 4u) * 2u + GRRPScreenQuadPhase(frame >> 6u);
}

uint2 GRRPScreenReflectionPhase(uint frame, uint spacing)
{
    return GRRPScreenTilePhase(frame, spacing);
}

// Invert a grid whose samples have a fixed pixel offset in each tile. The last tile
// can be partial and its sample is clamped to the last pixel by the trace pass.
float2 GRRPScreenPhasedGridCoord(float2 pixel, float2 size, float spacing, float2 phase)
{
    float2 penultimate = (size - 2.0) * spacing + phase;
    float2 last = min(penultimate + spacing, _GRRPScreenSize.xy - 1.0);
    float2 regular = (pixel - phase) / spacing;
    float2 tail = size - 2.0 + (pixel - penultimate) / max(1.0, last - penultimate);
    return clamp(lerp(regular, tail, step(penultimate, pixel)), 0.0, size - 1.0);
}

#endif
