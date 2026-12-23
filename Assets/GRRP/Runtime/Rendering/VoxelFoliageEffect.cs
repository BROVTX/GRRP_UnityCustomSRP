using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class VoxelFoliageEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Owners = Shader.PropertyToID("_FoliageOwners");
            public static readonly int Tiles = Shader.PropertyToID("_FoliageTiles");
            public static readonly int Size = Shader.PropertyToID("_FoliageSize");
            public static readonly int Settings = Shader.PropertyToID("_FoliageSettings");
            public static readonly int Projection = Shader.PropertyToID("_FoliageProjection");
            public static readonly int Reprojection = Shader.PropertyToID("_FoliageReprojection");
            public static readonly int Source = Shader.PropertyToID("_FoliageSource");
            public static readonly int Output = Shader.PropertyToID("_FoliageOutput");
            public static readonly int Guide = Shader.PropertyToID("_FoliageGuide");
            public static readonly int History = Shader.PropertyToID("_FoliageHistory");
            public static readonly int Background = Shader.PropertyToID("_FoliageBackground");
            public static readonly int HistoryOut = Shader.PropertyToID("_FoliageHistoryOut");
            public static readonly int GuideOut = Shader.PropertyToID("_FoliageGuideOut");
            public static readonly int BackgroundOut = Shader.PropertyToID("_FoliageBackgroundOut");
            public static readonly int Coverage = Shader.PropertyToID("_FoliageCoverage");
            public static readonly int CoverageOut = Shader.PropertyToID("_FoliageCoverageOut");
        }

        static readonly ProfilingSampler s_Temporal = new ProfilingSampler("GRRP Voxel Foliage Temporal");
        static readonly ProfilingSampler s_Resolve = new ProfilingSampler("GRRP Voxel Foliage Resolve");
        static readonly Vector2[] s_SubpixelPattern =
        {
            new Vector2(-0.875f, 0.125f), new Vector2(0.625f, -0.625f), new Vector2(-0.375f, 0.875f), new Vector2(0.125f, -0.125f),
            new Vector2(0.875f, -0.375f), new Vector2(-0.625f, 0.625f), new Vector2(0.375f, -0.875f), new Vector2(-0.125f, 0.375f)
        };
        readonly RenderTexture[] m_History = new RenderTexture[2], m_Guide = new RenderTexture[2], m_Coverage = new RenderTexture[2];
        RenderTexture m_Owners, m_Tiles, m_Background;
        ComputeShader m_Shader;
        int kTemporal, kResolve, kTemporalJitter, kResolveJitter, m_Stride, m_Index;
        uint m_LastFrame, m_LastHistoryVersion;
        bool m_Supported, m_JitterSupported, m_Checked, m_Active, m_HasHistory;
        Vector2 m_LastJitter;
        Vector3 m_LastPosition, m_LastForward;
        Matrix4x4 m_LastProjection;
        int m_LastCoverage;
        float m_LastVoxelPixelError, m_SubpixelJitter, m_LastSubpixelJitter;

        public override CameraEffectStage Stage => CameraEffectStage.AfterOpaque;
        public override ProfilingSampler Sampler => Profiling.VoxelFoliage;
        public RenderTexture Owners => m_Active ? m_Owners : null;
        public RenderTexture Tiles => m_Active ? m_Tiles : null;
        public Vector2 Jitter(uint frame) => m_Active ? s_SubpixelPattern[(int)(frame % (uint)s_SubpixelPattern.Length)] * m_SubpixelJitter : Vector2.zero;

        public void Prepare(CameraRenderer renderer, bool geometryAvailable)
        {
            FoliageSettings foliage = renderer.Asset.foliage;
            FoliageDenoiseSettings settings = foliage.denoise;
            CameraType cameraType = renderer.Camera.cameraType;
            m_Active = geometryAvailable && !renderer.UseDlssRayReconstruction && foliage.voxelFoliage && !foliage.cameraTriangleFoliageOnly && settings != null && settings.enabled && settings.strength > 0f &&
                renderer.Asset.debugView == GRRPDebugView.None && (cameraType == CameraType.Game || cameraType == CameraType.SceneView) &&
                Initialize();
            if (!m_Active)
            {
                if (m_Owners != null)
                    ReleaseTargets();
                return;
            }

            m_SubpixelJitter = m_JitterSupported && settings.temporalWeight > 0f ? Mathf.Clamp(settings.subpixelJitter, 0f, 0.5f) : 0f;
            bool jitter = m_SubpixelJitter > 0f;
            int stride = settings.halfResolution ? 2 : 1;
            int width = renderer.Width, height = renderer.Height;
            if (m_Owners != null && m_Owners.width == width && m_Owners.height == height && stride == m_Stride &&
                m_Owners.IsCreated() && m_Background.IsCreated() && (m_Coverage[0] != null) == jitter)
                return;

            ReleaseTargets();
            m_Stride = stride;
            m_Owners = CameraRenderer.Create("GRRP Voxel Owners", width, height, GraphicsFormat.R32_UInt, true);
            m_Tiles = CameraRenderer.Create("GRRP Voxel Tiles", (width + 7) / 8, (height + 7) / 8, GraphicsFormat.R32_UInt, true);
            int filterWidth = (width + stride - 1) / stride, filterHeight = (height + stride - 1) / stride;
            m_Background = CameraRenderer.Create("GRRP Foliage Background", filterWidth, filterHeight, GraphicsFormat.R16G16B16A16_SFloat, true);
            for (int i = 0; i < 2; i++)
            {
                m_History[i] = CameraRenderer.Create("GRRP Foliage History", filterWidth, filterHeight, GraphicsFormat.R16G16B16A16_SFloat, true);
                m_Guide[i] = CameraRenderer.Create("GRRP Foliage Guide", filterWidth, filterHeight, GraphicsFormat.R32G32_UInt, true);
                if (jitter)
                    m_Coverage[i] = CameraRenderer.Create("GRRP Foliage Subpixel Coverage", filterWidth, filterHeight, GraphicsFormat.R32_UInt, true);
            }
        }

        bool Initialize()
        {
            if (m_Checked)
                return m_Supported;

            m_Checked = true;
            m_Shader = GRRPResources.FoliageDenoise;
            if (m_Shader == null || !m_Shader.HasKernel("Temporal") || !m_Shader.HasKernel("Resolve") ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R32G32_UInt, GraphicsFormatUsage.LoadStore) ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.LoadStore))
                return false;

            kTemporal = m_Shader.FindKernel("Temporal");
            kResolve = m_Shader.FindKernel("Resolve");
            m_Supported = m_Shader.IsSupported(kTemporal) && m_Shader.IsSupported(kResolve);
            if (m_Supported && m_Shader.HasKernel("TemporalJitter") && m_Shader.HasKernel("ResolveJitter"))
            {
                kTemporalJitter = m_Shader.FindKernel("TemporalJitter");
                kResolveJitter = m_Shader.FindKernel("ResolveJitter");
                m_JitterSupported = m_Shader.IsSupported(kTemporalJitter) && m_Shader.IsSupported(kResolveJitter);
            }
            return m_Supported;
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            if (!m_Active)
                return;

            FoliageSettings foliage = renderer.Asset.foliage;
            FoliageDenoiseSettings settings = foliage.denoise;
            Camera camera = renderer.Camera;
            Matrix4x4 projection = camera.projectionMatrix;
            Vector3 position = camera.transform.position, forward = camera.transform.forward;
            uint historyVersion = camera.TryGetComponent(out GRRPCamera data) ? data.HistoryVersion : 0u;
            int coverageKey = System.BitConverter.SingleToInt32Bits(foliage.PackedCoverage);
            bool reuse = m_HasHistory && renderer.ValidHistory && renderer.FrameIndex == m_LastFrame + 1 &&
                historyVersion == m_LastHistoryVersion && m_LastCoverage == coverageKey &&
                m_LastVoxelPixelError == foliage.VoxelPixelError && m_LastProjection == projection && m_LastSubpixelJitter == m_SubpixelJitter &&
                Vector3.Dot(m_LastForward, forward) > 0.7071f && (position - m_LastPosition).sqrMagnitude < 64f;

            int old = m_Index;
            m_Index ^= 1;
            int width = renderer.Width, height = renderer.Height;
            int filterWidth = m_Background.width, filterHeight = m_Background.height;
            var shader = m_Shader;
            Vector2 jitter = m_LastJitter - renderer.JitterPixels;
            bool subpixel = m_SubpixelJitter > 0f;
            bool ditheredCoverage = foliage.coverageMode != VoxelCoverageMode.Opaque && foliage.jitterStrength > 0f;
            int temporal = subpixel ? kTemporalJitter : kTemporal;
            int resolve = subpixel ? kResolveJitter : kResolve;
            cmd.SetComputeVectorParam(shader, IDs.Size, new Vector4(filterWidth, filterHeight, m_Tiles.width, m_Tiles.height));
            cmd.SetComputeVectorParam(shader, IDs.Settings, new Vector4(reuse ? Mathf.Clamp(settings.temporalWeight, 0f, 0.99f) : 0f,
                Mathf.Clamp01(settings.temporalClamp), Mathf.Clamp(settings.spatialRadius, 0, 6), Mathf.Clamp01(settings.strength)));
            cmd.SetComputeVectorParam(shader, IDs.Projection, new Vector4(2f / (Mathf.Max(0.01f, Mathf.Abs(projection.m11)) * height),
                camera.orthographic ? 1f : 0f, camera.nearClipPlane, camera.farClipPlane));
            float coverage = ditheredCoverage ? 1f : subpixel ? 2f : 0f;
            cmd.SetComputeVectorParam(shader, IDs.Reprojection, new Vector4(jitter.x / width, jitter.y / height, m_Stride, coverage));

            BindGeometry(cmd, temporal, renderer);
            BindGeometry(cmd, resolve, renderer);
            if (subpixel)
            {
                cmd.SetComputeTextureParam(shader, temporal, IDs.Coverage, m_Coverage[old]);
                cmd.SetComputeTextureParam(shader, temporal, IDs.CoverageOut, m_Coverage[m_Index]);
                cmd.SetComputeTextureParam(shader, resolve, IDs.Coverage, m_Coverage[m_Index]);
            }
            using (new ProfilingScope(cmd, s_Temporal))
            {
                cmd.SetComputeTextureParam(shader, temporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                cmd.SetComputeTextureParam(shader, temporal, IDs.Source, renderer.ColorTarget);
                cmd.SetComputeTextureParam(shader, temporal, IDs.History, m_History[old]);
                cmd.SetComputeTextureParam(shader, temporal, IDs.Guide, m_Guide[old]);
                cmd.SetComputeTextureParam(shader, temporal, IDs.HistoryOut, m_History[m_Index]);
                cmd.SetComputeTextureParam(shader, temporal, IDs.GuideOut, m_Guide[m_Index]);
                cmd.SetComputeTextureParam(shader, temporal, IDs.BackgroundOut, m_Background);
                cmd.DispatchCompute(shader, temporal, (filterWidth + 7) / 8, (filterHeight + 7) / 8, 1);
            }
            using (new ProfilingScope(cmd, s_Resolve))
            {
                cmd.SetComputeTextureParam(shader, resolve, IDs.History, m_History[m_Index]);
                cmd.SetComputeTextureParam(shader, resolve, IDs.Guide, m_Guide[m_Index]);
                cmd.SetComputeTextureParam(shader, resolve, IDs.Background, m_Background);
                cmd.SetComputeTextureParam(shader, resolve, IDs.Output, renderer.ColorTarget);
                cmd.DispatchCompute(shader, resolve, (width + 7) / 8, (height + 7) / 8, 1);
            }

            m_LastFrame = renderer.FrameIndex;
            m_LastHistoryVersion = historyVersion;
            m_LastJitter = renderer.JitterPixels;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastProjection = projection;
            m_LastCoverage = coverageKey;
            m_LastVoxelPixelError = foliage.VoxelPixelError;
            m_LastSubpixelJitter = m_SubpixelJitter;
            m_HasHistory = true;
        }

        void BindGeometry(CommandBuffer cmd, int kernel, CameraRenderer renderer)
        {
            cmd.SetComputeTextureParam(m_Shader, kernel, IDs.Owners, m_Owners);
            cmd.SetComputeTextureParam(m_Shader, kernel, IDs.Tiles, m_Tiles);
            cmd.SetComputeTextureParam(m_Shader, kernel, ShaderIDs.GBuffer1, renderer.GBuffer1);
            cmd.SetComputeTextureParam(m_Shader, kernel, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
        }

        void ReleaseTargets()
        {
            CameraRenderer.Release(ref m_Owners);
            CameraRenderer.Release(ref m_Tiles);
            CameraRenderer.Release(ref m_Background);
            for (int i = 0; i < 2; i++)
            {
                CameraRenderer.Release(ref m_History[i]);
                CameraRenderer.Release(ref m_Guide[i]);
                CameraRenderer.Release(ref m_Coverage[i]);
            }
            m_HasHistory = false;
        }

        public override void ReleaseRuntimeResources()
        {
            ReleaseTargets();
            m_Active = false;
        }

        public override void Dispose() => ReleaseTargets();
    }
}
