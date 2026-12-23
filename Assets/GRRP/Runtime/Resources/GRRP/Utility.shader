Shader "Hidden/GRRP/Utility"
{
    SubShader
    {
        Tags { "RenderPipeline" = "GRRP" }
        ZTest Always
        ZWrite Off
        Cull Off

        HLSLINCLUDE
        #pragma target 5.0
        #include "Assets/GRRP/ShaderLibrary/Core.hlsl"

        Texture2D _SourceTexture;
        Texture2D<float> _GRRPDepth;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings Vert(uint vertexID : SV_VertexID)
        {
            Varyings o;
            float2 uv = float2((vertexID << 1) & 2, vertexID & 2);
            o.positionCS = float4(uv * 2.0 - 1.0, UNITY_NEAR_CLIP_VALUE, 1.0);
            o.uv = uv;
            return o;
        }
        ENDHLSL

        Pass
        {
            Name "AlphaExtract"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                return _SourceTexture.SampleLevel(sampler_LinearRepeat, i.uv, 0).aaaa;
            }
            ENDHLSL
        }

        Pass
        {
            Name "AlbedoExtract"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                // Derivatives of the small target select the source mip, so the slice is prefiltered.
                return float4(_SourceTexture.Sample(sampler_LinearRepeat, i.uv).rgb, 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "CopyDepth"
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float Frag(Varyings i) : SV_Depth
            {
                return _GRRPDepth.Load(int3(i.positionCS.xy, 0));
            }
            ENDHLSL
        }

        Pass
        {
            Name "ClearDepthTile"
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float Frag(Varyings input) : SV_Depth
            {
#if UNITY_REVERSED_Z
                return 0.0;
#else
                return 1.0;
#endif
            }
            ENDHLSL
        }

        Pass
        {
            Name "HeightExtract"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float Frag(Varyings i) : SV_Target
            {
                return _SourceTexture.Sample(sampler_LinearClamp, i.uv).r;
            }
            ENDHLSL
        }
    }
}
