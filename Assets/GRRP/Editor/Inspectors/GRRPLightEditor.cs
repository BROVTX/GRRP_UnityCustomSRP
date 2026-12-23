using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    [CustomEditor(typeof(Light)), CanEditMultipleObjects, SupportedOnRenderPipeline(typeof(GRRPAsset))]
    sealed class GRRPLightEditor : LightEditor
    {
        enum Kind { Spot, Directional, Point, Rectangle, Disc }

        static readonly string[] s_Types = { "Spot", "Directional", "Point", "Rectangle", "Disc" };
        static readonly GUIContent[] s_Resolutions =
        {
            new("128"), new("256"), new("512"), new("1024"), new("2048")
        };
        static readonly int[] s_ResolutionValues = { 128, 256, 512, 1024, 2048 };
        static readonly GUIContent s_Resolution = new("Resolution", "Pixels per face of this light's shadow cube.");
        static readonly GUIContent s_SourceRadius = new("Source Radius",
            "Emitter radius in meters. Used by PCSS and Ray Traced soft shadows.");
        static readonly string[] s_ShadowFilters = { "Use Pipeline", "Ray Traced" };
        static readonly string[] s_RayTracingModes = { "Use Pipeline", "Local", "Global" };
        static readonly GUIContent s_ShadowFilter = new("Shadow Filter",
            "Use Pipeline inherits GRRP Asset Local Shadows. Ray Traced forces hardware ray traced shadows for this light.");
        static readonly GUIContent s_RayTracingMode = new("RT Mode",
            "Use Pipeline inherits the GRRP Asset RT Mode. Local gives dedicated ray samples outside the global budget. Global shares the fixed MegaLights ray budget.");
        // Used only when an inspector is constructed without an active GRRP asset.
        static readonly LocalShadowSettings s_Defaults = new();

        static readonly GUIContent s_BakedShadowRadius = new("Baked Shadow Radius");
        SerializedProperty m_BakedShadowRadius;
        Light[] m_Lights;
        GRRPLocalLight[] m_Authored;

        protected override void OnEnable()
        {
            base.OnEnable();
            m_BakedShadowRadius = serializedObject.FindProperty("m_ShapeRadius") ??
                serializedObject.FindProperty("m_ShadowRadius");
            m_Lights = targets.OfType<Light>().ToArray();
            m_Authored = new GRRPLocalLight[m_Lights.Length];
        }

        public override void OnInspectorGUI()
        {
            if (m_Lights.Length == 0)
                return;

            settings.Update();
            for (int i = 0; i < m_Lights.Length; i++)
                m_Authored[i] = m_Lights[i].GetComponent<GRRPLocalLight>();
            DrawType();
            Kind kind = ReadKind(0);
            bool sameType = m_Lights.Select((_, i) => ReadKind(i)).All(value => value == kind);
            bool local = m_Lights.Select((_, i) => ReadKind(i)).All(IsLocal);
            bool area = IsArea(kind) && sameType;

            if (m_Lights.All(light => light.type != LightType.Directional))
                settings.DrawRange();
            if (sameType && kind == Kind.Spot)
                settings.DrawSpotAngle();
            if (area)
                DrawAreaSize(kind);

            settings.DrawColor();
            if (!area)
                settings.DrawLightmapping();
            settings.DrawIntensity();
            if (!area && !settings.isRealtime)
                settings.DrawBounceIntensity();

            if (local)
                DrawLocalShadows();
            else
                DrawUnityShadows(sameType, kind);

            settings.DrawCookie();
            if (sameType && kind == Kind.Directional)
                settings.DrawCookieSize();
            settings.DrawHalo();
            settings.DrawFlare();
            settings.DrawRenderMode();
            settings.DrawCullingMask();
            settings.DrawRenderingLayerMask();
            settings.ApplyModifiedProperties();
        }

        static bool IsArea(Kind type) => type == Kind.Rectangle || type == Kind.Disc;
        static bool IsLocal(Kind type) => type == Kind.Point || IsArea(type);

        Kind ReadKind(int i)
        {
            Light light = m_Lights[i];
            return GRRPLocalLight.Shape(light, m_Authored[i]) switch
            {
                LocalLightShape.Rectangle => Kind.Rectangle,
                LocalLightShape.Disc => Kind.Disc,
                _ => light.type switch
                {
                    LightType.Point => Kind.Point,
                    LightType.Directional => Kind.Directional,
                    LightType.Spot => Kind.Spot,
                    _ => (Kind)(-1)
                }
            };
        }

        void DrawType()
        {
            Kind current = ReadKind(0);
            bool mixed = m_Lights.Select((_, i) => ReadKind(i)).Any(value => value != current);
            int next = DrawMixed(mixed, () => EditorGUILayout.Popup("Type", mixed ? -1 : (int)current, s_Types), out bool changed);
            if (!changed || next < 0)
                return;

            Kind kind = (Kind)next;
            Undo.SetCurrentGroupName("Change Light Type");
            for (int i = 0; i < m_Lights.Length; i++)
            {
                Light light = m_Lights[i];
                if (ReadKind(i) == kind)
                    continue;
                Undo.RecordObject(light, "Change Light Type");
                if (IsArea(kind))
                {
                    var authored = GetOrAddSettings(i);
                    Undo.RecordObject(authored, "Change Light Type");
                    if (light.type == LightType.Rectangle || light.type == LightType.Disc)
                        authored.size = GRRPLocalLight.EmitterSize(light, authored);
                    authored.shape = kind == Kind.Rectangle ? LocalLightShape.Rectangle : LocalLightShape.Disc;
                    Save(authored);
                    // Unity culls these real-time emitters using a point light and its range.
                    if (light.type != LightType.Point)
                        light.type = LightType.Point;
                    if (light.lightmapBakeType != LightmapBakeType.Realtime)
                        light.lightmapBakeType = LightmapBakeType.Realtime;
                }
                else
                {
                    var authored = m_Authored[i];
                    if (authored != null && authored.shape != LocalLightShape.UnityLight)
                    {
                        Undo.RecordObject(authored, "Change Light Type");
                        authored.shape = LocalLightShape.UnityLight;
                        Save(authored);
                    }
                    light.type = kind == Kind.Spot ? LightType.Spot : kind == Kind.Directional ? LightType.Directional : LightType.Point;
                }
                Save(light);
            }
            settings.Update();
        }

        void DrawAreaSize(Kind kind)
        {
            Vector2 Read(int i) => GRRPLocalLight.EmitterSize(m_Lights[i], m_Authored[i]);
            bool disc = kind == Kind.Disc;
            Vector2 size = Read(0);
            bool mixed = m_Lights.Select((_, i) => Read(i)).Any(value => value != size);
            Vector2 edited = DrawMixed(mixed, () =>
            {
                if (!disc)
                    return EditorGUILayout.Vector2Field("Size", size);
                float diameter = EditorGUILayout.FloatField("Diameter", size.x);
                return new Vector2(diameter, diameter);
            }, out bool changed);
            if (!changed)
                return;
            edited = Vector2.Max(edited, Vector2.one * 0.002f);
            for (int i = 0; i < m_Lights.Length; i++)
            {
                Light light = m_Lights[i];
                if (light.type == LightType.Rectangle || light.type == LightType.Disc)
                {
                    Undo.RecordObject(light, "Change Light Size");
                    light.areaSize = disc ? new Vector2(edited.x * 0.5f, edited.x * 0.5f) : edited;
                    Save(light);
                }
                else
                {
                    var authored = GetOrAddSettings(i);
                    Undo.RecordObject(authored, "Change Light Size");
                    authored.size = edited;
                    Save(authored);
                }
            }
        }

        void DrawLocalShadows()
        {
            EditorGUILayout.PropertyField(settings.shadowsType, new GUIContent("Shadow Type"));
            if (settings.shadowsType.hasMultipleDifferentValues || settings.shadowsType.intValue == (int)LightShadows.None)
                return;

            var defaults = (GraphicsSettings.currentRenderPipeline as GRRPAsset)?.LocalShadows ?? s_Defaults;
            using (new EditorGUI.IndentLevelScope())
            {
                EditorGUILayout.Slider(settings.shadowsStrength, 0f, 1f, new GUIContent("Strength"));
                DrawRayTracedOverrideFields(defaults, out bool anyEffectiveRt, out bool allEffectiveRt);

                if (anyEffectiveRt && !RayTracingScene.Supported)
                    EditorGUILayout.HelpBox("Hardware inline ray tracing is not supported on this device. Shadow maps will be used.", MessageType.Info);

                bool hideShadowMapFields = allEffectiveRt && RayTracingScene.Supported;
                if (!hideShadowMapFields)
                {
                    DrawSetting("Change Shadow Resolution",
                        i => GRRPLocalLight.FaceResolution(m_Lights[i], m_Authored[i], defaults),
                        value => EditorGUILayout.IntPopup(s_Resolution, value, s_Resolutions, s_ResolutionValues),
                        (data, value) => data.shadowResolution = (LocalShadowResolution)value);
                }

                if (settings.shadowsType.intValue == (int)LightShadows.Soft)
                    DrawSourceRadiusField(defaults, includeAreaRadius: true);

                if (!hideShadowMapFields)
                    EditorGUILayout.PropertyField(settings.shadowsNearPlane, new GUIContent("Near Plane"));
            }
        }

        void DrawUnityShadows(bool sameType, Kind kind)
        {
            settings.DrawShadowsType();
            if (settings.shadowsType.hasMultipleDifferentValues || settings.shadowsType.intValue == (int)LightShadows.None)
                return;
            if (sameType && !settings.isRealtime && settings.shadowsType.intValue == (int)LightShadows.Soft)
            {
                if (kind == Kind.Directional)
                    settings.DrawBakedShadowAngle();
                else if (kind == Kind.Spot && m_BakedShadowRadius != null)
                    EditorGUILayout.PropertyField(m_BakedShadowRadius, s_BakedShadowRadius);
            }
            if (sameType && kind == Kind.Spot)
            {
                var defaults = (GraphicsSettings.currentRenderPipeline as GRRPAsset)?.LocalShadows ?? s_Defaults;
                using (new EditorGUI.IndentLevelScope())
                {
                    DrawRayTracedOverrideFields(defaults, out _, out _);
                    if (settings.shadowsType.intValue == (int)LightShadows.Soft)
                        DrawSourceRadiusField(defaults, includeAreaRadius: false);
                }
            }
            if (!settings.isCompletelyBaked)
                settings.DrawRuntimeShadow();
        }

        void DrawRayTracedOverrideFields(LocalShadowSettings defaults, out bool anyEffectiveRt, out bool allEffectiveRt)
        {
            DrawSetting("Change Shadow Filter",
                i => m_Authored[i] != null ? m_Authored[i].shadowFilter : LocalShadowOverride.UsePipeline,
                value => (LocalShadowOverride)EditorGUILayout.Popup(s_ShadowFilter, (int)value, s_ShadowFilters),
                (data, value) => data.shadowFilter = value);

            anyEffectiveRt = m_Authored.Any(a => defaults.IsRayTracingSelected(a));
            allEffectiveRt = m_Authored.All(a => defaults.IsRayTracingSelected(a));
            if (anyEffectiveRt)
            {
                DrawSetting("Change RT Shadow Mode",
                    i => m_Authored[i] != null ? m_Authored[i].rayTracingMode : LocalShadowRayTracingModeOverride.UsePipeline,
                    value => (LocalShadowRayTracingModeOverride)EditorGUILayout.Popup(s_RayTracingMode, (int)value, s_RayTracingModes),
                    (data, value) => data.rayTracingMode = value);
            }
        }

        void DrawSourceRadiusField(LocalShadowSettings defaults, bool includeAreaRadius)
        {
            DrawSetting("Change Source Radius", i =>
            {
                float areaRadius = 0f;
                if (includeAreaRadius)
                {
                    var light = m_Lights[i];
                    var shape = GRRPLocalLight.Shape(light, m_Authored[i]);
                    if (shape != LocalLightShape.UnityLight)
                        areaRadius = GRRPLocalLight.AreaRadius(shape, GRRPLocalLight.HalfSize(shape, GRRPLocalLight.EmitterSize(light, m_Authored[i])));
                }
                return GRRPLocalLight.ShadowRadius(m_Authored[i], areaRadius, defaults);
            }, value => EditorGUILayout.FloatField(s_SourceRadius, value),
            (data, value) => data.sourceRadius = Mathf.Max(0f, value));
        }

        void DrawSetting<T>(string undo, Func<int, T> read, Func<T, T> draw, Action<GRRPLocalLight, T> write)
        {
            T value = read(0);
            bool mixed = m_Lights.Select((_, i) => read(i)).Any(item => !EqualityComparer<T>.Default.Equals(item, value));
            T edited = DrawMixed(mixed, () => draw(value), out bool changed);
            if (!changed)
                return;
            for (int i = 0; i < m_Lights.Length; i++)
            {
                var authored = GetOrAddSettings(i);
                Undo.RecordObject(authored, undo);
                write(authored, edited);
                Save(authored);
            }
        }

        static T DrawMixed<T>(bool mixed, Func<T> draw, out bool changed)
        {
            bool previous = EditorGUI.showMixedValue;
            EditorGUI.showMixedValue = mixed;
            using var change = new EditorGUI.ChangeCheckScope();
            T edited = draw();
            changed = change.changed;
            EditorGUI.showMixedValue = previous;
            return edited;
        }

        GRRPLocalLight GetOrAddSettings(int index) =>
            m_Authored[index] != null ? m_Authored[index] : m_Authored[index] = Undo.AddComponent<GRRPLocalLight>(m_Lights[index].gameObject);

        static void Save(UnityEngine.Object target)
        {
            EditorUtility.SetDirty(target);
            PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        }
    }
}
