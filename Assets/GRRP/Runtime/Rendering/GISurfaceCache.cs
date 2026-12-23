using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class GISurfaceCache : IDisposable
    {
        const int kCapacity = 1 << 17;
        static readonly int s_Config = Shader.PropertyToID("_GISurfaceCacheConfig");
        static readonly int s_Read = Shader.PropertyToID("_GISurfaceCache");
        static readonly int s_Write = Shader.PropertyToID("_GISurfaceCacheWrite");
        static readonly ProfilingSampler s_Reset = new ProfilingSampler("GRRP Global Illumination Reset Surface Cache");

        GraphicsBuffer m_Entries;
        int kClear = -1;
        bool m_Active, m_Valid;
        int m_Revision;
        long m_MaterialRevision;
        Vector3 m_LightVector, m_LightColor;
        Vector2 m_Intensities;
        uint m_Frame;
        float m_SunScale;

        public void Disable()
        {
            m_Active = false;
            m_Valid = false;
        }

        public void ReleaseRuntimeResources()
        {
            Disable();
            if (m_Entries != null && m_Entries.count > 1)
            {
                m_Entries.Dispose();
                m_Entries = null;
            }
        }

        public void Prepare(CommandBuffer cmd, ComputeShader shader, bool enabled, int revision, long materialRevision, uint frame,
            Vector3 direction, Vector3 color, Vector2 intensities)
        {
            if (!enabled)
            {
                ReleaseRuntimeResources();
                return;
            }
            bool reset = !m_Valid || revision != m_Revision || materialRevision != m_MaterialRevision || frame != m_Frame + 1 ||
                (direction - m_LightVector).sqrMagnitude > 0.0004f || color != m_LightColor || intensities != m_Intensities;
            m_Active = true;
            m_Valid = true;
            m_Revision = revision;
            m_MaterialRevision = materialRevision;
            m_Frame = frame;
            m_LightVector = direction;
            m_LightColor = color;
            m_Intensities = intensities;
            m_SunScale = intensities.x;
            if (m_Entries == null || m_Entries.count != kCapacity)
            {
                m_Entries?.Dispose();
                m_Entries = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kCapacity, 32);
                reset = true;
            }
            if (!reset)
                return;
            if (kClear < 0)
                kClear = shader.FindKernel("ClearSurfaceCache");
            using (new ProfilingScope(cmd, s_Reset))
            {
                cmd.SetComputeBufferParam(shader, kClear, s_Write, m_Entries);
                cmd.DispatchCompute(shader, kClear, kCapacity / 128, 1, 1);
            }
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel, bool write)
        {
            m_Entries ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 32);
            cmd.SetComputeVectorParam(shader, s_Config, new Vector4(m_Active ? kCapacity : 0, m_SunScale, 0f, 0f));
            cmd.SetComputeBufferParam(shader, kernel, write ? s_Write : s_Read, m_Entries);
        }

        public void Dispose()
        {
            m_Entries?.Dispose();
            m_Entries = null;
        }
    }
}
