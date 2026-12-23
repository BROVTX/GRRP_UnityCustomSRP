Shader "Hidden/GRRP/ClusterTessellation"
{
    SubShader
    {
        Tags { "RenderPipeline" = "GRRP" }
        Cull Off
        ZTest LEqual
        ZWrite On

        HLSLINCLUDE
        #pragma target 5.0
        #pragma require tessellation tesshw
        #pragma only_renderers d3d11
        #include "Assets/GRRP/ShaderLibrary/Core.hlsl"
        ENDHLSL

        Pass
        {
            Name "Visibility"
            HLSLPROGRAM
            #pragma vertex TessVert
            #pragma hull TessHull
            #pragma domain TessDomain
            #pragma fragment TessVisibility
            #include "Assets/GRRP/ShaderLibrary/Geometry/TessellationRaster.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "Shadow"
            ColorMask 0
            HLSLPROGRAM
            #pragma vertex TessVert
            #pragma hull TessHull
            #pragma domain TessDomain
            #pragma fragment TessDepth
            #define GRRP_TESS_SHADOW
            #include "Assets/GRRP/ShaderLibrary/Geometry/TessellationRaster.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "Visibility Wire"
            HLSLPROGRAM
            #pragma require geometry
            #pragma vertex TessVert
            #pragma hull TessHull
            #pragma domain TessDomain
            #pragma geometry TessWire
            #pragma fragment TessVisibility
            #define GRRP_TESS_WIRE_DEBUG
            #include "Assets/GRRP/ShaderLibrary/Geometry/TessellationRaster.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "Visibility Overdraw"
            HLSLPROGRAM
            #pragma vertex TessVert
            #pragma hull TessHull
            #pragma domain TessDomain
            #pragma fragment TessVisibility
            #define GRRP_TESS_OVERDRAW
            #include "Assets/GRRP/ShaderLibrary/Geometry/TessellationRaster.hlsl"
            ENDHLSL
        }
    }
}
