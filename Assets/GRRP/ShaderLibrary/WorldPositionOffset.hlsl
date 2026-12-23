#ifndef GRRP_WORLD_POSITION_OFFSET_INCLUDED
#define GRRP_WORLD_POSITION_OFFSET_INCLUDED

// Standard input passed to GRRPWorldPositionOffset(GRRPWPOInput) by Passes.hlsl
// (forward / preview / fallback vertex path) and custom WPO shaders.
struct GRRPWPOInput
{
    float3 positionOS;
    float3 normalOS;
    float2 uv0;
    float4 color;
    float4 bakedData; // Optional minimal baked RGBA8 per-vertex data (0 if unbaked)
    float3 boundsMin;
    float3 boundsSize;
    float4 objectToWorld0;
    float4 objectToWorld1;
    float4 objectToWorld2;
    float time;
    float phase;
};

#endif
