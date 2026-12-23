using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class SkySystem : IDisposable
    {
        const int kSkySize = 64;
        const int kEnvironmentSize = 128;
        const int kEnvironmentMips = 6;

        readonly ComputeShader m_Compute;
        readonly int kRenderSky, kPrefilter, kProjectSH;
        readonly GraphicsBuffer m_SH;
        readonly Vector4[] m_UnitySH = new Vector4[7];
        RenderTexture m_Sky;
        RenderTexture m_Environment;
        RenderTexture m_SkyArray;
        RenderTexture m_EnvironmentArray;
        Vector4 m_LastSun = new Vector4(float.NaN, 0, 0, 0);
        Vector4 m_LastRadiance;
        Vector4 m_LastParams;

        public SkySystem()
        {
            m_Compute = GRRPResources.Sky;
            kRenderSky = m_Compute.FindKernel("RenderSky");
            kPrefilter = m_Compute.FindKernel("Prefilter");
            kProjectSH = m_Compute.FindKernel("ProjectSH");
            m_SH = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 7, 16) { name = "GRRP Ambient SH" };
            m_Sky = CreateTarget("GRRP Sky Radiance", kSkySize, 1, TextureDimension.Cube);
            m_Environment = CreateTarget("GRRP Environment", kEnvironmentSize, kEnvironmentMips, TextureDimension.Cube);
            m_SkyArray = CreateTarget("GRRP Sky Faces", kSkySize, 1, TextureDimension.Tex2DArray);
            m_EnvironmentArray = CreateTarget("GRRP Environment Faces", kEnvironmentSize, kEnvironmentMips, TextureDimension.Tex2DArray);
        }

        public GraphicsBuffer AmbientSH => m_SH;
        public RenderTexture SkyRadiance => m_Sky;
        public RenderTexture Environment => m_Environment;
        public bool Procedural { get; private set; }

        static RenderTexture CreateTarget(string name, int size, int mips, TextureDimension dimension)
        {
            var desc = new RenderTextureDescriptor(size, size, GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormat.None, mips)
            {
                dimension = dimension,
                volumeDepth = dimension == TextureDimension.Tex2DArray ? 6 : 1,
                useMipMap = mips > 1,
                autoGenerateMips = false,
                enableRandomWrite = dimension == TextureDimension.Tex2DArray,
                msaaSamples = 1
            };
            var rt = new RenderTexture(desc) { name = name, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        // Whether settings render the physical atmosphere rather than a skybox material.
        public static bool UsesPhysicalSky(Sky settings)
        {
            Material skybox = RenderSettings.skybox;
            bool builtinProcedural = skybox != null && skybox.shader != null && skybox.shader.name == "Skybox/Procedural";
            return settings.mode.value == SkyMode.Physical || settings.mode.value == SkyMode.Automatic && (skybox == null || builtinProcedural);
        }

        // Atmosphere of Sky.compute: Rayleigh and Mie scattering and ozone absorption over a spherical earth.
        const double kEarthRadius = 6360000.0;
        const double kAtmosphereRadius = 6460000.0;
        const double kRayleighHeight = 8000.0;
        const double kMieHeight = 1200.0;
        const double kMieExtinction = 4.44e-6;
        const int kTransmittanceSteps = 16;
        const float kSunAngularRadius = 0.00465f;
        const double kOzoneCenter = 25000.0;
        const double kOzoneHalfWidth = 15000.0;
        static readonly Vector3 kRayleigh = new Vector3(5.802e-6f, 13.558e-6f, 33.1e-6f);
        static readonly Vector3 kOzone = new Vector3(0.650e-6f, 1.881e-6f, 0.085e-6f);

        // Fraction of sun light per channel that reaches the observer through the atmosphere of
        // settings. It reddens and dims toward the horizon and reaches zero as the sun disk sets
        // below the horizon of the observer altitude.
        public static Vector3 SunTransmittance(Vector3 sunDirection, Sky settings)
        {
            double radius = kEarthRadius + Mathf.Clamp(settings.altitude.value, 1f, 50000f);
            double horizon = -Math.Acos(Math.Min(1.0, kEarthRadius / radius));
            double elevation = Math.Asin(Mathf.Clamp(sunDirection.normalized.y, -1f, 1f));
            double sunRadius = kSunAngularRadius * Math.Max(1f, settings.sunSize.value);
            double visible = Smoothstep(-sunRadius, sunRadius, elevation - horizon);
            if (visible <= 0.0)
                return Vector3.zero;

            // Integrate along the lowest path that still clears the earth.
            double angle = Math.Max(elevation, horizon + sunRadius);
            double dirX = Math.Cos(angle), dirY = Math.Sin(angle);
            double b = radius * dirY;
            double c = radius * radius - kAtmosphereRadius * kAtmosphereRadius;
            double length = -b + Math.Sqrt(Math.Max(0.0, b * b - c));
            double step = length / kTransmittanceSteps;
            double rayleigh = 0.0, mie = 0.0, ozone = 0.0;
            for (int i = 0; i < kTransmittanceSteps; i++)
            {
                double t = step * (i + 0.5);
                double x = dirX * t, y = radius + dirY * t;
                double height = Math.Sqrt(x * x + y * y) - kEarthRadius;
                rayleigh += Math.Exp(-height / kRayleighHeight) * step;
                mie += Math.Exp(-height / kMieHeight) * step;
                ozone += Math.Max(0.0, 1.0 - Math.Abs(height - kOzoneCenter) / kOzoneHalfWidth) * step;
            }
            double mieDepth = kMieExtinction * mie;
            return new Vector3(
                (float)(Math.Exp(-(kRayleigh.x * rayleigh + kOzone.x * ozone + mieDepth)) * visible),
                (float)(Math.Exp(-(kRayleigh.y * rayleigh + kOzone.y * ozone + mieDepth)) * visible),
                (float)(Math.Exp(-(kRayleigh.z * rayleigh + kOzone.z * ozone + mieDepth)) * visible));
        }

        static double Smoothstep(double edge0, double edge1, double x)
        {
            double t = Math.Max(0.0, Math.Min(1.0, (x - edge0) / (edge1 - edge0)));
            return t * t * (3.0 - 2.0 * t);
        }

        public void Update(CommandBuffer cmd, Light sun, Vector3 sunDirection, Sky settings)
        {
            Procedural = UsesPhysicalSky(settings);
            if (!Procedural)
            {
                UploadUnityAmbient(cmd);
                return;
            }

            Color color = sun != null ? sun.color.linear * sun.intensity : new Color(0.5f, 0.5f, 0.5f);
            if (sun != null && sun.useColorTemperature)
                color *= Mathf.CorrelatedColorTemperatureToRGB(sun.colorTemperature);
            Vector4 sunDir = sun != null ? (Vector4)sunDirection.normalized : new Vector4(0f, 1f, 0f, 0f);
            Vector4 radiance = new Vector4(color.r, color.g, color.b, 0f);
            Vector4 parameters = new Vector4(settings.intensity.value, settings.altitude.value, settings.groundAlbedo.value, 0f);
            if (Vector4.SqrMagnitude(sunDir - m_LastSun) < 1e-8f && radiance == m_LastRadiance && parameters == m_LastParams)
                return;
            m_LastSun = sunDir;
            m_LastRadiance = radiance;
            m_LastParams = parameters;

            var cs = m_Compute;
            cmd.SetComputeVectorParam(cs, ShaderIDs.SunDirection, sunDir);
            cmd.SetComputeVectorParam(cs, ShaderIDs.SunRadiance, radiance);
            cmd.SetComputeVectorParam(cs, ShaderIDs.SkyParams, parameters);

            cmd.SetComputeVectorParam(cs, ShaderIDs.FaceParams, new Vector4(kSkySize, 0f, 0f, 0f));
            cmd.SetComputeTextureParam(cs, kRenderSky, ShaderIDs.SkyOut, m_SkyArray);
            cmd.DispatchCompute(cs, kRenderSky, kSkySize / 8, kSkySize / 8, 6);
            for (int face = 0; face < 6; face++)
                cmd.CopyTexture(m_SkyArray, face, 0, m_Sky, face, 0);

            for (int mip = 0; mip < kEnvironmentMips; mip++)
            {
                int size = kEnvironmentSize >> mip;
                float roughness = (float)mip / (kEnvironmentMips - 1);
                cmd.SetComputeVectorParam(cs, ShaderIDs.FaceParams, new Vector4(size, roughness, 0f, 0f));
                cmd.SetComputeTextureParam(cs, kPrefilter, ShaderIDs.SkySource, m_Sky);
                cmd.SetComputeTextureParam(cs, kPrefilter, ShaderIDs.EnvironmentOut, m_EnvironmentArray, mip);
                cmd.DispatchCompute(cs, kPrefilter, Math.Max(1, (size + 7) / 8), Math.Max(1, (size + 7) / 8), 6);
                for (int face = 0; face < 6; face++)
                    cmd.CopyTexture(m_EnvironmentArray, face, mip, m_Environment, face, mip);
            }

            cmd.SetComputeVectorParam(cs, ShaderIDs.FaceParams, new Vector4(32f, 0f, 0f, 0f));
            cmd.SetComputeTextureParam(cs, kProjectSH, ShaderIDs.SkySource, m_Sky);
            cmd.SetComputeBufferParam(cs, kProjectSH, ShaderIDs.SHOut, m_SH);
            cmd.DispatchCompute(cs, kProjectSH, 1, 1, 1);
        }

        void UploadUnityAmbient(CommandBuffer cmd)
        {
            SphericalHarmonicsL2 sh = RenderSettings.ambientProbe;
            float intensity = RenderSettings.ambientIntensity;
            if (RenderSettings.ambientMode != AmbientMode.Skybox)
            {
                sh = new SphericalHarmonicsL2();
                sh.AddAmbientLight(RenderSettings.ambientLight.linear);
                intensity = 1f;
            }
            for (int c = 0; c < 3; c++)
            {
                m_UnitySH[c] = new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]) * intensity;
                m_UnitySH[c + 3] = new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]) * intensity;
            }
            m_UnitySH[6] = new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f) * intensity;
            cmd.SetBufferData(m_SH, m_UnitySH);
            m_LastSun = new Vector4(float.NaN, 0, 0, 0);
        }

        public void Dispose()
        {
            m_SH.Release();
            if (m_Sky != null)
            {
                m_Sky.Release();
                UnityEngine.Object.DestroyImmediate(m_Sky);
            }
            foreach (var rt in new[] { m_Environment, m_SkyArray, m_EnvironmentArray })
            {
                if (rt == null)
                    continue;
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }
    }
}
