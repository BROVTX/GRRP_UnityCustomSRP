using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace GRRP.Editor
{
    // Shows the settings and debug views of the selected tracing mode only.
    [CustomEditor(typeof(GlobalIllumination))]
    sealed class GlobalIlluminationEditor : VolumeComponentEditor
    {
        static readonly GlobalIlluminationDebug[] s_SoftwareViews =
        {
            GlobalIlluminationDebug.None, GlobalIlluminationDebug.IndirectLighting, GlobalIlluminationDebug.Irradiance,
            GlobalIlluminationDebug.HistoryWeight, GlobalIlluminationDebug.ScreenTraces, GlobalIlluminationDebug.DistanceField,
            GlobalIlluminationDebug.DistanceFieldClipmaps, GlobalIlluminationDebug.DistanceFieldCoverage
        };

        static readonly GlobalIlluminationDebug[] s_HardwareViews =
        {
            GlobalIlluminationDebug.None, GlobalIlluminationDebug.IndirectLighting, GlobalIlluminationDebug.Irradiance,
            GlobalIlluminationDebug.HistoryWeight, GlobalIlluminationDebug.ScreenTraces,
            GlobalIlluminationDebug.RayTracedHitNormals, GlobalIlluminationDebug.RayTracedHitAlbedo
        };

        SerializedDataParameter m_Enabled, m_Intensity, m_Sun, m_Sky, m_Tracing, m_HardwareMode;
        SerializedDataParameter m_DirectPixelSpacing, m_DirectRaysPerPixel;
        SerializedDataParameter m_RayTracedRays, m_RayLength;
        SerializedDataParameter m_TraceDistance, m_MeshTraceDistance, m_ScreenTraceDistance, m_SceneRadius, m_FarField, m_Rays;
        SerializedDataParameter m_RadianceCache, m_RadianceCacheCellSize, m_RadianceCacheStartDistance, m_RadianceCacheUpdateBudget, m_DirectionalSH;
        SerializedDataParameter m_SurfaceCache, m_IrradianceCache, m_IrradianceCacheCellSize, m_PixelSpacing, m_RayMissFallback, m_RayMissBrightness;
        SerializedDataParameter m_TemporalWeight, m_TemporalClamp, m_RelaxedHistoryTolerance, m_RelaxedHistoryFrames, m_ProbeJitter, m_FilterRadius;
        SerializedDataParameter m_DebugView, m_DebugExposure;

        public override void OnEnable()
        {
            var o = new PropertyFetcher<GlobalIllumination>(serializedObject);
            m_Enabled = Unpack(o.Find(x => x.enabled));
            m_Intensity = Unpack(o.Find(x => x.intensity));
            m_Sun = Unpack(o.Find(x => x.indirectSunIntensity));
            m_Sky = Unpack(o.Find(x => x.indirectSkyIntensity));
            m_Tracing = Unpack(o.Find(x => x.tracing));
            m_HardwareMode = Unpack(o.Find(x => x.hardwareMode));
            m_DirectPixelSpacing = Unpack(o.Find(x => x.directPixelSpacing));
            m_DirectRaysPerPixel = Unpack(o.Find(x => x.directRaysPerPixel));
            m_RayTracedRays = Unpack(o.Find(x => x.rayTracedRaysPerProbe));
            m_RayLength = Unpack(o.Find(x => x.rayTracedRayLength));
            m_TraceDistance = Unpack(o.Find(x => x.traceDistance));
            m_MeshTraceDistance = Unpack(o.Find(x => x.meshTraceDistance));
            m_ScreenTraceDistance = Unpack(o.Find(x => x.screenTraceDistance));
            m_SceneRadius = Unpack(o.Find(x => x.sceneRadius));
            m_FarField = Unpack(o.Find(x => x.farFieldDistance));
            m_Rays = Unpack(o.Find(x => x.raysPerProbe));
            m_RadianceCache = Unpack(o.Find(x => x.radianceCache));
            m_RadianceCacheCellSize = Unpack(o.Find(x => x.radianceCacheCellSize));
            m_RadianceCacheStartDistance = Unpack(o.Find(x => x.radianceCacheStartDistance));
            m_RadianceCacheUpdateBudget = Unpack(o.Find(x => x.radianceCacheUpdateBudget));
            m_DirectionalSH = Unpack(o.Find(x => x.directionalSH));
            m_SurfaceCache = Unpack(o.Find(x => x.surfaceCache));
            m_IrradianceCache = Unpack(o.Find(x => x.irradianceCache));
            m_IrradianceCacheCellSize = Unpack(o.Find(x => x.irradianceCacheCellSize));
            m_PixelSpacing = Unpack(o.Find(x => x.pixelSpacing));
            m_RayMissFallback = Unpack(o.Find(x => x.rayMissFallback));
            m_RayMissBrightness = Unpack(o.Find(x => x.rayMissBrightness));
            m_TemporalWeight = Unpack(o.Find(x => x.temporalWeight));
            m_TemporalClamp = Unpack(o.Find(x => x.temporalClamp));
            m_RelaxedHistoryTolerance = Unpack(o.Find(x => x.relaxedHistoryTolerance));
            m_RelaxedHistoryFrames = Unpack(o.Find(x => x.relaxedHistoryFrames));
            m_ProbeJitter = Unpack(o.Find(x => x.probeJitter));
            m_FilterRadius = Unpack(o.Find(x => x.filterRadius));
            m_DebugView = Unpack(o.Find(x => x.debugView));
            m_DebugExposure = Unpack(o.Find(x => x.debugExposure));
        }

        static bool AdvancedFoldout()
        {
            const string key = "GRRP.GIEditor.Advanced";
            bool expanded = SessionState.GetBool(key, false);
            EditorGUI.BeginChangeCheck();
            expanded = GRRPStyles.AdvancedFoldout(expanded);
            if (EditorGUI.EndChangeCheck())
                SessionState.SetBool(key, expanded);
            return expanded;
        }

        public override void OnInspectorGUI()
        {
            PropertyField(m_Enabled);
            PropertyField(m_Intensity);
            PropertyField(m_Tracing);
            bool hardware = (GlobalIlluminationTracing)m_Tracing.value.enumValueIndex == GlobalIlluminationTracing.Hardware;
            bool directHardware = false;
            if (hardware)
            {
                if (!RayTracingScene.Supported)
                    EditorGUILayout.HelpBox("Inline ray tracing is unavailable on this device. Using software tracing.", MessageType.Info);
                PropertyField(m_HardwareMode, new GUIContent("Mode"));
                directHardware = (GlobalIlluminationHardwareMode)m_HardwareMode.value.enumValueIndex == GlobalIlluminationHardwareMode.Direct;
            }

            if (hardware && directHardware)
            {
                PropertyField(m_DirectPixelSpacing, new GUIContent("Sample Spacing"));
                PropertyField(m_DirectRaysPerPixel, new GUIContent("Rays / Sample"));
                PropertyField(m_RayLength, new GUIContent("Ray Length"));
            }
            else if (hardware)
            {
                PropertyField(m_RayTracedRays, new GUIContent("Rays / Direction"));
                PropertyField(m_RayLength, new GUIContent("Ray Length"));
                PropertyField(m_TraceDistance, new GUIContent("Bounce Distance"));
            }
            else
            {
                PropertyField(m_Rays, new GUIContent("Rays / Direction"));
                PropertyField(m_TraceDistance, new GUIContent("Trace Distance"));
                PropertyField(m_SceneRadius, new GUIContent("Scene Radius"));
            }

            if (AdvancedFoldout())
            {
                EditorGUI.indentLevel++;
                PropertyField(m_Sun, new GUIContent("Sun Intensity"));
                PropertyField(m_Sky, new GUIContent("Sky Intensity"));
                PropertyField(m_ScreenTraceDistance, new GUIContent("Screen Trace"));
                if (!hardware)
                {
                    PropertyField(m_MeshTraceDistance, new GUIContent("Mesh Trace"));
                    PropertyField(m_FarField, new GUIContent("Far Field"));
                }

                EditorGUILayout.Space(2f);
                EditorGUILayout.LabelField("Caches", EditorStyles.miniBoldLabel);
                if (!directHardware)
                    PropertyField(m_PixelSpacing, new GUIContent("Pixel Spacing"));
                PropertyField(m_DirectionalSH, new GUIContent("Directional SH"));
                if (!directHardware)
                {
                    PropertyField(m_RadianceCache, new GUIContent("Radiance Cache"));
                    if (m_RadianceCache.value.boolValue)
                    {
                        EditorGUI.indentLevel++;
                        PropertyField(m_RadianceCacheCellSize, new GUIContent("Cell Size"));
                        PropertyField(m_RadianceCacheStartDistance, new GUIContent("Start Distance"));
                        PropertyField(m_RadianceCacheUpdateBudget, new GUIContent("Update Budget"));
                        EditorGUI.indentLevel--;
                    }
                }
                PropertyField(m_SurfaceCache, new GUIContent("Surface Cache"));
                PropertyField(m_IrradianceCache, new GUIContent("Irradiance Cache"));
                if (m_IrradianceCache.value.boolValue)
                {
                    EditorGUI.indentLevel++;
                    PropertyField(m_IrradianceCacheCellSize, new GUIContent("Cell Size"));
                    EditorGUI.indentLevel--;
                }
                if (!directHardware)
                {
                    PropertyField(m_RayMissFallback, new GUIContent("Miss Fallback"));
                    PropertyField(m_RayMissBrightness, new GUIContent("Miss Brightness"));
                }

                EditorGUILayout.Space(2f);
                EditorGUILayout.LabelField("Denoise", EditorStyles.miniBoldLabel);
                PropertyField(m_TemporalWeight, new GUIContent("Temporal Weight"));
                PropertyField(m_TemporalClamp, new GUIContent("Temporal Clamp"));
                PropertyField(m_RelaxedHistoryTolerance, new GUIContent("Relax Tolerance"));
                PropertyField(m_RelaxedHistoryFrames, new GUIContent("Relax Frames"));
                PropertyField(m_ProbeJitter, new GUIContent("Probe Jitter"));
                PropertyField(m_FilterRadius, new GUIContent("Filter Radius"));
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space(2f);
            DebugViewField(hardware ? s_HardwareViews : s_SoftwareViews);
            if ((GlobalIlluminationDebug)m_DebugView.value.enumValueIndex != GlobalIlluminationDebug.None)
                PropertyField(m_DebugExposure, new GUIContent("Exposure"));
        }

        void DebugViewField(GlobalIlluminationDebug[] views)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                DrawOverrideCheckbox(m_DebugView);
                using (new EditorGUI.DisabledScope(!m_DebugView.overrideState.boolValue))
                {
                    var current = (GlobalIlluminationDebug)m_DebugView.value.enumValueIndex;
                    int index = Array.IndexOf(views, current);
                    if (index < 0)
                        index = 0;
                    string[] labels = views.Select(v => ObjectNames.NicifyVariableName(v.ToString())).ToArray();
                    int chosen = EditorGUILayout.Popup("Debug View", index, labels);
                    if (chosen != index)
                        m_DebugView.value.enumValueIndex = (int)views[chosen];
                }
            }
        }
    }
}
