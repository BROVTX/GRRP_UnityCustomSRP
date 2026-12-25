using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace GRRP.Editor
{
    // Shows the settings of the selected tracing mode only.
    [CustomEditor(typeof(Reflections))]
    sealed class ReflectionsEditor : VolumeComponentEditor
    {
        static readonly GUIContent s_ResolutionLabel = new GUIContent("Resolution",
            "Trace one ray per pixel, per 2×2 tile, or per 4×4 tile.");
        static readonly GUIContent[] s_ResolutionModes =
        {
            new GUIContent("Full"),
            new GUIContent("Half"),
            new GUIContent("Quarter")
        };

        SerializedDataParameter m_Enabled, m_Tracing, m_UseScreenSpace, m_Intensity;
        SerializedDataParameter m_MaxRoughness, m_TraceDistance, m_ScreenTraceDistance, m_ScreenSteps, m_ScreenThickness, m_MeshTraceDistance;
        SerializedDataParameter m_HalfResolution, m_QuarterResolution;
        SerializedDataParameter m_TemporalWeight, m_TemporalClamp, m_FilterRadius, m_FilterIterations, m_DebugView;
        SerializedDataParameter m_SuppressFireflies;

        public override void OnEnable()
        {
            var o = new PropertyFetcher<Reflections>(serializedObject);
            m_Enabled = Unpack(o.Find(x => x.enabled));
            m_Tracing = Unpack(o.Find(x => x.tracing));
            m_UseScreenSpace = Unpack(o.Find(x => x.useScreenSpace));
            m_Intensity = Unpack(o.Find(x => x.intensity));
            m_MaxRoughness = Unpack(o.Find(x => x.maxRoughness));
            m_TraceDistance = Unpack(o.Find(x => x.traceDistance));
            m_ScreenTraceDistance = Unpack(o.Find(x => x.screenTraceDistance));
            m_ScreenSteps = Unpack(o.Find(x => x.screenSteps));
            m_ScreenThickness = Unpack(o.Find(x => x.screenThickness));
            m_MeshTraceDistance = Unpack(o.Find(x => x.meshTraceDistance));
            m_HalfResolution = Unpack(o.Find(x => x.halfResolution));
            m_QuarterResolution = Unpack(o.Find(x => x.quarterResolution));
            m_TemporalWeight = Unpack(o.Find(x => x.temporalWeight));
            m_TemporalClamp = Unpack(o.Find(x => x.temporalClamp));
            m_SuppressFireflies = Unpack(o.Find(x => x.suppressFireflies));
            m_FilterRadius = Unpack(o.Find(x => x.filterRadius));
            m_FilterIterations = Unpack(o.Find(x => x.filterIterations));
            m_DebugView = Unpack(o.Find(x => x.debugView));
        }

        static bool AdvancedFoldout()
        {
            const string key = "GRRP.ReflectionsEditor.Advanced";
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
            PropertyField(m_Tracing);
            var tracing = (ReflectionTracing)m_Tracing.value.enumValueIndex;
            bool sceneTracing = tracing != ReflectionTracing.ScreenSpace;
            if (tracing == ReflectionTracing.Hardware && !RayTracingScene.Supported)
                EditorGUILayout.HelpBox("Inline ray tracing is unavailable on this device. Using software tracing.", MessageType.Info);
            PropertyField(m_Intensity);
            PropertyField(m_MaxRoughness);
            DrawResolution();

            bool screen = !sceneTracing || m_UseScreenSpace.value.boolValue;
            if (screen)
                PropertyField(m_ScreenTraceDistance, new GUIContent("Screen Distance"));
            if (sceneTracing)
                PropertyField(m_TraceDistance, new GUIContent("Trace Distance"));

            if (AdvancedFoldout())
            {
                EditorGUI.indentLevel++;
                if (sceneTracing)
                    PropertyField(m_UseScreenSpace, new GUIContent("Use Screen Space"));
                if (screen)
                {
                    PropertyField(m_ScreenSteps, new GUIContent("Screen Steps"));
                    PropertyField(m_ScreenThickness, new GUIContent("Thickness"));
                }
                if (tracing == ReflectionTracing.Software)
                    PropertyField(m_MeshTraceDistance, new GUIContent("Mesh Distance"));
                EditorGUILayout.Space(2f);
                EditorGUILayout.LabelField("Denoise", EditorStyles.miniBoldLabel);
                PropertyField(m_TemporalWeight, new GUIContent("Temporal Weight"));
                PropertyField(m_TemporalClamp, new GUIContent("Temporal Clamp"));
                PropertyField(m_SuppressFireflies, new GUIContent("Suppress Fireflies"));
                PropertyField(m_FilterRadius, new GUIContent("Spatial Radius"));
                PropertyField(m_FilterIterations, new GUIContent("À-Trous Passes"));
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space(2f);
            PropertyField(m_DebugView, new GUIContent("Debug View"));
        }

        void DrawResolution()
        {
            var halfOverride = m_HalfResolution.overrideState;
            var quarterOverride = m_QuarterResolution.overrideState;
            var half = m_HalfResolution.value;
            var quarter = m_QuarterResolution.value;
            bool overridden = halfOverride.boolValue || quarterOverride.boolValue;

            using (new EditorGUILayout.HorizontalScope())
            {
                if (enableOverrides)
                {
                    var toggle = halfOverride.boolValue || !quarterOverride.boolValue
                        ? m_HalfResolution : m_QuarterResolution;
                    DrawOverrideCheckbox(toggle);
                    if (toggle.overrideState.boolValue != overridden)
                    {
                        overridden = toggle.overrideState.boolValue;
                        halfOverride.boolValue = overridden;
                        quarterOverride.boolValue = overridden;
                    }
                }

                using (new EditorGUI.DisabledScope(enableOverrides && !overridden))
                {
                    // Existing profiles can inherit either legacy flag independently.
                    // A selection makes the resolution explicit through both overrides.
                    bool inheritsFlag = enableOverrides && halfOverride.boolValue != quarterOverride.boolValue
                        && !(quarterOverride.boolValue && quarter.boolValue);
                    bool previousMixed = EditorGUI.showMixedValue;
                    EditorGUI.showMixedValue = previousMixed || inheritsFlag;
                    int current = quarter.boolValue ? 2 : half.boolValue ? 1 : 0;
                    EditorGUI.BeginChangeCheck();
                    int selected = EditorGUILayout.Popup(s_ResolutionLabel, inheritsFlag ? -1 : current, s_ResolutionModes);
                    bool changed = EditorGUI.EndChangeCheck();
                    EditorGUI.showMixedValue = previousMixed;

                    if (changed && selected >= 0)
                    {
                        half.boolValue = selected == 1;
                        quarter.boolValue = selected == 2;
                        if (enableOverrides)
                        {
                            halfOverride.boolValue = true;
                            quarterOverride.boolValue = true;
                        }
                    }
                }
            }
        }
    }
}
