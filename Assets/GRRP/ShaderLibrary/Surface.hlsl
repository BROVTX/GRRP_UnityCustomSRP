#ifndef GRRP_SURFACE_INCLUDED
#define GRRP_SURFACE_INCLUDED

#define GRRP_SHADING_NONE 0
#define GRRP_SHADING_LIT 1
#define GRRP_SHADING_FOLIAGE 2
#define GRRP_SHADING_UNLIT 3

struct SurfaceInput
{
    float3 positionWS;
    float3 positionOS;
    float3 normalWS;
    float4 tangentWS;
    float2 uv0;
    float2 uv0Ddx;
    float2 uv0Ddy;
    float4 color;
    float3 viewDirectionWS;
    float2 screenUV;
    bool isFrontFace;
    uint instanceID;
};

struct SurfaceData
{
    float3 albedo;
    float alpha;
    float metallic;
    float smoothness;
    float occlusion;
    float specular;
    float3 normalWS;
    float3 emission;
    float translucency;
    uint shadingModel;
};

SurfaceData GRRPDefaultSurface(SurfaceInput input)
{
    SurfaceData s;
    s.albedo = 1.0;
    s.alpha = 1.0;
    s.metallic = 0.0;
    s.smoothness = 0.5;
    s.occlusion = 1.0;
    s.specular = 0.5;
    s.normalWS = input.normalWS;
    s.emission = 0.0;
    s.translucency = 0.0;
    s.shadingModel = GRRP_SHADING_LIT;
    return s;
}

float3 GRRPTangentToWorld(float3 normalTS, SurfaceInput input)
{
    float3 n = input.normalWS;
    float3 t = input.tangentWS.xyz;
    float3 b = cross(n, t) * (input.tangentWS.w >= 0.0 ? 1.0 : -1.0);
    return normalize(normalTS.x * t + normalTS.y * b + normalTS.z * n);
}

float2 GRRPTransformUV(float2 uv, float4 st) { return uv * st.xy + st.zw; }

#define GRRP_SAMPLE_UV0(textureName, samplerName, st, input) \
    SAMPLE_TEXTURE2D_GRAD(textureName, samplerName, GRRPTransformUV((input).uv0, st), (input).uv0Ddx * (st).xy, (input).uv0Ddy * (st).xy)

struct GBufferOutput
{
    float4 gbuffer0 : SV_Target0;
    float4 gbuffer1 : SV_Target1;
    float4 gbuffer2 : SV_Target2;
    float4 emission : SV_Target3;
    float2 velocity : SV_Target4;
};

float2 GRRPEncodeNormal(float3 n)
{
    return PackNormalOctQuadEncode(normalize(n)) * 0.5 + 0.5;
}

float3 GRRPDecodeNormal(float2 e)
{
    return UnpackNormalOctQuadEncode(e * 2.0 - 1.0);
}

GBufferOutput GRRPEncodeGBuffer(SurfaceData s, float2 velocity)
{
    GBufferOutput o;
    o.gbuffer0 = float4(saturate(s.albedo), saturate(s.occlusion));
    o.gbuffer1 = float4(GRRPEncodeNormal(s.normalWS), saturate(s.smoothness), 0.0);
    o.gbuffer2 = float4(saturate(s.metallic), saturate(s.specular), saturate(s.translucency), s.shadingModel / 255.0);
    o.emission = float4(max(s.emission, 0.0), 0.0);
    o.velocity = velocity;
    return o;
}

struct GBufferData
{
    float3 albedo;
    float occlusion;
    float3 normalWS;
    float smoothness;
    float metallic;
    float specular;
    float translucency;
    uint shadingModel;
};

GBufferData GRRPDecodeGBuffer(float4 g0, float4 g1, float4 g2)
{
    GBufferData d;
    d.albedo = g0.rgb;
    d.occlusion = g0.a;
    d.normalWS = GRRPDecodeNormal(g1.rg);
    d.smoothness = g1.b;
    d.metallic = g2.r;
    d.specular = g2.g;
    d.translucency = g2.b;
    d.shadingModel = (uint)round(g2.a * 255.0);
    return d;
}

float2 GRRPComputeVelocity(float4 currentClip, float4 previousClip)
{
    float2 current = currentClip.xy / currentClip.w;
    float2 previous = previousClip.xy / previousClip.w;
    float2 velocity = (current - previous) * 0.5;
#if UNITY_UV_STARTS_AT_TOP
    velocity.y = -velocity.y;
#endif
    return velocity;
}

#endif
