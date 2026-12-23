#ifndef GRRP_IMPOSTOR_DATA_INCLUDED
#define GRRP_IMPOSTOR_DATA_INCLUDED

#include "GeometryData.hlsl"

// Baked by Native~/Source/ImpostorBake.h into one ordinary streaming page.
#define GRRP_IMPOSTOR_SIZE 32u
#define GRRP_IMPOSTOR_RING_VIEWS 8u
#define GRRP_IMPOSTOR_HEADER_BYTES 32u
#define GRRP_IMPOSTOR_VIEWS_OFFSET 16u
#define GRRP_IMPOSTOR_FULL_REPLACEMENT_OFFSET 20u
#define GRRP_IMPOSTOR_MAX_MATERIALS 128u
#define GRRP_IMPOSTOR_TEXEL_BYTES 12u

float3 GRRPImpostorDirection(uint view)
{
    if (view >= GRRP_IMPOSTOR_RING_VIEWS)
        return float3(0.0, view == GRRP_IMPOSTOR_RING_VIEWS ? 1.0 : -1.0, 0.0);
    float angle = float(view) * (6.28318530718 / GRRP_IMPOSTOR_RING_VIEWS);
    return float3(cos(angle), 0.0, sin(angle));
}

uint GRRPImpostorView(GRRPInstance instance, float3 worldDirection)
{
    float3 x = float3(instance.objectToWorld0.x, instance.objectToWorld1.x, instance.objectToWorld2.x);
    float3 y = float3(instance.objectToWorld0.y, instance.objectToWorld1.y, instance.objectToWorld2.y);
    float3 z = float3(instance.objectToWorld0.z, instance.objectToWorld1.z, instance.objectToWorld2.z);
    float3 yz = cross(y, z);
    float determinant = dot(x, yz);
    float3 local = normalize(float3(dot(yz, worldDirection), dot(cross(z, x), worldDirection),
        dot(cross(x, y), worldDirection)) * sign(determinant));
    if (abs(local.y) >= 0.70710678)
        return GRRP_IMPOSTOR_RING_VIEWS + (local.y < 0.0 ? 1u : 0u);
    return (uint)(int)round(atan2(local.z, local.x) * (GRRP_IMPOSTOR_RING_VIEWS / 6.28318530718)) &
        (GRRP_IMPOSTOR_RING_VIEWS - 1u);
}

struct GRRPImpostorProjection
{
    float4 center, right, up, forward;
    float3 rightOS, upOS, forwardOS;
};

GRRPImpostorProjection GRRPProjectImpostor(GRRPInstance instance, GRRPCluster cluster, uint view,
    float4x4 viewProj, float3 rasterOrigin)
{
    GRRPImpostorProjection p;
    float3 forward = GRRPImpostorDirection(view);
    float3 right = cross(view < GRRP_IMPOSTOR_RING_VIEWS ? float3(0, 1, 0) : float3(0, 0, 1), forward);
    p.rightOS = right * cluster.radius;
    p.upOS = cross(forward, right) * cluster.radius;
    p.forwardOS = forward * cluster.radius;
    p.center = mul(viewProj, float4(GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, cluster.center, rasterOrigin), 1.0));
    float3x3 basis = float3x3(instance.objectToWorld0.xyz, instance.objectToWorld1.xyz, instance.objectToWorld2.xyz);
    p.right = mul(viewProj, float4(mul(basis, p.rightOS), 0.0));
    p.up = mul(viewProj, float4(mul(basis, p.upOS), 0.0));
    p.forward = mul(viewProj, float4(mul(basis, p.forwardOS), 0.0));
    return p;
}

float2 GRRPImpostorPixelToNdc(float2 pixel, float2 viewport)
{
    precise float2 ndc = (pixel / viewport) * float2(2, -2) + float2(-1, 1);
    return ndc;
}

bool GRRPImpostorPlaneCoordinates(GRRPImpostorProjection p, float2 ndc, out float2 coord)
{
    float2 a = p.right.xy - ndc * p.right.w;
    float2 b = p.up.xy - ndc * p.up.w;
    float2 c = ndc * p.center.w - p.center.xy;
    float det = a.x * b.y - a.y * b.x;
    coord = 0.0;
    if (abs(det) <= 1e-12)
        return false;
    precise float2 planeCoord = float2(c.x * b.y - c.y * b.x, a.x * c.y - a.y * c.x) / det;
    coord = planeCoord;
    return true;
}

bool GRRPImpostorPlane(GRRPImpostorProjection p, float2 ndc, out float2 coord)
{
    return GRRPImpostorPlaneCoordinates(p, ndc, coord) && all(abs(coord) < 1.0);
}

bool GRRPImpostorSurface(GRRPImpostorProjection p, float2 ndc, float offset, out float2 coord, out float4 clip)
{
    // Intersect the same pixel ray again at the depth stored in the selected atlas texel.
    // Offsetting a point from the center plane alone moves it away from that ray.
    p.center += p.forward * offset;
    bool hit = GRRPImpostorPlaneCoordinates(p, ndc, coord);
    precise float4 projected = p.center + p.right * coord.x + p.up * coord.y;
    clip = projected;
    return hit && projected.w > 0.0;
}

uint3 GRRPImpostorTexel(ByteAddressBuffer pages, uint address, uint view, float2 coord)
{
    uint2 pixel = min((uint2)((coord * 0.5 + 0.5) * GRRP_IMPOSTOR_SIZE), GRRP_IMPOSTOR_SIZE - 1u);
    uint index = (view * GRRP_IMPOSTOR_SIZE + pixel.y) * GRRP_IMPOSTOR_SIZE + pixel.x;
    return pages.Load3(address + GRRP_IMPOSTOR_HEADER_BYTES + index * GRRP_IMPOSTOR_TEXEL_BYTES);
}

uint GRRPImpostorMaterial(uint3 texel) { return (texel.x >> 16) & (GRRP_IMPOSTOR_MAX_MATERIALS - 1u); }
uint GRRPImpostorCoverage(uint3 texel) { return texel.x & 0xFFFFu; }
float GRRPImpostorDepth(uint3 texel) { return (float(GRRPImpostorCoverage(texel)) - 1.0) * (2.0 / 65534.0) - 1.0; }
float2 GRRPImpostorUV(uint3 texel) { return f16tof32(uint2(texel.y & 0xffffu, texel.y >> 16)); }
float3 GRRPImpostorColor(uint3 texel)
{
    return float3((texel.x >> 23) & 7u, (texel.x >> 26) & 7u, texel.x >> 29) / 7.0;
}

#endif
