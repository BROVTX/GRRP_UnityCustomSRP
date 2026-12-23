#ifndef GRRP_BLOOM_INCLUDED
#define GRRP_BLOOM_INCLUDED

float _BloomThreshold;

float3 GRRPExtractBloom(float3 color, float threshold)
{
    if (threshold <= 0.0)
        return color;

    float brightness = max(color.r, max(color.g, color.b));
    float excess = max(brightness - threshold, 0.0);
    return color * (excess / max(brightness, 1e-6));
}

#endif
