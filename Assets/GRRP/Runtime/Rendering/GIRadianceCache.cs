using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    // Lumen-style world-space Radiance Cache (4 camera-centered clipmaps mapped into a 4096-probe
    // pool with 8x8 octahedral radiance + hit-distance maps in a 512x512 RGBA16F atlas).
    // Active/stale probe updates are compacted into a job buffer and dispatched indirectly
    // (4 probes x 16 rays per 64-thread group = 100% warp occupancy).
    sealed class GIRadianceCache : IDisposable
    {
        // Must match kGIRadCacheCapacity / kGIRadCacheAtlasProbesX / kGIRadCacheOctRes in GIRadianceCache.hlsl.
        public const int Capacity = 4096;
        const int kAtlasProbesX = 64;
        const int kOctRes = 8;
        const int kAtlasSize = kAtlasProbesX * kOctRes;
        const int kProbeStride = 32;
        const int kMinUpdateBudget = 16;
        const int kMaxUpdateBudget = 1024;

        static readonly int s_Meta = Shader.PropertyToID("_GIRadianceCacheMeta");
        static readonly int s_MetaRead = Shader.PropertyToID("_GIRadianceCacheMetaRead");
        static readonly int s_Counter = Shader.PropertyToID("_GIRadianceCacheCounter");
        static readonly int s_CounterRead = Shader.PropertyToID("_GIRadianceCacheCounterRead");
        static readonly int s_Jobs = Shader.PropertyToID("_GIRadianceCacheJobs");
        static readonly int s_JobsRead = Shader.PropertyToID("_GIRadianceCacheJobsRead");
        static readonly int s_Args = Shader.PropertyToID("_GIRadianceCacheArgs");
        static readonly int s_AtlasWrite = Shader.PropertyToID("_GIRadianceCacheAtlasWrite");
        static readonly int s_Atlas = Shader.PropertyToID("_GIRadianceCacheAtlas");
        static readonly int s_Config = Shader.PropertyToID("_GIRadianceCacheConfig");
        static readonly int s_Frame = Shader.PropertyToID("_GIRadianceCacheFrame");

        static readonly ProfilingSampler s_Clear = new ProfilingSampler("GRRP GI Clear Radiance Cache");

        GraphicsBuffer m_Meta;
        GraphicsBuffer m_Counter;
        GraphicsBuffer m_Jobs;
        GraphicsBuffer m_DispatchArgs;
        RenderTexture m_Atlas;
        int kClear = -1;
        int kClearCounter = -1;
        int kBuildUpdates = -1;
        bool m_Active;
        float m_CellSize = 2f;
        float m_StartDistance = 8f;
        int m_UpdateBudget = 48;
        uint m_Frame;

        public bool Active => m_Active && m_Meta != null && m_Atlas != null && m_DispatchArgs != null;
        public GraphicsBuffer DispatchArgs => m_DispatchArgs;

        public void ReleaseRuntimeResources()
        {
            m_Active = false;
            CameraRenderer.Release(ref m_Atlas);
            if (m_Meta != null && m_Meta.count > 1)
            {
                m_Meta.Dispose();
                m_Meta = null;
            }
            if (m_Jobs != null && m_Jobs.count > 1)
            {
                m_Jobs.Dispose();
                m_Jobs = null;
            }
            if (m_DispatchArgs != null)
            {
                m_DispatchArgs.Dispose();
                m_DispatchArgs = null;
            }
        }

        public void Prepare(CommandBuffer cmd, ComputeShader shader, bool enabled, float cellSize,
            float startDistance, int updateBudget, uint frame, bool reset)
        {
            reset |= (!m_Active && enabled) || Mathf.Abs(m_CellSize - cellSize) > 1e-4f;
            m_Active = enabled;
            m_CellSize = cellSize;
            m_StartDistance = startDistance;
            m_UpdateBudget = Mathf.Clamp(updateBudget, kMinUpdateBudget, kMaxUpdateBudget);
            m_Frame = frame;
            if (!enabled)
            {
                ReleaseRuntimeResources();
                return;
            }

            if (m_Meta == null || m_Meta.count != Capacity)
            {
                m_Meta?.Dispose();
                m_Meta = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, kProbeStride)
                {
                    name = "GRRP GI Radiance Cache Meta"
                };
                reset = true;
            }
            if (m_Counter == null)
            {
                m_Counter = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, 4)
                {
                    name = "GRRP GI Radiance Cache Counter"
                };
            }
            if (m_Jobs == null || m_Jobs.count != kMaxUpdateBudget)
            {
                m_Jobs?.Dispose();
                m_Jobs = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kMaxUpdateBudget, 4)
                {
                    name = "GRRP GI Radiance Cache Jobs"
                };
            }
            if (m_DispatchArgs == null)
            {
                m_DispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 3, 4)
                {
                    name = "GRRP GI Radiance Cache Args"
                };
            }
            if (m_Atlas == null || m_Atlas.width != kAtlasSize)
            {
                CameraRenderer.Release(ref m_Atlas);
                m_Atlas = CameraRenderer.Create("GRRP GI Radiance Cache Atlas", kAtlasSize, kAtlasSize,
                    GraphicsFormat.R16G16B16A16_SFloat, true);
                reset = true;
            }

            if (kClear < 0)
                kClear = shader.FindKernel("ClearRadianceCache");
            if (kClearCounter < 0)
                kClearCounter = shader.FindKernel("ClearRadianceCacheCounter");
            if (kBuildUpdates < 0)
                kBuildUpdates = shader.FindKernel("BuildRadianceCacheUpdates");

            if (reset)
            {
                using (new ProfilingScope(cmd, s_Clear))
                {
                    cmd.SetComputeBufferParam(shader, kClear, s_Meta, m_Meta);
                    cmd.SetComputeTextureParam(shader, kClear, s_AtlasWrite, m_Atlas);
                    cmd.DispatchCompute(shader, kClear, Capacity / 64, 1, 1);
                }
            }
        }

        public void BuildUpdates(CommandBuffer cmd, ComputeShader shader)
        {
            if (!Active)
                return;
            cmd.SetComputeBufferParam(shader, kClearCounter, s_Counter, m_Counter);
            cmd.SetComputeBufferParam(shader, kClearCounter, s_Args, m_DispatchArgs);
            cmd.DispatchCompute(shader, kClearCounter, 1, 1, 1);

            cmd.SetComputeVectorParam(shader, s_Config, ConfigVector());
            cmd.SetComputeIntParam(shader, s_Frame, (int)m_Frame);
            cmd.SetComputeBufferParam(shader, kBuildUpdates, s_Meta, m_Meta);
            cmd.SetComputeBufferParam(shader, kBuildUpdates, s_Counter, m_Counter);
            cmd.SetComputeBufferParam(shader, kBuildUpdates, s_Jobs, m_Jobs);
            cmd.SetComputeBufferParam(shader, kBuildUpdates, s_Args, m_DispatchArgs);
            cmd.DispatchCompute(shader, kBuildUpdates, Capacity / 64, 1, 1);
        }

        void EnsureDummy()
        {
            m_Meta ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, kProbeStride);
            m_Counter ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, 4);
            m_Jobs ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
        }

        Vector4 ConfigVector() => new Vector4(Active ? Capacity : 0, m_CellSize, m_StartDistance, m_UpdateBudget);

        public void BindMark(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureDummy();
            cmd.SetComputeVectorParam(shader, s_Config, ConfigVector());
            cmd.SetComputeIntParam(shader, s_Frame, (int)m_Frame);
            cmd.SetComputeBufferParam(shader, kernel, s_Meta, m_Meta);
        }

        public void BindTrace(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureDummy();
            cmd.SetComputeVectorParam(shader, s_Config, ConfigVector());
            cmd.SetComputeIntParam(shader, s_Frame, (int)m_Frame);
            cmd.SetComputeBufferParam(shader, kernel, s_MetaRead, m_Meta);
            cmd.SetComputeBufferParam(shader, kernel, s_CounterRead, m_Counter);
            cmd.SetComputeBufferParam(shader, kernel, s_JobsRead, m_Jobs);
            cmd.SetComputeTextureParam(shader, kernel, s_AtlasWrite, m_Atlas != null ? (Texture)m_Atlas : Texture2D.blackTexture);
        }

        public void BindRead(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureDummy();
            cmd.SetComputeVectorParam(shader, s_Config, ConfigVector());
            cmd.SetComputeIntParam(shader, s_Frame, (int)m_Frame);
            cmd.SetComputeBufferParam(shader, kernel, s_MetaRead, m_Meta);
            cmd.SetComputeTextureParam(shader, kernel, s_Atlas, m_Atlas != null ? (Texture)m_Atlas : Texture2D.blackTexture);
        }

        public void Dispose()
        {
            m_Meta?.Dispose();
            m_Meta = null;
            m_Counter?.Dispose();
            m_Counter = null;
            m_Jobs?.Dispose();
            m_Jobs = null;
            m_DispatchArgs?.Dispose();
            m_DispatchArgs = null;
            CameraRenderer.Release(ref m_Atlas);
        }
    }
}
