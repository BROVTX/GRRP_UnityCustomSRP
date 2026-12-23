using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    // Noise volumes of the clouds, generated once and shared by every camera.
    static class CloudNoise
    {
        public const int ShapeSize = 128;
        public const int DetailSize = 32;

        static readonly int s_NoiseOut = Shader.PropertyToID("_CloudNoiseOut");
        static RenderTexture s_Shape, s_Detail;
        static int s_Users;

        public static RenderTexture Shape => s_Shape;
        public static RenderTexture Detail => s_Detail;

        public static void Acquire() => s_Users++;

        public static void Release()
        {
            if (--s_Users > 0)
                return;
            CameraRenderer.Release(ref s_Shape);
            CameraRenderer.Release(ref s_Detail);
        }

        // Generates the volumes into cmd when they do not exist yet.
        public static void Ensure(CommandBuffer cmd, ComputeShader shader, int shapeKernel, int detailKernel)
        {
            if (s_Shape != null && s_Shape.IsCreated() && s_Detail != null && s_Detail.IsCreated())
                return;
            CameraRenderer.Release(ref s_Shape);
            CameraRenderer.Release(ref s_Detail);
            s_Shape = CreateVolume("GRRP Cloud Shape", ShapeSize);
            s_Detail = CreateVolume("GRRP Cloud Detail", DetailSize);
            cmd.SetComputeTextureParam(shader, shapeKernel, s_NoiseOut, s_Shape);
            cmd.DispatchCompute(shader, shapeKernel, ShapeSize / 4, ShapeSize / 4, ShapeSize / 4);
            cmd.SetComputeTextureParam(shader, detailKernel, s_NoiseOut, s_Detail);
            cmd.DispatchCompute(shader, detailKernel, DetailSize / 4, DetailSize / 4, DetailSize / 4);
        }

        static RenderTexture CreateVolume(string name, int size)
        {
            var texture = new RenderTexture(new RenderTextureDescriptor(size, size, GraphicsFormat.R8G8B8A8_UNorm, 0)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = size,
                enableRandomWrite = true,
                msaaSamples = 1
            })
            {
                name = name,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }
    }

    // Volumetric clouds of the Clouds volume component. Ray marches the layer at half resolution
    // before lighting and accumulates it over frames; deferred lighting composites it over the sky
    // and distant surfaces and, when the clouds affect lighting, shadows the sun and dims the sky.
    sealed class CloudsEffect : CameraEffect
    {
        const int kShadowResolution = 256;
        const float kHistoryWeight = 0.9f;
        // Extinction per meter of a cloud at density 1.
        const float kExtinction = 0.04f;

        static readonly int s_Layer = Shader.PropertyToID("_GRRPCloudLayer");
        static readonly int s_Flags = Shader.PropertyToID("_GRRPCloudFlags");
        static readonly int s_ShadowParams = Shader.PropertyToID("_GRRPCloudShadowParams");
        static readonly int s_CloudTexture = Shader.PropertyToID("_GRRPCloudTexture");
        static readonly int s_CloudShadow = Shader.PropertyToID("_GRRPCloudShadow");
        static readonly int s_Shape = Shader.PropertyToID("_CloudShape");
        static readonly int s_Detail = Shader.PropertyToID("_CloudDetail");
        static readonly int s_ShadowOut = Shader.PropertyToID("_CloudShadowOut");
        static readonly int s_CurrentOut = Shader.PropertyToID("_CloudCurrentOut");
        static readonly int s_DistanceOut = Shader.PropertyToID("_CloudDistanceOut");
        static readonly int s_Current = Shader.PropertyToID("_CloudCurrent");
        static readonly int s_Distance = Shader.PropertyToID("_CloudDistance");
        static readonly int s_History = Shader.PropertyToID("_CloudHistory");
        static readonly int s_Output = Shader.PropertyToID("_CloudOutput");
        static readonly int s_ShapeParams = Shader.PropertyToID("_CloudShapeParams");
        static readonly int s_Wind = Shader.PropertyToID("_CloudWind");
        static readonly int s_Lighting = Shader.PropertyToID("_CloudLighting");
        static readonly int s_Sun = Shader.PropertyToID("_CloudSun");
        static readonly int s_Ambient = Shader.PropertyToID("_CloudAmbient");
        static readonly int s_Size = Shader.PropertyToID("_CloudSize");
        static readonly int s_ShadowResolution = Shader.PropertyToID("_CloudShadowResolution");

        readonly ComputeShader m_Shader;
        readonly int kShape, kDetail, kShadow, kTrace, kTemporal;
        readonly RenderTexture[] m_History = new RenderTexture[2];
        RenderTexture m_Current, m_Distance, m_Shadow;
        int m_Index;
        bool m_HistoryValid;
        bool m_Active, m_Shadows;
        Vector4 m_LayerParams, m_FlagParams, m_ShadowParams;

        public CloudsEffect()
        {
            m_Shader = GRRPResources.Clouds;
            if (m_Shader == null)
                return;
            kShape = m_Shader.FindKernel("GenerateShape");
            kDetail = m_Shader.FindKernel("GenerateDetail");
            kShadow = m_Shader.FindKernel("Shadow");
            kTrace = m_Shader.FindKernel("Trace");
            kTemporal = m_Shader.FindKernel("Temporal");
            CloudNoise.Acquire();
        }

        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.Clouds;

        static Clouds Settings => VolumeManager.instance.stack.GetComponent<Clouds>();

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer camera)
        {
            Clouds settings = Settings;
            CameraType type = camera.Camera.cameraType;
            m_Active = m_Shader != null && settings != null && settings.IsActive && (type == CameraType.Game || type == CameraType.SceneView);
            m_Shadows = m_Active && settings.affectLighting.value && settings.shadowStrength.value > 0f;
            if (!m_Active)
            {
                m_HistoryValid = false;
                ReleaseTargets();
                return;
            }

            CloudNoise.Ensure(cmd, m_Shader, kShape, kDetail);
            int width = Mathf.Max(1, (camera.Width + 1) / 2);
            int height = Mathf.Max(1, (camera.Height + 1) / 2);
            EnsureTargets(width, height);

            float baseAltitude = settings.baseAltitude.value;
            float top = baseAltitude + settings.thickness.value;
            m_LayerParams = new Vector4(baseAltitude, top, settings.maxDistance.value, 0f);
            float time = Application.isPlaying ? Time.time : Time.realtimeSinceStartup;
            float windAngle = settings.windDirection.value * Mathf.Deg2Rad;
            Vector3 wind = new Vector3(Mathf.Sin(windAngle), 0f, Mathf.Cos(windAngle)) * (settings.windSpeed.value * time);
            // Clouds drift with the wind: sample the noise against it.
            wind = -wind;
            Vector3 camera3 = camera.Camera.transform.position;
            float extent = settings.shadowDistance.value;
            float texel = extent / kShadowResolution;
            m_ShadowParams = new Vector4(Mathf.Round(camera3.x / texel) * texel, Mathf.Round(camera3.z / texel) * texel, extent, settings.shadowStrength.value);
            float skyLight = 1f - settings.ambientDimming.value * settings.coverage.value * Mathf.Clamp01(settings.density.value);
            m_FlagParams = new Vector4(1f, m_Shadows ? 1f : 0f, skyLight, 0f);

            var cs = m_Shader;
            Vector3 sun = world.Lighting.MainLightColor * settings.sunIntensity.value;
            cmd.SetComputeVectorParam(cs, s_Layer, m_LayerParams);
            cmd.SetComputeVectorParam(cs, s_Flags, m_FlagParams);
            cmd.SetComputeVectorParam(cs, s_ShadowParams, m_ShadowParams);
            cmd.SetComputeVectorParam(cs, s_ShapeParams, new Vector4(1f / settings.shapeSize.value, 1f / settings.detailSize.value,
                settings.detailStrength.value, settings.coverage.value));
            cmd.SetComputeVectorParam(cs, s_Wind, new Vector4(wind.x, wind.y, wind.z, settings.density.value * kExtinction));
            cmd.SetComputeVectorParam(cs, s_Lighting, new Vector4(settings.silverLining.value, settings.steps.value, m_HistoryValid ? kHistoryWeight : 0f, 0f));
            cmd.SetComputeVectorParam(cs, s_Sun, new Vector4(sun.x, sun.y, sun.z, 0f));
            cmd.SetComputeVectorParam(cs, s_Ambient, new Vector4(settings.ambientIntensity.value, 0f, 0f, 0f));
            cmd.SetComputeVectorParam(cs, s_Size, new Vector4(width, height, 1f / width, 1f / height));
            cmd.SetComputeIntParam(cs, s_ShadowResolution, kShadowResolution);

            if (m_Shadows)
            {
                BindNoise(cmd, kShadow);
                cmd.SetComputeTextureParam(cs, kShadow, s_ShadowOut, m_Shadow);
                cmd.DispatchCompute(cs, kShadow, kShadowResolution / 8, kShadowResolution / 8, 1);
            }

            BindNoise(cmd, kTrace);
            cmd.SetComputeBufferParam(cs, kTrace, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
            cmd.SetComputeTextureParam(cs, kTrace, ShaderIDs.Depth, camera.DepthTarget, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(cs, kTrace, s_CurrentOut, m_Current);
            cmd.SetComputeTextureParam(cs, kTrace, s_DistanceOut, m_Distance);
            cmd.DispatchCompute(cs, kTrace, (width + 7) / 8, (height + 7) / 8, 1);

            int previous = m_Index;
            m_Index ^= 1;
            cmd.SetComputeTextureParam(cs, kTemporal, s_Current, m_Current);
            cmd.SetComputeTextureParam(cs, kTemporal, s_Distance, m_Distance);
            cmd.SetComputeTextureParam(cs, kTemporal, s_History, m_History[previous]);
            cmd.SetComputeTextureParam(cs, kTemporal, s_Output, m_History[m_Index]);
            cmd.DispatchCompute(cs, kTemporal, (width + 7) / 8, (height + 7) / 8, 1);
            m_HistoryValid = true;
        }

        void BindNoise(CommandBuffer cmd, int kernel)
        {
            cmd.SetComputeTextureParam(m_Shader, kernel, s_Shape, CloudNoise.Shape);
            cmd.SetComputeTextureParam(m_Shader, kernel, s_Detail, CloudNoise.Detail);
        }

        internal void GetLightingResources(out Vector4 layer, out Vector4 flags, out Vector4 shadowParams,
            out Texture cloudTexture, out Texture cloudShadow)
        {
            bool active = m_Active && m_History[m_Index] != null;
            layer = m_LayerParams;
            flags = active ? m_FlagParams : Vector4.zero;
            shadowParams = m_ShadowParams;
            cloudTexture = active ? (Texture)m_History[m_Index] : null;
            cloudShadow = active && m_Shadows ? (Texture)m_Shadow : null;
        }

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            bool active = m_Active && m_History[m_Index] != null;
            cmd.SetComputeVectorParam(shader, s_Layer, m_LayerParams);
            cmd.SetComputeVectorParam(shader, s_Flags, active ? m_FlagParams : Vector4.zero);
            cmd.SetComputeVectorParam(shader, s_ShadowParams, m_ShadowParams);
            cmd.SetComputeTextureParam(shader, kernel, s_CloudTexture, active ? m_History[m_Index] : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(shader, kernel, s_CloudShadow, active && m_Shadows ? m_Shadow : Texture2D.whiteTexture);
        }

        void EnsureTargets(int width, int height)
        {
            if (m_Current != null && m_Current.width == width && m_Current.height == height)
                return;
            ReleaseTargets();
            m_Shadow = CameraRenderer.Create("GRRP Cloud Shadow", kShadowResolution, kShadowResolution, GraphicsFormat.R16_SFloat, true);
            m_Current = CameraRenderer.Create("GRRP Clouds", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_Distance = CameraRenderer.Create("GRRP Cloud Distance", width, height, GraphicsFormat.R32_SFloat, true);
            for (int i = 0; i < m_History.Length; i++)
                m_History[i] = CameraRenderer.Create("GRRP Cloud History", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_HistoryValid = false;
        }

        void ReleaseTargets()
        {
            CameraRenderer.Release(ref m_Current);
            CameraRenderer.Release(ref m_Distance);
            CameraRenderer.Release(ref m_Shadow);
            for (int i = 0; i < m_History.Length; i++)
                CameraRenderer.Release(ref m_History[i]);
        }

        public override void ReleaseRuntimeResources()
        {
            ReleaseTargets();
            m_Active = false;
            m_Shadows = false;
            m_HistoryValid = false;
        }

        public override void Dispose()
        {
            ReleaseTargets();
            if (m_Shader != null)
                CloudNoise.Release();
        }
    }
}
