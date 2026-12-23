#ifndef GRRP_SDF_SURFACE_INCLUDED
#define GRRP_SDF_SURFACE_INCLUDED

// Include after the shader's surface implementation. The two halves of the target
// evaluate the same UV domain and export diffuse/coverage and emission/foliage data.
struct GRRPSdfSurfaceVaryings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

GRRPSdfSurfaceVaryings GRRPSdfSurfaceVert(uint vertexID : SV_VertexID)
{
    GRRPSdfSurfaceVaryings o;
    o.uv = float2((vertexID << 1) & 2u, vertexID & 2u);
#if UNITY_UV_STARTS_AT_TOP
    o.position = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
#else
    o.position = float4(o.uv * 2.0 - 1.0, 0.0, 1.0);
#endif
    return o;
}

float4 GRRPSdfSurfaceFrag(GRRPSdfSurfaceVaryings i) : SV_Target
{
    float2 panelUV = i.uv * float2(2.0, 1.0);
    SurfaceInput input = (SurfaceInput)0;
    input.uv0 = float2(frac(panelUV.x), panelUV.y);
    input.uv0Ddx = ddx(panelUV);
    input.uv0Ddy = ddy(panelUV);
    input.screenUV = input.uv0;
    input.color = 1.0;
    input.normalWS = float3(0, 1, 0);
    input.tangentWS = float4(1, 0, 0, -1);
    input.viewDirectionWS = input.normalWS;
    input.isFrontFace = true;
    SurfaceData surface = GRRPDefaultSurface(input);
    GRRPSurface(input, surface);

    float coverage = 1.0;
#if defined(_ALPHATEST_ON)
    coverage = surface.alpha >= GRRPAlphaCutoff() ? saturate(surface.alpha) : 0.0;
#endif
    float3 albedo = saturate(surface.albedo);
    float3 emission = max(surface.emission, 0.0);
#if defined(UNITY_COLORSPACE_GAMMA)
    albedo = SRGBToLinear(albedo);
    emission = SRGBToLinear(emission);
#endif
    if (panelUV.x < 1.0)
        return float4(albedo * (1.0 - saturate(surface.metallic)), coverage);

    float foliage = surface.shadingModel == GRRP_SHADING_FOLIAGE ? 1.0 + saturate(surface.translucency) : 0.0;
    return float4(emission, foliage);
}

#endif
