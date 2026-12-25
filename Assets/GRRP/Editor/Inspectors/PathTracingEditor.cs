using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace GRRP.Editor
{
    [CustomEditor(typeof(PathTracing))]
    sealed class PathTracingEditor : VolumeComponentEditor
    {
        SerializedDataParameter m_Enabled;
        SerializedDataParameter m_SamplesPerPixel, m_MaxBounces, m_MaxRayDistance;
        SerializedDataParameter m_SunAngularDiameter, m_IndirectIntensity, m_SkyIntensity, m_EmissiveIntensity;
        SerializedDataParameter m_FireflyClamp, m_RussianRouletteBounce, m_UseGBufferPrimary;
        SerializedDataParameter m_ScreenSpacePreTrace, m_ScreenTraceDistance, m_ScreenTraceSteps, m_ProxyBackfaceWindow;
        SerializedDataParameter m_Denoise;
        SerializedDataParameter m_SeparateDirectShadow, m_ShadowTemporalWeight, m_ShadowFilterIterations, m_ShadowPenumbraScale, m_ShadowSigmaNormal, m_ShadowSigmaColor;
        SerializedDataParameter m_TemporalAccumulation, m_TemporalWeight, m_SpecularTemporalWeight;
        SerializedDataParameter m_TemporalClamp, m_DisocclusionSensitivity, m_FoliageDisocclusionRelax, m_FireflySuppression;
        SerializedDataParameter m_SpatialIterations, m_SpatialRadiusScale;
        SerializedDataParameter m_AtrousSigmaLuminance, m_AtrousSigmaNormal, m_AtrousSigmaDepth, m_SpecularFilterStrength;
        SerializedDataParameter m_StaticAccumulation, m_MaxAccumulatedSamples;
        SerializedDataParameter m_DebugView;

        static bool AdvancedFoldout()
        {
            const string key = "GRRP.PathTracingEditor.Advanced";
            bool expanded = SessionState.GetBool(key, false);
            EditorGUI.BeginChangeCheck();
            expanded = GRRPStyles.AdvancedFoldout(expanded);
            if (EditorGUI.EndChangeCheck())
                SessionState.SetBool(key, expanded);
            return expanded;
        }

        public override void OnEnable()
        {
            var o = new PropertyFetcher<PathTracing>(serializedObject);
            m_Enabled = Unpack(o.Find(x => x.enabled));
            m_SamplesPerPixel = Unpack(o.Find(x => x.samplesPerPixel));
            m_MaxBounces = Unpack(o.Find(x => x.maxBounces));
            m_MaxRayDistance = Unpack(o.Find(x => x.maxRayDistance));
            m_SunAngularDiameter = Unpack(o.Find(x => x.sunAngularDiameter));
            m_IndirectIntensity = Unpack(o.Find(x => x.indirectIntensity));
            m_SkyIntensity = Unpack(o.Find(x => x.skyIntensity));
            m_EmissiveIntensity = Unpack(o.Find(x => x.emissiveIntensity));
            m_FireflyClamp = Unpack(o.Find(x => x.fireflyClamp));
            m_RussianRouletteBounce = Unpack(o.Find(x => x.russianRouletteBounce));
            m_UseGBufferPrimary = Unpack(o.Find(x => x.useGBufferPrimary));
            m_ScreenSpacePreTrace = Unpack(o.Find(x => x.screenSpacePreTrace));
            m_ScreenTraceDistance = Unpack(o.Find(x => x.screenTraceDistance));
            m_ScreenTraceSteps = Unpack(o.Find(x => x.screenTraceSteps));
            m_ProxyBackfaceWindow = Unpack(o.Find(x => x.proxyBackfaceWindow));
            m_Denoise = Unpack(o.Find(x => x.denoise));
            m_SeparateDirectShadow = Unpack(o.Find(x => x.separateDirectShadow));
            m_ShadowTemporalWeight = Unpack(o.Find(x => x.shadowTemporalWeight));
            m_ShadowFilterIterations = Unpack(o.Find(x => x.shadowFilterIterations));
            m_ShadowPenumbraScale = Unpack(o.Find(x => x.shadowPenumbraScale));
            m_ShadowSigmaNormal = Unpack(o.Find(x => x.shadowSigmaNormal));
            m_ShadowSigmaColor = Unpack(o.Find(x => x.shadowSigmaColor));
            m_TemporalAccumulation = Unpack(o.Find(x => x.temporalAccumulation));
            m_TemporalWeight = Unpack(o.Find(x => x.temporalWeight));
            m_SpecularTemporalWeight = Unpack(o.Find(x => x.specularTemporalWeight));
            m_TemporalClamp = Unpack(o.Find(x => x.temporalClamp));
            m_DisocclusionSensitivity = Unpack(o.Find(x => x.disocclusionSensitivity));
            m_FoliageDisocclusionRelax = Unpack(o.Find(x => x.foliageDisocclusionRelax));
            m_FireflySuppression = Unpack(o.Find(x => x.fireflySuppression));
            m_SpatialIterations = Unpack(o.Find(x => x.spatialIterations));
            m_SpatialRadiusScale = Unpack(o.Find(x => x.spatialRadiusScale));
            m_AtrousSigmaLuminance = Unpack(o.Find(x => x.atrousSigmaLuminance));
            m_AtrousSigmaNormal = Unpack(o.Find(x => x.atrousSigmaNormal));
            m_AtrousSigmaDepth = Unpack(o.Find(x => x.atrousSigmaDepth));
            m_SpecularFilterStrength = Unpack(o.Find(x => x.specularFilterStrength));
            m_StaticAccumulation = Unpack(o.Find(x => x.staticAccumulation));
            m_MaxAccumulatedSamples = Unpack(o.Find(x => x.maxAccumulatedSamples));
            m_DebugView = Unpack(o.Find(x => x.debugView));
        }

        public override void OnInspectorGUI()
        {
            PropertyField(m_Enabled);
            if (!RayTracingScene.Supported)
                EditorGUILayout.HelpBox("DXR 1.1 inline ray tracing is unavailable on this device. Path Tracing is inactive.", MessageType.Warning);

            PropertyField(m_SamplesPerPixel, new GUIContent("Samples / Pixel"));
            PropertyField(m_MaxBounces, new GUIContent("Max Bounces"));
            PropertyField(m_MaxRayDistance, new GUIContent("Max Distance"));
            PropertyField(m_UseGBufferPrimary, new GUIContent("Use G-Buffer"));
            PropertyField(m_Denoise, new GUIContent("Denoise"));
            if (m_Denoise.value.boolValue)
            {
                EditorGUI.indentLevel++;
                PropertyField(m_TemporalAccumulation, new GUIContent("Temporal"));
                PropertyField(m_SpatialIterations, new GUIContent("Spatial Passes"));
                PropertyField(m_StaticAccumulation, new GUIContent("Static Accum."));
                if (m_StaticAccumulation.value.boolValue)
                {
                    EditorGUI.indentLevel++;
                    PropertyField(m_MaxAccumulatedSamples, new GUIContent("Max Samples"));
                    EditorGUI.indentLevel--;
                }
                EditorGUI.indentLevel--;
                EditorGUILayout.HelpBox("Built-in denoisers are bypassed automatically when DLSS Ray Reconstruction is enabled.", MessageType.Info);
            }

            if (AdvancedFoldout())
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.LabelField("Sampling", EditorStyles.miniBoldLabel);
                PropertyField(m_RussianRouletteBounce, new GUIContent("RR Start Bounce"));
                PropertyField(m_FireflyClamp, new GUIContent("Firefly Clamp"));
                if (m_UseGBufferPrimary.value.boolValue)
                {
                    PropertyField(m_ScreenSpacePreTrace, new GUIContent("Screen Pre-Trace"));
                    if (m_ScreenSpacePreTrace.value.boolValue)
                    {
                        EditorGUI.indentLevel++;
                        PropertyField(m_ScreenTraceDistance, new GUIContent("Distance"));
                        PropertyField(m_ScreenTraceSteps, new GUIContent("Steps"));
                        EditorGUI.indentLevel--;
                    }
                    PropertyField(m_ProxyBackfaceWindow, new GUIContent("Proxy Skip Window"));
                }

                EditorGUILayout.Space(2f);
                EditorGUILayout.LabelField("Lighting", EditorStyles.miniBoldLabel);
                PropertyField(m_SunAngularDiameter, new GUIContent("Sun Diameter"));
                PropertyField(m_IndirectIntensity, new GUIContent("Indirect"));
                PropertyField(m_SkyIntensity, new GUIContent("Sky"));
                PropertyField(m_EmissiveIntensity, new GUIContent("Emissive"));

                if (m_Denoise.value.boolValue)
                {
                    if (m_UseGBufferPrimary.value.boolValue)
                    {
                        EditorGUILayout.Space(2f);
                        EditorGUILayout.LabelField("Sun Shadow", EditorStyles.miniBoldLabel);
                        PropertyField(m_SeparateDirectShadow, new GUIContent("Separate Channel"));
                        if (m_SeparateDirectShadow.value.boolValue)
                        {
                            EditorGUI.indentLevel++;
                            if (m_TemporalAccumulation.value.boolValue)
                                PropertyField(m_ShadowTemporalWeight, new GUIContent("Temporal Weight"));
                            PropertyField(m_ShadowFilterIterations, new GUIContent("Filter Passes"));
                            if (m_ShadowFilterIterations.value.intValue > 0)
                            {
                                PropertyField(m_ShadowPenumbraScale, new GUIContent("Penumbra Scale"));
                                PropertyField(m_ShadowSigmaNormal, new GUIContent("Sigma Normal"));
                                PropertyField(m_ShadowSigmaColor, new GUIContent("Sigma Color"));
                            }
                            EditorGUI.indentLevel--;
                        }
                    }

                    if (m_TemporalAccumulation.value.boolValue)
                    {
                        EditorGUILayout.Space(2f);
                        EditorGUILayout.LabelField("Temporal", EditorStyles.miniBoldLabel);
                        PropertyField(m_TemporalWeight, new GUIContent("Diffuse Weight"));
                        PropertyField(m_SpecularTemporalWeight, new GUIContent("Specular Weight"));
                        PropertyField(m_TemporalClamp, new GUIContent("Clamp"));
                        PropertyField(m_DisocclusionSensitivity, new GUIContent("Disocclusion"));
                        PropertyField(m_FoliageDisocclusionRelax, new GUIContent("Foliage Relax"));
                        PropertyField(m_FireflySuppression, new GUIContent("Firefly Suppress"));
                    }

                    if (m_SpatialIterations.value.intValue > 0)
                    {
                        EditorGUILayout.Space(2f);
                        EditorGUILayout.LabelField("Spatial (À-Trous)", EditorStyles.miniBoldLabel);
                        PropertyField(m_SpatialRadiusScale, new GUIContent("Radius Scale"));
                        PropertyField(m_AtrousSigmaLuminance, new GUIContent("Sigma Luma"));
                        PropertyField(m_AtrousSigmaNormal, new GUIContent("Sigma Normal"));
                        PropertyField(m_AtrousSigmaDepth, new GUIContent("Sigma Depth"));
                        PropertyField(m_SpecularFilterStrength, new GUIContent("Specular Strength"));
                    }
                }
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space(2f);
            PropertyField(m_DebugView, new GUIContent("Debug View"));
        }
    }
}
