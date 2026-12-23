Shader "GRRP/Lit Separate Maps"
{
    Properties
    {
        [MainTexture] _BaseMap("Base Map", 2D) = "white" {}
        [MainColor] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        [Normal] _NormalMap("Normal Map", 2D) = "bump" {}
        _NormalScale("Normal Scale", Range(0, 2)) = 1
        [ToggleUI] _Tessellation("Tessellation", Float) = 0
        _DisplacementMap("Height Map (R)", 2D) = "gray" {}
        _DisplacementHeight("Height Amplitude", Float) = 0.05
        _DisplacementCenter("Height Center", Range(0, 1)) = 0.5
        _MetallicMap("Metallic Map (R)", 2D) = "white" {}
        _Metallic("Metallic", Range(0, 1)) = 0
        [ToggleUI] _UseRoughness("Use Roughness", Float) = 0
        _SmoothnessMap("Smoothness / Roughness Map (R)", 2D) = "white" {}
        _Smoothness("Smoothness", Range(0, 1)) = 0.5
        _Roughness("Roughness", Range(0, 1)) = 1
        _OcclusionMap("Occlusion Map (R)", 2D) = "white" {}
        _OcclusionStrength("Occlusion", Range(0, 1)) = 1
        _Specular("Specular", Range(0, 1)) = 0.5
        _EmissionMap("Emission Map", 2D) = "white" {}
        [HDR] _EmissionColor("Emission Color", Color) = (0, 0, 0, 1)
        _Cutoff("Alpha Cutoff", Range(0, 1)) = 0.5
        [Toggle] _Foliage("Foliage", Float) = 0
        [Toggle] _Impostor("Bake Distant Impostor", Float) = 0
        _Translucency("Translucency", Range(0, 1)) = 0.5
        _VoxelResolution("Voxel Resolution", Float) = 32
        _VoxelDistance("Voxel Min Distance", Float) = 0
        [Toggle] _VertexColor("Vertex Color Tint", Float) = 0

        [HideInInspector] _Surface("Surface", Float) = 0
        [HideInInspector] _AlphaClip("Alpha Clip", Float) = 0
        [HideInInspector] _Cull("Cull", Float) = 2
        [HideInInspector] _SrcBlend("Src Blend", Float) = 1
        [HideInInspector] _DstBlend("Dst Blend", Float) = 0
        [HideInInspector] _ZWrite("ZWrite", Float) = 1
    }

    SubShader
    {
        Tags { "RenderPipeline" = "GRRP" "RenderType" = "Opaque" "Queue" = "Geometry" }

        HLSLINCLUDE
        #pragma target 5.0
        #pragma shader_feature_local _NORMALMAP
        #pragma shader_feature_local _METALLICMAP
        #pragma shader_feature_local _SMOOTHNESSMAP
        #pragma shader_feature_local _OCCLUSIONMAP
        #pragma shader_feature_local _USE_ROUGHNESS
        #pragma shader_feature_local _EMISSION
        #pragma shader_feature_local _ALPHATEST_ON
        #include "Assets/GRRP/ShaderLibrary/Core.hlsl"
        #include "LitSeparateMapsSurface.hlsl"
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
            Name "GRRPGBuffer"
            Tags { "LightMode" = "GRRPGBuffer" }
            Cull [_Cull]
            ZTest LEqual
            ZWrite On

            HLSLPROGRAM
            #pragma vertex GRRPVert
            #pragma fragment GRRPGBufferFrag
            #pragma multi_compile_instancing
            #define GRRP_PASS_GBUFFER
            #include "Assets/GRRP/ShaderLibrary/Passes.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            Cull [_Cull]
            ZTest LEqual
            ZWrite On
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex GRRPVert
            #pragma fragment GRRPShadowFrag
            #pragma multi_compile_instancing
            #define GRRP_PASS_SHADOW
            #include "Assets/GRRP/ShaderLibrary/Passes.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "GRRPPreview"
            Tags { "LightMode" = "GRRPPreview" }
            Cull [_Cull]
            ZTest LEqual
            ZWrite On

            HLSLPROGRAM
            #pragma vertex GRRPVert
            #pragma fragment GRRPPreviewFrag
            #define GRRP_PASS_PREVIEW
            #include "Assets/GRRP/ShaderLibrary/Passes.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "GRRPForward"
            Tags { "LightMode" = "GRRPForward" }
            Cull [_Cull]
            ZTest LEqual
            ZWrite [_ZWrite]
            Blend [_SrcBlend] [_DstBlend]

            HLSLPROGRAM
            #pragma vertex GRRPVert
            #pragma fragment GRRPForwardFrag
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ALPHAPREMULTIPLY_ON
            #define GRRP_PASS_FORWARD
            #include "Assets/GRRP/ShaderLibrary/Passes.hlsl"
            ENDHLSL
        }
    }

    CustomEditor "GRRP.Editor.LitSeparateMapsShaderGUI"
}
