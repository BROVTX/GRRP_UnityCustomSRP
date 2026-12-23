using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // World-space irradiance cache filled by the GI screen probes and read by bounce tracing
    // (multi-bounce GI), Temporal warm-start, and GI upsampling (see GIIrradianceCache.hlsl).
    sealed class GIIrradianceCache : IDisposable
    {
        const int kCapacity = 1 << 18;
        const float kMaxAgeFrames = 300f;
        const float kBlend = 0.08f;
        static readonly int s_Config = Shader.PropertyToID("_GIIrradianceCacheConfig");
        static readonly int s_Entries = Shader.PropertyToID("_GIIrradianceCache");
        static readonly ProfilingSampler s_Clear = new ProfilingSampler("GRRP Global Illumination Clear Irradiance Cache");

        GraphicsBuffer m_Entries;
        int kClear = -1;
        bool m_Active;
        float m_CellSize;

        public void ReleaseRuntimeResources()
        {
            m_Active = false;
            if (m_Entries != null && m_Entries.count > 1)
            {
                m_Entries.Dispose();
                m_Entries = null;
            }
        }

        public void Prepare(CommandBuffer cmd, ComputeShader shader, bool enabled, float cellSize, bool reset)
        {
            reset |= !m_Active && enabled;
            m_Active = enabled;
            m_CellSize = cellSize;
            if (!enabled)
            {
                ReleaseRuntimeResources();
                return;
            }
            if (m_Entries == null || m_Entries.count != kCapacity)
            {
                m_Entries?.Dispose();
                m_Entries = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kCapacity, 16) { name = "GRRP GI Irradiance Cache" };
                reset = true;
            }
            if (!reset)
                return;
            if (kClear < 0)
                kClear = shader.FindKernel("ClearIrradianceCache");
            using (new ProfilingScope(cmd, s_Clear))
            {
                cmd.SetComputeBufferParam(shader, kClear, s_Entries, m_Entries);
                cmd.DispatchCompute(shader, kClear, kCapacity / 128, 1, 1);
            }
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            m_Entries ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16) { name = "GRRP GI Irradiance Cache" };
            bool active = m_Active && m_Entries.count == kCapacity;
            cmd.SetComputeVectorParam(shader, s_Config, new Vector4(active ? kCapacity : 0, m_CellSize, kMaxAgeFrames, kBlend));
            cmd.SetComputeBufferParam(shader, kernel, s_Entries, m_Entries);
        }

        public void Dispose()
        {
            m_Entries?.Dispose();
            m_Entries = null;
        }
    }
}
