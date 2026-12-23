Shader "Hidden/GRRP/Final"
{
    SubShader
    {
        Tags { "RenderPipeline" = "GRRP" }
        ZTest Always
        Cull Off

        HLSLINCLUDE
        #pragma target 5.0

        Texture2D<float4> _Source;
        Texture2D<float> _GRRPDepth;
        SamplerState sampler_LinearClamp;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings Vert(uint vertexID : SV_VertexID)
        {
            Varyings o;
            float2 uv = float2((vertexID << 1) & 2, vertexID & 2);
            o.positionCS = float4(uv * 2.0 - 1.0, 0.5, 1.0);
            o.uv = uv;
            return o;
        }

        float2 SourceUV(float2 uv, bool flip)
        {
            return flip ? float2(uv.x, 1.0 - uv.y) : uv;
        }

        float LoadDepth(float2 uv)
        {
            uint width, height;
            _GRRPDepth.GetDimensions(width, height);
            int2 coord = clamp(int2(uv * float2(width, height)), 0, int2(width, height) - 1);
            return _GRRPDepth.Load(int3(coord, 0));
        }

        float4 Copy(Varyings i) : SV_Target
        {
            return float4(_Source.SampleLevel(sampler_LinearClamp, SourceUV(i.uv, false), 0).rgb, 1.0);
        }

        float4 CopyFlip(Varyings i) : SV_Target
        {
            return float4(_Source.SampleLevel(sampler_LinearClamp, SourceUV(i.uv, true), 0).rgb, 1.0);
        }

        float4 CopyDepth(Varyings i, out float depth : SV_Depth) : SV_Target
        {
            float2 uv = SourceUV(i.uv, false);
            depth = LoadDepth(uv);
            return float4(_Source.SampleLevel(sampler_LinearClamp, uv, 0).rgb, 1.0);
        }

        float4 CopyDepthFlip(Varyings i, out float depth : SV_Depth) : SV_Target
        {
            float2 uv = SourceUV(i.uv, true);
            depth = LoadDepth(uv);
            return float4(_Source.SampleLevel(sampler_LinearClamp, uv, 0).rgb, 1.0);
        }
        ENDHLSL

        Pass
        {
            Name "Copy"
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Copy
            ENDHLSL
        }

        Pass
        {
            Name "CopyFlip"
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment CopyFlip
            ENDHLSL
        }

        Pass
        {
            Name "CopyDepth"
            ZWrite On
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment CopyDepth
            ENDHLSL
        }

        Pass
        {
            Name "CopyDepthFlip"
            ZWrite On
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment CopyDepthFlip
            ENDHLSL
        }
    }
}
