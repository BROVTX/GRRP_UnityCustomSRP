#ifndef GRRP_HIZ_OCCLUSION_INCLUDED
#define GRRP_HIZ_OCCLUSION_INCLUDED

// Conservative occlusion test of the sphere center, radius against a farthest-depth HiZ with
// reversed Z. hiZParams.xy is the size of mip 0, hiZParams.z the mip count. The sphere is
// occluded when its nearest point lies behind the farthest depth of every HiZ texel its screen
// rectangle touches.
bool GRRPHiZOccluded(Texture2D<float> hiZ, float4 hiZParams, float4x4 viewProj, float3 center, float radius)
{
    // Screen rectangle of the bounding cube, which contains the sphere.
    float2 lo = 1.0;
    float2 hi = -1.0;
    [unroll]
    for (uint c = 0; c < 8; c++)
    {
        float3 corner = center + radius * float3((c & 1) ? 1.0 : -1.0, (c & 2) ? 1.0 : -1.0, (c & 4) ? 1.0 : -1.0);
        float4 clip = mul(viewProj, float4(corner, 1.0));
        if (clip.w <= 1e-4)
            return false;
        float2 ndc = clip.xy / clip.w;
        lo = min(lo, ndc);
        hi = max(hi, ndc);
    }

    // Nearest depth of the sphere itself rather than of the cube corners, which lie radius * sqrt(3)
    // toward the camera and kept objects just behind a wall visible. Clip w grows along the view
    // direction, so the nearest point of the sphere is radius against its gradient.
    float nearest;
    float3 forward = viewProj[3].xyz;
    if (dot(forward, forward) > 1e-12)
    {
        float4 front = mul(viewProj, float4(center - normalize(forward) * radius, 1.0));
        if (front.w <= 1e-4)
            return false;
        nearest = front.z / front.w;
    }
    else
    {
        // Orthographic: depth is linear in position.
        float4 clip = mul(viewProj, float4(center, 1.0));
        nearest = (clip.z + radius * length(viewProj[2].xyz)) / clip.w;
    }
    if (nearest >= 1.0)
        return false;

    float2 uvMin = saturate(float2(lo.x, -hi.y) * 0.5 + 0.5);
    float2 uvMax = saturate(float2(hi.x, -lo.y) * 0.5 + 0.5);
    uint2 screen = (uint2)hiZParams.xy;
    uint2 pixelMin = min((uint2)(uvMin * hiZParams.xy), screen - 1);
    uint2 pixelMax = min((uint2)(uvMax * hiZParams.xy), screen - 1);
    uint2 extent = pixelMax - pixelMin + 1;
    // One mip finer than a 2x2 footprint, so the rectangle spans at most 4x4 texels: coarse
    // texels hold the farthest depth of a large area and any gap nearby defeats the test.
    uint mip = (uint)max(0.0, ceil(log2((float)max(extent.x, extent.y))) - 1.0);
    uint lastMip = (uint)hiZParams.z - 1;
    if (mip > lastMip)
        return false;
    uint2 mipLast = max(screen >> mip, 1u) - 1;
    uint2 p0 = min(pixelMin >> mip, mipLast);
    uint2 p1 = min(pixelMax >> mip, mipLast);
    if (any(p1 - p0 > 3u))
        return false;
    float farthest = 1.0;
    [unroll]
    for (uint y = 0; y < 4; y++)
        [unroll]
        for (uint x = 0; x < 4; x++)
        {
            uint2 texel = min(p0 + uint2(x, y), p1);
            farthest = min(farthest, hiZ.Load(int3(texel, mip)));
        }
    return nearest < farthest;
}

#endif
