using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    static class PunctualLightFlags
    {
        public const uint ShapeMask = 3u;
        public const uint RayTracedLocal = 4u;
        public const uint RayTracedGlobal = 8u;
        public const uint RayTracedMask = RayTracedLocal | RayTracedGlobal;
        public const int ShadowStrengthShift = 8;
        public const uint ShadowStrengthMask = 255u;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuPunctualLight
    {
        public Vector3 position;
        public float range;
        public Vector3 color;
        public float invRangeSquared;
        public Vector3 direction;
        public float spotScale;
        public float spotOffset;
        public float sourceRadius;
        public uint flags;
        public uint shadowFaceBase;
        public Vector3 areaRight;
        public float areaHalfWidth;
        public Vector3 areaUp;
        public float areaHalfHeight;
    }

    readonly struct LocalLightSource
    {
        public readonly Light light;
        public readonly int visibleIndex;
        public readonly GRRPLocalLight settings;

        public LocalLightSource(Light light, int visibleIndex, GRRPLocalLight settings)
        {
            this.light = light;
            this.visibleIndex = visibleIndex;
            this.settings = settings;
        }
    }

    sealed class LightingSetup : IDisposable
    {
        readonly GpuBuffer m_Lights;
        NativeArray<GpuPunctualLight> m_LightData;
        NativeArray<GpuPunctualLight> m_SortedLightData;
        readonly LocalLightSource[] m_Sources = new LocalLightSource[1024];
        readonly HashSet<Light> m_Collected = new();
        internal LocalLightSource Source(int index) => m_Sources[index];
        internal GpuPunctualLight Data(int index) => m_LightData[index];

        internal void SetShadow(int index, int firstFace, float radius)
        {
            var data = m_LightData[index];
            data.shadowFaceBase = (uint)(firstFace + 1);
            data.sourceRadius = radius;
            m_LightData[index] = data;
        }

        internal void SetRayTracedShadow(int index, LocalShadowRayTracingMode mode, float radius, float strength)
        {
            var data = m_LightData[index];
            data.shadowFaceBase = 0u;
            data.sourceRadius = radius;
            uint rtBit = mode == LocalShadowRayTracingMode.Global
                ? PunctualLightFlags.RayTracedGlobal
                : PunctualLightFlags.RayTracedLocal;
            uint quantizedStrength = (uint)Mathf.RoundToInt(Mathf.Clamp01(strength) * PunctualLightFlags.ShadowStrengthMask);
            data.flags = (data.flags & PunctualLightFlags.ShapeMask) | rtBit | (quantizedStrength << PunctualLightFlags.ShadowStrengthShift);
            m_LightData[index] = data;
        }

        public int MainLightIndex { get; private set; } = -1;
        public Vector3 MainLightDirection { get; private set; } = Vector3.up;
        // Linear radiance of the main light as lighting uses it, after the atmosphere filter.
        public Vector3 MainLightColor { get; private set; }
        public Light MainLight { get; private set; }
        public int PunctualCount { get; private set; }
        public int UnshadowedPointCount { get; private set; }
        public int UnshadowedFastCount { get; private set; }
        public GraphicsBuffer LightBuffer => m_Lights.Buffer;

        public LightingSetup()
        {
            m_Lights = new GpuBuffer("GRRP Punctual Lights", GraphicsBuffer.Target.Structured, Marshal.SizeOf<GpuPunctualLight>(), 64);
            m_LightData = new NativeArray<GpuPunctualLight>(1024, Allocator.Persistent);
            m_SortedLightData = new NativeArray<GpuPunctualLight>(1024, Allocator.Persistent);
        }

        static Vector3 LinearColor(Light light)
        {
            Color c = light.color.linear * light.intensity;
            if (light.useColorTemperature)
                c *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
            return new Vector3(c.r, c.g, c.b);
        }

        public void Setup(CommandBuffer cmd, ref CullingResults culling, int maxPunctual, SkySystem sky, Camera camera)
        {
            var visible = culling.visibleLights;
            MainLightIndex = -1;
            MainLight = null;
            float best = -1f;
            Light sun = RenderSettings.sun;
            for (int i = 0; i < visible.Length; i++)
            {
                VisibleLight light = visible[i];
                if (light.lightType != LightType.Directional)
                    continue;
                float intensity = light.finalColor.maxColorComponent;
                if (light.light == sun)
                    intensity = float.MaxValue;
                if (intensity > best)
                {
                    best = intensity;
                    MainLightIndex = i;
                }
            }

            if (MainLightIndex >= 0)
            {
                VisibleLight main = visible[MainLightIndex];
                MainLight = main.light;
                MainLightDirection = -main.localToWorldMatrix.GetColumn(2);
                Vector3 color = LinearColor(main.light);
                Sky skySettings = VolumeManager.instance.stack.GetComponent<Sky>();
                if (skySettings != null && skySettings.atmosphericSunColor.value && SkySystem.UsesPhysicalSky(skySettings))
                    color = Vector3.Scale(color, SkySystem.SunTransmittance(MainLightDirection, skySettings));
                MainLightColor = color;
                cmd.SetGlobalVector(ShaderIDs.MainLightDirection, MainLightDirection);
                cmd.SetGlobalVector(ShaderIDs.MainLightColor, new Vector4(color.x, color.y, color.z, 1f));
            }
            else
            {
                MainLightDirection = Vector3.up;
                MainLightColor = Vector3.zero;
                cmd.SetGlobalVector(ShaderIDs.MainLightDirection, Vector3.up);
                cmd.SetGlobalVector(ShaderIDs.MainLightColor, Vector4.zero);
            }

            int count = 0;
            int limit = Math.Min(maxPunctual, m_LightData.Length);
            m_Collected.Clear();
            for (int i = 0; i < visible.Length && count < limit; i++)
            {
                VisibleLight light = visible[i];
                Light source = light.light;
                if (source == null || (light.lightType != LightType.Point && light.lightType != LightType.Spot &&
                    light.lightType != LightType.Rectangle && light.lightType != LightType.Disc))
                    continue;
                GRRPLocalLight.Active.TryGetValue(source, out var extra);
                if (!source.isActiveAndEnabled)
                    continue;
                m_Collected.Add(source);
                m_Sources[count] = new LocalLightSource(source, i, extra);
                Vector3 color = LinearColor(light.light);
                float range = Mathf.Max(light.range, 0.01f);
                var data = new GpuPunctualLight
                {
                    position = light.localToWorldMatrix.GetColumn(3),
                    range = range,
                    color = color,
                    invRangeSquared = 1f / (range * range),
                    direction = light.localToWorldMatrix.GetColumn(2),
                    sourceRadius = 0f
                };
                if (light.lightType == LightType.Spot)
                {
                    float outer = Mathf.Cos(Mathf.Deg2Rad * light.spotAngle * 0.5f);
                    float inner = Mathf.Cos(Mathf.Deg2Rad * Mathf.Max(light.light.innerSpotAngle, 0.1f) * 0.5f);
                    float scale = 1f / Mathf.Max(inner - outer, 1e-3f);
                    data.spotScale = scale;
                    data.spotOffset = -outer * scale;
                }
                SetArea(ref data, source, extra);
                m_LightData[count++] = data;
            }
            if (count < limit && GRRPLocalLight.Active.Count != 0)
            {
                var planes = GeometryUtility.CalculateFrustumPlanes(camera);
                foreach (var item in GRRPLocalLight.Active)
                {
                    if (count == limit)
                        break;
                    Light light = item.Key;
                    GRRPLocalLight extra = item.Value;
                    if (light == null || !light.isActiveAndEnabled || m_Collected.Contains(light) ||
                        (camera.cullingMask & light.cullingMask) == 0)
                        continue;
                    if (GRRPLocalLight.Shape(light, extra) == LocalLightShape.UnityLight)
                        continue;
                    float range = Mathf.Max(light.range, 0.01f);
                    var data = new GpuPunctualLight
                    {
                        position = light.transform.position, color = LinearColor(light), range = range,
                        invRangeSquared = 1f / (range * range), direction = light.transform.forward
                    };
                    SetArea(ref data, light, extra);
                    if (!GeometryUtility.TestPlanesAABB(planes, new Bounds(data.position, Vector3.one * (2f * data.range))))
                        continue;
                    m_Sources[count] = new LocalLightSource(light, -1, extra);
                    m_LightData[count++] = data;
                }
            }
            Array.Clear(m_Sources, count, Math.Max(0, PunctualCount - count));
            PunctualCount = count;
            SetupAmbient(cmd, sky);
        }

        static void SetArea(ref GpuPunctualLight data, Light light, GRRPLocalLight extra)
        {
            LocalLightShape shape = GRRPLocalLight.Shape(light, extra);
            if (shape == LocalLightShape.UnityLight)
                return;
            Vector2 halfSize = GRRPLocalLight.HalfSize(shape, GRRPLocalLight.EmitterSize(light, extra));

            data.flags = (uint)shape;
            data.direction = light.transform.forward;
            data.areaRight = light.transform.right;
            data.areaUp = light.transform.up;
            data.areaHalfWidth = halfSize.x;
            data.areaHalfHeight = halfSize.y;
            data.sourceRadius = GRRPLocalLight.AreaRadius(shape, halfSize);
            data.range += data.sourceRadius;
            data.spotScale = 0f;
        }

        static bool IsUnshadowedFast(in GpuPunctualLight light) =>
            light.shadowFaceBase == 0u && (light.flags & (PunctualLightFlags.ShapeMask | PunctualLightFlags.RayTracedMask)) == 0u;

        internal void Upload(CommandBuffer cmd)
        {
            int count = PunctualCount;
            int pointCount = 0;
            int spotCount = 0;
            for (int i = 0; i < count; i++)
            {
                GpuPunctualLight light = m_LightData[i];
                if (!IsUnshadowedFast(in light))
                    continue;
                if (light.spotScale > 0f)
                    spotCount++;
                else
                    pointCount++;
            }
            int fastCount = pointCount + spotCount;
            int pointCursor = 0;
            int spotCursor = pointCount;
            int otherCursor = fastCount;
            for (int i = 0; i < count; i++)
            {
                GpuPunctualLight light = m_LightData[i];
                if (IsUnshadowedFast(in light))
                {
                    if (light.spotScale > 0f)
                        m_SortedLightData[spotCursor++] = light;
                    else
                        m_SortedLightData[pointCursor++] = light;
                }
                else
                {
                    m_SortedLightData[otherCursor++] = light;
                }
            }
            UnshadowedPointCount = pointCount;
            UnshadowedFastCount = fastCount;
            m_Lights.EnsureCapacity(Math.Max(1, count));
            if (count > 0)
                cmd.SetBufferData(m_Lights.Buffer, m_SortedLightData, 0, 0, count);
            cmd.SetGlobalBuffer(ShaderIDs.PunctualLights, m_Lights.Buffer);
            cmd.SetGlobalVector(ShaderIDs.LightCounts, new Vector4(count, pointCount, fastCount, 0f));
        }

        void SetupAmbient(CommandBuffer cmd, SkySystem sky)
        {
            Sky settings = VolumeManager.instance.stack.GetComponent<Sky>();
            // The sky keeps following the scene sun after culling drops it (below the horizon or
            // with zero intensity), so twilight fades out instead of jumping to the sunless default.
            Light sun = MainLight;
            Vector3 sunDirection = MainLightDirection;
            Light sceneSun = RenderSettings.sun;
            if (sun == null && sceneSun != null && sceneSun.isActiveAndEnabled && sceneSun.type == LightType.Directional)
            {
                sun = sceneSun;
                sunDirection = -sceneSun.transform.forward;
            }
            sky.Update(cmd, sun, sunDirection, settings);
            cmd.SetGlobalBuffer(ShaderIDs.AmbientSH, sky.AmbientSH);
            cmd.SetGlobalTexture(ShaderIDs.SkyRadiance, sky.SkyRadiance);

            if (sky.Procedural)
            {
                cmd.SetGlobalTexture(ShaderIDs.EnvironmentCube, sky.Environment);
                cmd.SetGlobalVector(ShaderIDs.EnvironmentDecode, new Vector4(1f, 1f, 0f, 0f));
                cmd.SetGlobalVector(ShaderIDs.EnvironmentParams, new Vector4(RenderSettings.reflectionIntensity, sky.Environment.mipmapCount - 1, 0f, 0f));
                cmd.SetGlobalVector(ShaderIDs.SkyDisplay, new Vector4(1f, settings.sunSize.value, 0f, 0f));
                return;
            }

            Texture reflection = RenderSettings.customReflectionTexture != null ? RenderSettings.customReflectionTexture : ReflectionProbe.defaultTexture;
            Vector4 decode = RenderSettings.customReflectionTexture != null ? new Vector4(1f, 1f, 0f, 0f) : ReflectionProbe.defaultTextureHDRDecodeValues;
            if (reflection == null || reflection.dimension != TextureDimension.Cube)
            {
                reflection = CoreUtils.blackCubeTexture;
                decode = new Vector4(1f, 1f, 0f, 0f);
            }
            cmd.SetGlobalTexture(ShaderIDs.EnvironmentCube, reflection);
            cmd.SetGlobalVector(ShaderIDs.EnvironmentDecode, decode);
            cmd.SetGlobalVector(ShaderIDs.EnvironmentParams, new Vector4(RenderSettings.reflectionIntensity, Mathf.Max(0, reflection.mipmapCount - 1), 0f, 0f));
            cmd.SetGlobalVector(ShaderIDs.SkyDisplay, Vector4.zero);
        }

        public void Dispose()
        {
            m_Lights.Dispose();
            m_LightData.Dispose();
            m_SortedLightData.Dispose();
        }
    }
}
