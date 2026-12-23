#ifndef GRRP_GI_OCTAHEDRAL_INCLUDED
#define GRRP_GI_OCTAHEDRAL_INCLUDED

// World-space octahedral mapping used by Lumen-style screen probes (4x4) and
// world-space radiance cache probes (8x8).

float2 GIOctWrap(float2 v)
{
    float2 s = float2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
    return (1.0 - abs(v.yx)) * s;
}

float2 GIOctEncode(float3 n)
{
    float denom = abs(n.x) + abs(n.y) + abs(n.z);
    float3 p = n / max(denom, 1e-6);
    float2 enc = p.z >= 0.0 ? p.xy : GIOctWrap(p.xy);
    return enc * 0.5 + 0.5;
}

float3 GIOctDecodeUnnormalized(float2 uv)
{
    float2 f = uv * 2.0 - 1.0;
    float3 n = float3(f.x, f.y, 1.0 - abs(f.x) - abs(f.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return n;
}

float3 GIOctDecode(float2 uv)
{
    return normalize(GIOctDecodeUnnormalized(uv));
}

// Exact solid-angle Jacobian weight for a texel at uv in [0, 1]^2 on the octahedron.
float GIOctSolidAngleWeight(float2 uv)
{
    float3 n = GIOctDecodeUnnormalized(uv);
    float r2 = max(dot(n, n), 1e-6);
    return rsqrt(r2) / r2;
}

#endif
