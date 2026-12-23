using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class ScreenDepthHierarchy : IDisposable
    {
        static readonly int s_Source = Shader.PropertyToID("_GIScreenDepthSource");
        static readonly int s_Previous = Shader.PropertyToID("_GIScreenDepthPrevious");
        static readonly int s_Destination = Shader.PropertyToID("_GIScreenDepthDestination");
        static readonly int s_Sizes = Shader.PropertyToID("_GIScreenDepthSizes");
        static readonly int s_Hierarchy = Shader.PropertyToID("_GRRPScreenDepthHierarchy");
        static readonly int s_Config = Shader.PropertyToID("_GRRPScreenDepthConfig");
        static readonly ProfilingSampler s_Build = new ProfilingSampler("GRRP Screen Depth Hierarchy");

        RenderTexture m_Bounds;
        ComputeShader m_Shader;
        int kFirst, kReduce;
        bool m_Active;

        public void Prepare(CommandBuffer cmd, CameraRenderer renderer, bool enabled)
        {
            m_Active = enabled;
            if (!enabled)
            {
                CameraRenderer.Release(ref m_Bounds);
                return;
            }
            if (m_Shader == null)
            {
                m_Shader = GRRPResources.ScreenDepthHierarchy;
                kFirst = m_Shader.FindKernel("FirstLevel");
                kReduce = m_Shader.FindKernel("Reduce");
            }

            int width = (renderer.Width + 1) / 2, height = (renderer.Height + 1) / 2;
            if (m_Bounds == null || m_Bounds.width != width || m_Bounds.height != height || !m_Bounds.IsCreated())
            {
                CameraRenderer.Release(ref m_Bounds);
                m_Bounds = CameraRenderer.Create("GRRP GI Depth Bounds", width, height, GraphicsFormat.R32G32_SFloat, true, true);
            }

            using (new ProfilingScope(cmd, s_Build))
            {
                cmd.SetComputeTextureParam(m_Shader, kFirst, s_Source, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_Shader, kFirst, s_Destination, m_Bounds, 0);
                cmd.SetComputeIntParams(m_Shader, s_Sizes, renderer.Width, renderer.Height, width, height);
                cmd.DispatchCompute(m_Shader, kFirst, (width + 7) / 8, (height + 7) / 8, 1);
                int levels = Mathf.Min(6, m_Bounds.mipmapCount);
                for (int level = 1; level < levels; level++)
                {
                    int w = Mathf.Max(1, width >> level), h = Mathf.Max(1, height >> level);
                    cmd.SetComputeIntParams(m_Shader, s_Sizes, Mathf.Max(1, width >> (level - 1)),
                        Mathf.Max(1, height >> (level - 1)), w, h);
                    cmd.SetComputeTextureParam(m_Shader, kReduce, s_Previous, m_Bounds, level - 1);
                    cmd.SetComputeTextureParam(m_Shader, kReduce, s_Destination, m_Bounds, level);
                    cmd.DispatchCompute(m_Shader, kReduce, (w + 7) / 8, (h + 7) / 8, 1);
                }
            }
        }

        internal Texture HierarchyTexture => m_Active && m_Bounds != null ? (Texture)m_Bounds : null;
        internal int LevelCount => m_Active && m_Bounds != null ? Mathf.Min(6, m_Bounds.mipmapCount) : 0;

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            Texture bounds = m_Active ? (Texture)m_Bounds : Texture2D.blackTexture;
            cmd.SetComputeTextureParam(shader, kernel, s_Hierarchy, bounds);
            cmd.SetComputeIntParams(shader, s_Config, bounds.width, bounds.height, m_Active ? Mathf.Min(6, m_Bounds.mipmapCount) : 0, 0);
        }

        // Binds an empty hierarchy, which disables screen traces.
        public static void BindEmpty(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeTextureParam(shader, kernel, s_Hierarchy, Texture2D.blackTexture);
            cmd.SetComputeIntParams(shader, s_Config, 1, 1, 0, 0);
        }

        public void Dispose() => CameraRenderer.Release(ref m_Bounds);
    }
}
