Shader "Hidden/GRRP/StatisticsOverlay"
{
    Properties
    {
        _MainTex ("Font Texture", 2D) = "white" {}
    }
    SubShader
    {
        Pass
        {
            // Text, panels, graphs and bars of RenderStatistics. Vertices are in target pixels
            // with the origin at the top left; uv.z selects solid color (1) or font coverage (0).
            Name "StatisticsOverlay"
            ZTest Always
            ZWrite Off
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag

            Texture2D _MainTex;
            SamplerState sampler_MainTex;
            float4 _StatisticsTarget; // width, height, y sign, unused

            struct Attributes
            {
                float3 position : POSITION;
                float3 uv : TEXCOORD0;
                float4 color : COLOR;
            };

            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 uv : TEXCOORD0;
                float4 color : COLOR;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                float2 ndc = float2(input.position.x / _StatisticsTarget.x * 2.0 - 1.0, 1.0 - input.position.y / _StatisticsTarget.y * 2.0);
                ndc.y *= _StatisticsTarget.z;
                output.position = float4(ndc, 0.0, 1.0);
                output.uv = input.uv;
                output.color = input.color;
                return output;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float coverage = lerp(_MainTex.Sample(sampler_MainTex, input.uv.xy).a, 1.0, input.uv.z);
                return float4(input.color.rgb, input.color.a * coverage);
            }
            ENDHLSL
        }
    }
}
