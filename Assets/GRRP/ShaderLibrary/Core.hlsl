#ifndef GRRP_CORE_INCLUDED
#define GRRP_CORE_INCLUDED

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Packing.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

CBUFFER_START(UnityPerDraw)
    float4x4 unity_ObjectToWorld;
    float4x4 unity_WorldToObject;
    float4 unity_LODFade;
    real4 unity_WorldTransformParams;
    float4 unity_RenderingLayer;
    real4 unity_SHAr;
    real4 unity_SHAg;
    real4 unity_SHAb;
    real4 unity_SHBr;
    real4 unity_SHBg;
    real4 unity_SHBb;
    real4 unity_SHC;
    float4x4 unity_MatrixPreviousM;
    float4x4 unity_MatrixPreviousMI;
    float4 unity_MotionVectorsParams;
CBUFFER_END

float4x4 unity_MatrixV;
float4x4 unity_MatrixInvV;
float4x4 unity_MatrixVP;
float4x4 glstate_matrix_projection;
float4x4 unity_MatrixInvP;
float4x4 unity_MatrixInvVP;
float3 _WorldSpaceCameraPos;
float4 _ProjectionParams;
float4 _ScreenParams;
float4 _ZBufferParams;
float4 unity_OrthoParams;
float4 _Time;
float4 unity_DeltaTime;
float4 _GRRPWindParams0;
float4 _GRRPWindParams1;

float4x4 _GRRPNonJitteredViewProj;
float4x4 _GRRPPrevViewProj;
float4x4 _GRRPInvViewProj;
float4x4 _GRRPRelativeViewProj;
float4x4 _GRRPRelativeNonJitteredViewProj;
float4x4 _GRRPRelativePrevViewProj;
float4x4 _GRRPRelativeInvViewProj;
float3 _GRRPCameraOrigin;
float3 _GRRPPrevCameraOrigin;
float4 _GRRPScreenSize;
float _GRRPTextureDerivativeScale;
float4 _GRRPJitter;
float4 _GRRPVoxelJitter;
float4 _GRRPFrameParams;

#define UNITY_MATRIX_M unity_ObjectToWorld
#define UNITY_MATRIX_I_M unity_WorldToObject
#define UNITY_MATRIX_V unity_MatrixV
#define UNITY_MATRIX_I_V unity_MatrixInvV
#define UNITY_MATRIX_P glstate_matrix_projection
#define UNITY_MATRIX_I_P unity_MatrixInvP
#define UNITY_MATRIX_VP unity_MatrixVP
#define UNITY_MATRIX_I_VP unity_MatrixInvVP
#define UNITY_MATRIX_MV mul(UNITY_MATRIX_V, UNITY_MATRIX_M)
#define UNITY_MATRIX_T_MV transpose(UNITY_MATRIX_MV)
#define UNITY_MATRIX_IT_MV transpose(mul(UNITY_MATRIX_I_M, UNITY_MATRIX_I_V))
#define UNITY_MATRIX_MVP mul(UNITY_MATRIX_VP, UNITY_MATRIX_M)
#define UNITY_PREV_MATRIX_M unity_MatrixPreviousM
#define UNITY_PREV_MATRIX_I_M unity_MatrixPreviousMI
#define UNITY_MATRIX_UNJITTERED_VP _GRRPNonJitteredViewProj
#define UNITY_MATRIX_PREV_VP _GRRPPrevViewProj

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/UnityInstancing.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/SpaceTransforms.hlsl"

SAMPLER(sampler_LinearClamp);
SAMPLER(sampler_LinearRepeat);
SAMPLER(sampler_PointClamp);
SAMPLER(sampler_TrilinearRepeat);

float GRRPFrameIndex() { return _GRRPFrameParams.x; }

float3 GRRPReconstructCameraRelativePosition(float2 uv, float deviceDepth)
{
    float4 ndc = float4(uv * 2.0 - 1.0, deviceDepth, 1.0);
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    float4 relative = mul(_GRRPRelativeInvViewProj, ndc);
    return relative.xyz / relative.w;
}

float3 GRRPReconstructWorldPosition(float2 uv, float deviceDepth)
{
    return _GRRPCameraOrigin + GRRPReconstructCameraRelativePosition(uv, deviceDepth);
}

#endif
