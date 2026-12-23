using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class VolumetricFog : IDisposable
    {
        static readonly int s_Volume = Shader.PropertyToID("_GRRPFogVolume");
        static readonly int s_Output = Shader.PropertyToID("_GRRPFogVolumeOut");
        static readonly int s_Params = Shader.PropertyToID("_GRRPFogVolumeParams");
        static readonly int s_Grid = Shader.PropertyToID("_GRRPFogGrid");
        static readonly ProfilingSampler s_Sampler = new("GRRP Volumetric Fog");
        const GraphicsFormat kFormat = GraphicsFormat.R16G16B16A16_SFloat;
        const float kMinRayTracedShadowDistance = 256f;
        RenderTexture m_Grid;
        Texture2DArray m_Empty;
        ComputeShader m_Shader;
        ComputeShader m_RayTracedShader;
        int m_Kernel = -1;
        int m_RayTracedKernel = -1;
        bool m_Checked;
        bool m_CheckedRayTraced;
        bool m_Active;
        Vector4 m_LastVolumeParams;

        public void Render(CommandBuffer cmd, Camera camera, int width, int height, GRRPWorld world, ShadowRenderer shadows,
            CameraRenderer renderer = null, bool rayTracedShadows = false)
        {
            Fog fog = VolumeManager.instance.stack.GetComponent<Fog>();
            bool enabled = fog != null && fog.active && fog.enabled.value && fog.density.value > 0f;
            m_Active = false;
            float distance = enabled ? Mathf.Min(camera.farClipPlane, fog.volumetricDistance.value) : 0f;
            if (enabled && fog.volumetric.value && distance > fog.startDistance.value)
            {
                bool useRayTraced = rayTracedShadows && renderer != null && renderer.SceneTracing.RayTracingReady && SupportedRayTraced();
                if (useRayTraced || Supported())
                {
                    int tile = fog.tileSize.value;
                    int x = (width + tile - 1) / tile, y = (height + tile - 1) / tile, z = fog.depthSlices.value;
                    Ensure(x, y, z);
                    m_Active = m_Grid.IsCreated();
                    if (m_Active)
                    {
                        using (new ProfilingScope(cmd, s_Sampler))
                        {
                            Vector4 volumeParams = new Vector4(z, distance, camera.orthographic ? 1f : 0f, camera.nearClipPlane);
                            Vector4 gridParams = new Vector4(x, y, 1f / x, 1f / y);
                            PathTracing pt = useRayTraced ? PathTracingEffect.Settings : null;
                            float maxShadowDist = pt != null ? pt.maxRayDistance.value : Mathf.Max(distance * 2f, kMinRayTracedShadowDistance);
                            if (useRayTraced && renderer.SceneTracing.DispatchVolumetricFog(cmd, renderer, world, m_Grid,
                                in volumeParams, in gridParams, maxShadowDist, m_RayTracedShader, m_RayTracedKernel))
                            {
                            }
                            else if (Supported())
                            {
                                cmd.SetComputeVectorParam(m_Shader, s_Params, volumeParams);
                                cmd.SetComputeVectorParam(m_Shader, s_Grid, gridParams);
                                cmd.SetComputeBufferParam(m_Shader, m_Kernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
                                if (shadows.Atlas != null)
                                    cmd.SetComputeTextureParam(m_Shader, m_Kernel, ShaderIDs.ShadowAtlas, shadows.Atlas, 0, RenderTextureSubElement.Depth);
                                else
                                    cmd.SetComputeTextureParam(m_Shader, m_Kernel, ShaderIDs.ShadowAtlas, Texture2D.blackTexture);
                                shadows.BindVirtualSampling(cmd, m_Shader, m_Kernel);
                                cmd.SetComputeTextureParam(m_Shader, m_Kernel, s_Output, m_Grid);
                                cmd.DispatchCompute(m_Shader, m_Kernel, (x + 7) / 8, (y + 7) / 8, 1);
                            }
                            else
                            {
                                m_Active = false;
                            }
                        }
                    }
                }
            }
            if (!m_Active && m_Grid != null)
                CameraRenderer.Release(ref m_Grid);
            m_LastVolumeParams = new Vector4(m_Active ? m_Grid.volumeDepth : 0f, m_Active ? distance : 0f,
                camera.orthographic ? 1f : 0f, camera.nearClipPlane);
            cmd.SetGlobalVector(s_Params, m_LastVolumeParams);
            cmd.SetGlobalTexture(s_Volume, Texture);
        }

        Texture Texture
        {
            get
            {
                if (m_Active)
                    return m_Grid;
                m_Empty ??= new Texture2DArray(1, 1, 1, TextureFormat.RGBA32, false, true)
                    { name = "GRRP Empty Fog Volume", hideFlags = HideFlags.HideAndDontSave };
                return m_Empty;
            }
        }

        internal Texture VolumeTexture => m_Active && m_Grid != null ? (Texture)m_Grid : null;
        internal Vector4 VolumeParams => m_LastVolumeParams;

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeTextureParam(shader, kernel, s_Volume, Texture);
        }

        bool Supported()
        {
            if (!m_Checked)
            {
                m_Checked = true;
                m_Shader = GRRPResources.VolumetricFog;
                if (m_Shader != null && SystemInfo.supports2DArrayTextures && SystemInfo.IsFormatSupported(kFormat, GraphicsFormatUsage.LoadStore) &&
                    m_Shader.HasKernel("Integrate"))
                {
                    int kernel = m_Shader.FindKernel("Integrate");
                    if (m_Shader.IsSupported(kernel))
                        m_Kernel = kernel;
                }
            }
            return m_Kernel >= 0;
        }

        bool SupportedRayTraced()
        {
            bool formatReady = SystemInfo.supports2DArrayTextures &&
                               SystemInfo.IsFormatSupported(kFormat, GraphicsFormatUsage.LoadStore);
            if (!m_CheckedRayTraced)
            {
                m_CheckedRayTraced = true;
                if (RayTracingScene.Supported && formatReady)
                {
                    m_RayTracedShader = GRRPResources.VolumetricFogRayTraced;
                    RayTracingScene.TryFindKernel(m_RayTracedShader, "IntegrateRayTraced", out m_RayTracedKernel);
                }
            }
            return formatReady && (RayTracingScene.NativeSupported || m_RayTracedKernel >= 0);
        }

        void Ensure(int width, int height, int slices)
        {
            if (m_Grid != null && m_Grid.width == width && m_Grid.height == height && m_Grid.volumeDepth == slices && m_Grid.IsCreated())
                return;
            CameraRenderer.Release(ref m_Grid);
            var desc = new RenderTextureDescriptor(width, height, kFormat, GraphicsFormat.None, 1)
                { dimension = TextureDimension.Tex2DArray, volumeDepth = slices, enableRandomWrite = true };
            m_Grid = new RenderTexture(desc)
                { name = "GRRP Fog Integrated Froxels", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            m_Grid.Create();
        }

        public void Dispose()
        {
            CameraRenderer.Release(ref m_Grid);
            CoreUtils.Destroy(m_Empty);
        }
    }
}
