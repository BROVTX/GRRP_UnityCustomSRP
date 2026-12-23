#ifndef GRRP_RAY_MATH_INCLUDED
#define GRRP_RAY_MATH_INCLUDED

float3 InverseDirection(float3 d)
{
    return float3(d.x < 0 ? -1 : 1, d.y < 0 ? -1 : 1, d.z < 0 ? -1 : 1) / max(abs(d), 1e-9);
}

float2 Interval(float3 lo, float3 hi, float3 origin, float3 inv)
{
    float3 padding = step(1e8, abs(inv)) * 1e-5;
    float3 a = (lo - origin - padding) * inv, b = (hi - origin + padding) * inv;
    float3 nearT = min(a, b), farT = max(a, b);
    return float2(max(0, Max3(nearT.x, nearT.y, nearT.z)), Min3(farT.x, farT.y, farT.z));
}

#endif
