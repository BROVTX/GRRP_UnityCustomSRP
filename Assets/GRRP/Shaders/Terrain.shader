Shader "GRRP/Terrain"
{
    Properties
    {
        [HideInInspector] _Control0("Control 0", 2D) = "red" {}
        [HideInInspector] _Control1("Control 1", 2D) = "black" {}
        [HideInInspector] _LayerCount("Layer Count", Float) = 0
        [HideInInspector] _ControlSize0("Control Size 0", Vector) = (0, 0, 0, 0)
        [HideInInspector] _ControlSize1("Control Size 1", Vector) = (0, 0, 0, 0)
        [HideInInspector] _Splat0("Splat 0", 2D) = "gray" {}
        [HideInInspector] _Normal0("Normal 0", 2D) = "bump" {}
        [HideInInspector] _LayerST0("Layer ST 0", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams0("Layer Params 0", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin0("Layer Color Min 0", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange0("Layer Color Range 0", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat1("Splat 1", 2D) = "gray" {}
        [HideInInspector] _Normal1("Normal 1", 2D) = "bump" {}
        [HideInInspector] _LayerST1("Layer ST 1", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams1("Layer Params 1", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin1("Layer Color Min 1", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange1("Layer Color Range 1", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat2("Splat 2", 2D) = "gray" {}
        [HideInInspector] _Normal2("Normal 2", 2D) = "bump" {}
        [HideInInspector] _LayerST2("Layer ST 2", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams2("Layer Params 2", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin2("Layer Color Min 2", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange2("Layer Color Range 2", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat3("Splat 3", 2D) = "gray" {}
        [HideInInspector] _Normal3("Normal 3", 2D) = "bump" {}
        [HideInInspector] _LayerST3("Layer ST 3", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams3("Layer Params 3", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin3("Layer Color Min 3", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange3("Layer Color Range 3", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat4("Splat 4", 2D) = "gray" {}
        [HideInInspector] _Normal4("Normal 4", 2D) = "bump" {}
        [HideInInspector] _LayerST4("Layer ST 4", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams4("Layer Params 4", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin4("Layer Color Min 4", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange4("Layer Color Range 4", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat5("Splat 5", 2D) = "gray" {}
        [HideInInspector] _Normal5("Normal 5", 2D) = "bump" {}
        [HideInInspector] _LayerST5("Layer ST 5", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams5("Layer Params 5", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin5("Layer Color Min 5", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange5("Layer Color Range 5", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat6("Splat 6", 2D) = "gray" {}
        [HideInInspector] _Normal6("Normal 6", 2D) = "bump" {}
        [HideInInspector] _LayerST6("Layer ST 6", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams6("Layer Params 6", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin6("Layer Color Min 6", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange6("Layer Color Range 6", Vector) = (1, 1, 1, 1)
        [HideInInspector] _Splat7("Splat 7", 2D) = "gray" {}
        [HideInInspector] _Normal7("Normal 7", 2D) = "bump" {}
        [HideInInspector] _LayerST7("Layer ST 7", Vector) = (1, 1, 0, 0)
        [HideInInspector] _LayerParams7("Layer Params 7", Vector) = (0, 0.2, 1, 0)
        [HideInInspector] _LayerColorMin7("Layer Color Min 7", Vector) = (0, 0, 0, 0)
        [HideInInspector] _LayerColorRange7("Layer Color Range 7", Vector) = (1, 1, 1, 1)
        _BlendSharpness("Blend Sharpness", Range(0, 1)) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "GRRP" "RenderType" = "Opaque" "Queue" = "Geometry-100" "TerrainCompatible" = "True" }

        HLSLINCLUDE
        #pragma target 5.0
        #include "Assets/GRRP/ShaderLibrary/Core.hlsl"
        #include "TerrainSurface.hlsl"
        ENDHLSL

        Pass
        {
            Name "GRRPResolve"
            Tags { "LightMode" = "GRRPResolve" }
            Cull Off
            ZTest Always
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex GRRPResolveVert
            #pragma fragment GRRPResolveFrag
            #define GRRP_PASS_RESOLVE
            #include "Assets/GRRP/ShaderLibrary/Passes.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "GRRPAlbedo"
            Cull Off
            ZTest Always
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex TerrainAlbedoVert
            #pragma fragment TerrainAlbedoFrag

            struct TerrainAlbedoVaryings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            TerrainAlbedoVaryings TerrainAlbedoVert(uint id : SV_VertexID)
            {
                TerrainAlbedoVaryings o;
                o.uv = float2((id << 1) & 2u, id & 2u);
                o.position = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
                return o;
            }

            float4 TerrainAlbedoFrag(TerrainAlbedoVaryings i) : SV_Target
            {
                SurfaceInput input = (SurfaceInput)0;
                input.uv0 = i.uv;
                input.uv0Ddx = ddx(i.uv);
                input.uv0Ddy = ddy(i.uv);
                input.isFrontFace = true;
                input.normalWS = float3(0, 1, 0);
                input.tangentWS = float4(1, 0, 0, -1);
                SurfaceData surface = GRRPDefaultSurface(input);
                GRRPSurface(input, surface);
                return float4(surface.albedo * (1.0 - surface.metallic), 1.0);
            }
            ENDHLSL
        }
    }
}
