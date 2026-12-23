#ifndef GRRP_LOCAL_SHADOWS_INCLUDED
#define GRRP_LOCAL_SHADOWS_INCLUDED

struct GRRPLocalShadowFace
{
    float4x4 viewProjection;
    float4 rect;
    float4 depth;
};

StructuredBuffer<GRRPLocalShadowFace> _GRRPLocalShadowFaces;
Texture2D<float> _GRRPLocalShadowAtlas;
float4 _GRRPLocalShadowFilter; // face count, blocker taps, filter taps, maximum radius in texels
float4 _GRRPLocalShadowBias; // depth bias, normal bias, PCF radius in texels, PCSS penumbra offset

uint GRRPLocalCubeFace(float3 direction)
{
    float3 axis = abs(direction);
    if (axis.x >= max(axis.y, axis.z)) return direction.x >= 0.0 ? 0u : 1u;
    if (axis.y >= axis.z) return direction.y >= 0.0 ? 2u : 3u;
    return direction.z >= 0.0 ? 4u : 5u;
}

bool GRRPLocalShadowCoord(uint first, float3 origin, float3 direction, float distance,
    out GRRPLocalShadowFace face, out float2 texel, out float reference)
{
    face = _GRRPLocalShadowFaces[first + GRRPLocalCubeFace(direction)];
    float4 clip = mul(face.viewProjection, float4(origin + direction * distance, 1.0));
    float3 ndc = clip.xyz / max(clip.w, 1e-5);
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    texel = face.rect.xy + (ndc.xy * 0.5 + 0.5) * face.rect.z;
    reference = ndc.z;
    return face.rect.w != 0.0 && clip.w > 0.0 && reference > 0.0 && reference < 1.0;
}

float GRRPLocalShadowTexel(GRRPLocalShadowFace face, int2 texel)
{
    int2 lo = (int2)face.rect.xy;
    return _GRRPLocalShadowAtlas.Load(int3(clamp(texel, lo, lo + (int)face.rect.z - 1), 0));
}

float GRRPLocalShadowBilinear(GRRPLocalShadowFace face, float2 texel, float reference)
{
    float2 position = texel - 0.5;
    int2 lo = (int2)face.rect.xy;
    int2 base = clamp((int2)floor(position), lo, lo + (int)face.rect.z - 2);
    float2 f = saturate(position - base);
    uint width, height;
    _GRRPLocalShadowAtlas.GetDimensions(width, height);
    float4 depths = _GRRPLocalShadowAtlas.GatherRed(sampler_PointClamp, (float2(base) + 1.0) / float2(width, height));
    float4 lit = float4(GRRPShadowCompare(reference, depths.x), GRRPShadowCompare(reference, depths.y),
        GRRPShadowCompare(reference, depths.z), GRRPShadowCompare(reference, depths.w));
    return lerp(lerp(lit.w, lit.z, f.x), lerp(lit.x, lit.y, f.x), f.y);
}

float2 GRRPLocalShadowDisk(uint index, uint count, float phase)
{
    // Move within each radial stratum and rotate by at most half an angular stratum.
    float sine, cosine;
    sincos((float)index * 2.39996323 + (2.0 * PI / count) * phase, sine, cosine);
    return sqrt(((float)index + 0.5 + phase) / count) * float2(cosine, sine);
}

float GRRPLocalLightShadow(GRRPPunctualLight light, float3 positionWS, float3 normal, float phase = 0.0)
{
    if (light.shadowFaceBase == 0u || light.shadowFaceBase + 5u > (uint)_GRRPLocalShadowFilter.x)
        return 1.0;
    uint first = light.shadowFaceBase - 1u;
    float3 radial = positionWS - light.position;
    float receiver = length(radial);
    if (receiver < 1e-4)
        return 1.0;
    float3 direction = radial / receiver;
    GRRPLocalShadowFace center = _GRRPLocalShadowFaces[first + GRRPLocalCubeFace(direction)];
    float angularTexel = center.depth.w;
    float bias = receiver * angularTexel;
    radial += normal * (bias * _GRRPLocalShadowBias.y * (1.0 - 0.5 * saturate(dot(normal, -direction))));
    receiver = length(radial);
    direction = radial / max(receiver, 1e-5);
    receiver = max(receiver - bias * _GRRPLocalShadowBias.x, 1e-4);

    GRRPLocalShadowFace face;
    float2 texel;
    float reference;
    if (!GRRPLocalShadowCoord(first, light.position, direction, receiver, face, texel, reference))
        return 1.0;
    float centerVisibility = GRRPLocalShadowBilinear(face, texel, reference);
    uint blockerTaps = (uint)_GRRPLocalShadowFilter.y;
    if (light.sourceRadius < 0.0 || (blockerTaps != 0u ? light.sourceRadius == 0.0 : _GRRPLocalShadowBias.z <= 0.0))
        return lerp(1.0, centerVisibility, center.depth.z);

    float3 tangent = normalize(cross(abs(direction.y) < 0.98 ? float3(0, 1, 0) : float3(1, 0, 0), direction));
    float3 bitangent = cross(direction, tangent);
    float radius = angularTexel * _GRRPLocalShadowBias.z;
    if (blockerTaps != 0u)
    {
        float maxAngle = angularTexel * _GRRPLocalShadowFilter.w;
        float search = clamp(light.sourceRadius / receiver, angularTexel, maxAngle);
        float blockers = 0.0, total = 0.0, centerBlocker = 0.0;
        // The center tap preserves contact when a small blocker falls between disk taps.
        [loop]
        for (uint i = 0u; i <= blockerTaps; i++)
        {
            float2 disk = i == 0u ? 0.0 : GRRPLocalShadowDisk(i - 1u, blockerTaps, phase) * search;
            float3 ray = normalize(direction + tangent * disk.x + bitangent * disk.y);
            if (!GRRPLocalShadowCoord(first, light.position, ray, receiver, face, texel, reference))
                continue;
            float stored = GRRPLocalShadowTexel(face, (int2)floor(texel));
            if (GRRPShadowCompare(reference, stored) != 0.0)
                continue;
            float3 axial = abs(ray);
            float denominator = (stored - face.depth.x) * max(axial.x, max(axial.y, axial.z));
            float distance = face.depth.y / denominator;
            if (distance > 0.0 && distance < receiver)
            {
                if (i == 0u)
                    centerBlocker = distance;
                total += distance;
                blockers += 1.0;
            }
        }
        if (blockers == 0.0)
            return lerp(1.0, centerVisibility, center.depth.z);
        float pcssOffset = _GRRPLocalShadowBias.w;
        if (centerBlocker > 0.0 && receiver - centerBlocker <= pcssOffset)
            return lerp(1.0, centerVisibility, center.depth.z);
        float mean = total / blockers;
        float distanceToBlocker = max(0.0, receiver - mean - pcssOffset);
        float penumbra = light.sourceRadius * distanceToBlocker / mean;
        float angle = penumbra / receiver;
        if (angle < 0.5 * angularTexel)
            return lerp(1.0, centerVisibility, center.depth.z);
        radius = min(angle, maxAngle);
    }
    uint count = (uint)_GRRPLocalShadowFilter.z;
    float sum = 0.0;
    [loop]
    for (uint j = 0u; j < count; j++)
    {
        float2 disk = GRRPLocalShadowDisk(j, count, -phase) * radius;
        float3 ray = normalize(direction + tangent * disk.x + bitangent * disk.y);
        sum += GRRPLocalShadowCoord(first, light.position, ray, receiver, face, texel, reference)
            ? GRRPLocalShadowBilinear(face, texel, reference) : 1.0;
    }
    return lerp(1.0, sum / max(1u, count), center.depth.z);
}

#endif
