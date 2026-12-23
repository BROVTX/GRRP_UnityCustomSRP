using System.Collections.Generic;
using UnityEngine;

namespace GRRP
{
    public enum LocalLightShape { UnityLight, Rectangle, Disc }

    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(Light))]
    [AddComponentMenu("")]
    public sealed class GRRPLocalLight : MonoBehaviour
    {
        [Tooltip("Optional realtime area emitter backed by a Unity Point light for culling and shadow casters.")]
        public LocalLightShape shape;
        [Tooltip("Rectangle width/height, or disc diameter in X, measured in world units.")]
        public Vector2 size = Vector2.one;
        public LocalShadowResolution shadowResolution;
        [Tooltip("Shadow emitter radius in meters. A negative value uses the light shape or its compatible default.")]
        public float sourceRadius = -1f;
        public LocalShadowOverride shadowFilter = LocalShadowOverride.UsePipeline;
        public LocalShadowRayTracingModeOverride rayTracingMode = LocalShadowRayTracingModeOverride.UsePipeline;

        internal static LocalLightShape Shape(Light light, GRRPLocalLight settings)
        {
            if (light.type == LightType.Point && settings != null)
                return settings.shape;
            if (light.type == LightType.Rectangle)
                return LocalLightShape.Rectangle;
            return light.type == LightType.Disc ? LocalLightShape.Disc : LocalLightShape.UnityLight;
        }

        internal static Vector2 EmitterSize(Light light, GRRPLocalLight settings)
        {
            if (light.type == LightType.Point && settings != null)
                return settings.size;
            Vector2 size = light.areaSize;
            return light.type == LightType.Disc ? new Vector2(size.x * 2f, size.x * 2f) : size;
        }

        internal static Vector2 HalfSize(LocalLightShape shape, Vector2 size)
        {
            float width = Mathf.Max(0.001f, size.x * 0.5f);
            return new Vector2(width, shape == LocalLightShape.Disc ? width : Mathf.Max(0.001f, size.y * 0.5f));
        }

        internal static float AreaRadius(LocalLightShape shape, Vector2 halfSize) =>
            shape == LocalLightShape.Disc ? halfSize.x : halfSize.magnitude;

        internal static int FaceResolution(Light light, GRRPLocalLight settings, LocalShadowSettings defaults)
        {
            int resolution = settings != null ? (int)settings.shadowResolution : 0;
            if (resolution <= 0)
                resolution = light.shadowCustomResolution > 0 ? light.shadowCustomResolution : defaults.DefaultFaceResolution;
            return LocalShadowSettings.FaceSize(resolution);
        }

        internal static float ShadowRadius(GRRPLocalLight settings, float areaRadius, LocalShadowSettings defaults) =>
            settings != null && settings.sourceRadius >= 0f ? settings.sourceRadius :
                areaRadius > 0f ? areaRadius : defaults.DefaultPointRadius;

        static readonly Dictionary<Light, GRRPLocalLight> s_Active = new();
        internal static IReadOnlyDictionary<Light, GRRPLocalLight> Active => s_Active;
        Light m_Light;

        void OnValidate() => hideFlags |= HideFlags.HideInInspector;

        void Reset() => hideFlags |= HideFlags.HideInInspector;

        void OnEnable()
        {
            hideFlags |= HideFlags.HideInInspector;
            m_Light = GetComponent<Light>();
            s_Active[m_Light] = this;
        }

        void OnDisable()
        {
            if (!ReferenceEquals(m_Light, null))
                s_Active.Remove(m_Light);
        }
    }
}
