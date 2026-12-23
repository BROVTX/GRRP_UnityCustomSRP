using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class LocalShadowHistory : IDisposable
    {
        const GraphicsFormat kFormat = GraphicsFormat.R32G32B32A32_UInt;
        static readonly int s_Previous = Shader.PropertyToID("_GRRPLocalShadowHistory");
        static readonly int s_Output = Shader.PropertyToID("_GRRPLocalShadowHistoryOutput");
        static readonly int s_Temporal = Shader.PropertyToID("_GRRPLocalShadowTemporal");
        static readonly int s_VoxelDelta = Shader.PropertyToID("_GRRPLocalShadowVoxelDelta");
        static readonly int s_CameraDelta = Shader.PropertyToID("_GRRPLocalShadowCameraDelta");
        static readonly int s_HistoryMap = Shader.PropertyToID("_GRRPLocalShadowHistoryMap");

        RenderTexture m_Read, m_Write;
        Vector2 m_LastJitter, m_LastVoxelJitter;
        Vector3 m_LastPosition, m_LastForward;
        Matrix4x4 m_LastProjection;
        uint m_LastFrame;
        bool m_Valid;

        public bool Prepare(CommandBuffer cmd, ComputeShader shader, int kernel, CameraRenderer renderer,
            LocalShadowAtlas atlas, bool enabled)
        {
            if (!enabled || !SystemInfo.IsFormatSupported(kFormat, GraphicsFormatUsage.LoadStore))
            {
                Dispose();
                return false;
            }

            if (!atlas.HasPcssHistoryLights)
            {
                Dispose();
                return false;
            }

            int width = renderer.Width, height = renderer.Height;
            if (m_Read == null || m_Read.width != width || m_Read.height != height)
            {
                Dispose();
                m_Read = CameraRenderer.Create("GRRP Local PCSS History A", width, height, kFormat, true);
                m_Write = CameraRenderer.Create("GRRP Local PCSS History B", width, height, kFormat, true);
                if (!m_Read.IsCreated() || !m_Write.IsCreated())
                {
                    Dispose();
                    return false;
                }
            }

            Camera camera = renderer.Camera;
            Vector3 position = camera.transform.position, forward = camera.transform.forward;
            Matrix4x4 projection = camera.projectionMatrix;
            bool valid = m_Valid && renderer.ValidHistory && m_LastFrame + 1u == renderer.FrameIndex &&
                m_LastProjection == projection && (position - m_LastPosition).sqrMagnitude < 64f &&
                Vector3.Dot(forward, m_LastForward) > 0.7071f;
            uint historyMap = valid ? atlas.HistoryMap : 0u;
            Vector2 jitter = m_LastJitter - renderer.JitterPixels;
            Vector2 voxelDelta = m_LastVoxelJitter - renderer.VoxelJitterPixels;
            float weight = historyMap != 0u ? Mathf.Clamp(renderer.Asset.LocalShadows.pcssHistoryWeight, 0f, 0.95f) : 0f;

            cmd.SetComputeTextureParam(shader, kernel, s_Previous, m_Read);
            cmd.SetComputeTextureParam(shader, kernel, s_Output, m_Write);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.Velocity, renderer.VelocityTarget);
            cmd.SetComputeIntParam(shader, s_HistoryMap, unchecked((int)historyMap));
            cmd.SetComputeVectorParam(shader, s_Temporal, new Vector4(weight, jitter.x / width, jitter.y / height, 0f));
            cmd.SetComputeVectorParam(shader, s_VoxelDelta, new Vector4(voxelDelta.x / width, voxelDelta.y / height, 0f, 0f));
            cmd.SetComputeVectorParam(shader, s_CameraDelta, position - m_LastPosition);

            (m_Read, m_Write) = (m_Write, m_Read);
            m_LastFrame = renderer.FrameIndex;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastProjection = projection;
            m_LastJitter = renderer.JitterPixels;
            m_LastVoxelJitter = renderer.VoxelJitterPixels;
            m_Valid = true;
            return true;
        }

        public void ReleaseRuntimeResources() => Dispose();

        public void Dispose()
        {
            CameraRenderer.Release(ref m_Read);
            CameraRenderer.Release(ref m_Write);
            m_Valid = false;
        }
    }
}
