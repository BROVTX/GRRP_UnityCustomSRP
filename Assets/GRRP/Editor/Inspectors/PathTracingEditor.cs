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
        SerializedDataParameter m_HistoryFix, m_HistoryFixFrames;
        SerializedDataParameter m_SpatialIterations, m_SpatialRadiusScale;
        SerializedDataParameter m_AtrousSigmaLuminance, m_AtrousSigmaNormal, m_AtrousSigmaDepth, m_SpecularFilterStrength;
        SerializedDataParameter m_StaticAccumulation, m_MaxAccumulatedSamples;
        SerializedDataParameter m_DebugView;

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
            m_HistoryFix = Unpack(o.Find(x => x.historyFix));
            m_HistoryFixFrames = Unpack(o.Find(x => x.historyFixFrames));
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
                EditorGUILayout.HelpBox("This device does not support DXR 1.1 inline ray tracing. Path Tracing is inactive.", MessageType.Warning);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Sampling & Bounces", EditorStyles.miniLabel);
            PropertyField(m_UseGBufferPrimary, new GUIContent("Use G-Buffer Primary Hit"));
            if (m_UseGBufferPrimary.value.boolValue)
            {
                PropertyField(m_ScreenSpacePreTrace, new GUIContent("Screen-Space Pre-Trace"));
                if (m_ScreenSpacePreTrace.value.boolValue)
                {
                    PropertyField(m_ScreenTraceDistance, new GUIContent("Pre-Trace Distance"));
                    PropertyField(m_ScreenTraceSteps, new GUIContent("Pre-Trace Steps"));
                }
                PropertyField(m_ProxyBackfaceWindow, new GUIContent("Proxy Backface Skip Window"));
            }
            PropertyField(m_SamplesPerPixel, new GUIContent("Samples per Pixel"));
            PropertyField(m_MaxBounces, new GUIContent("Max Bounces"));
            PropertyField(m_MaxRayDistance, new GUIContent("Max Ray Distance"));
            PropertyField(m_RussianRouletteBounce, new GUIContent("Russian Roulette Start Bounce"));
            PropertyField(m_FireflyClamp, new GUIContent("Firefly Clamp"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Lighting & Sky", EditorStyles.miniLabel);
            PropertyField(m_SunAngularDiameter, new GUIContent("Sun Angular Diameter"));
            PropertyField(m_IndirectIntensity, new GUIContent("Indirect Intensity"));
            PropertyField(m_SkyIntensity, new GUIContent("Sky Intensity"));
            PropertyField(m_EmissiveIntensity, new GUIContent("Emissive Intensity"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Denoiser", EditorStyles.miniLabel);
            PropertyField(m_Denoise, new GUIContent("Denoise"));
            EditorGUILayout.HelpBox("When DLSS Ray Reconstruction is enabled on the GRRP Camera, all built-in denoisers are automatically bypassed.", MessageType.Info);

            if (m_Denoise.value.boolValue)
            {
                if (m_UseGBufferPrimary.value.boolValue)
                {
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("Direct Sun Shadow Channel", EditorStyles.miniLabel);
                    PropertyField(m_SeparateDirectShadow, new GUIContent("Separate Direct Sun Shadow"));
                    if (m_SeparateDirectShadow.value.boolValue)
                    {
                        if (m_TemporalAccumulation.value.boolValue)
                            PropertyField(m_ShadowTemporalWeight, new GUIContent("Shadow Temporal Weight"));
                        PropertyField(m_ShadowFilterIterations, new GUIContent("Shadow Filter Iterations"));
                        if (m_ShadowFilterIterations.value.intValue > 0 || (m_TemporalAccumulation.value.boolValue && m_HistoryFix.value.boolValue))
                        {
                            PropertyField(m_ShadowPenumbraScale, new GUIContent("Shadow Penumbra Scale"));
                            PropertyField(m_ShadowSigmaNormal, new GUIContent("Shadow Sigma Normal"));
                            PropertyField(m_ShadowSigmaColor, new GUIContent("Shadow Sigma Color"));
                        }
                    }
                }

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Temporal Accumulation", EditorStyles.miniLabel);
                PropertyField(m_TemporalAccumulation, new GUIContent("Temporal Accumulation"));
                if (m_TemporalAccumulation.value.boolValue)
                {
                    PropertyField(m_TemporalWeight, new GUIContent("Diffuse Temporal Weight"));
                    PropertyField(m_SpecularTemporalWeight, new GUIContent("Specular Temporal Weight"));
                    PropertyField(m_TemporalClamp, new GUIContent("Neighborhood Clamp"));
                    PropertyField(m_DisocclusionSensitivity, new GUIContent("Disocclusion Sensitivity"));
                    PropertyField(m_FoliageDisocclusionRelax, new GUIContent("Foliage Disocclusion Relax"));
                    PropertyField(m_FireflySuppression, new GUIContent("Firefly Suppression"));
                }
                PropertyField(m_StaticAccumulation, new GUIContent("Static Accumulation"));
                if (m_StaticAccumulation.value.boolValue)
                    PropertyField(m_MaxAccumulatedSamples, new GUIContent("Max Accumulated Samples"));

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Spatial Filter (À-Trous)", EditorStyles.miniLabel);
                if (m_TemporalAccumulation.value.boolValue)
                {
                    PropertyField(m_HistoryFix, new GUIContent("History Fix (Disocclusion)"));
                    if (m_HistoryFix.value.boolValue)
                        PropertyField(m_HistoryFixFrames, new GUIContent("History Fix Frames"));
                }
                PropertyField(m_SpatialIterations, new GUIContent("À-Trous Iterations"));
                if (m_SpatialIterations.value.intValue > 0)
                {
                    PropertyField(m_SpatialRadiusScale, new GUIContent("Radius Scale"));
                    PropertyField(m_AtrousSigmaLuminance, new GUIContent("Sigma Luminance"));
                    PropertyField(m_AtrousSigmaNormal, new GUIContent("Sigma Normal"));
                    PropertyField(m_AtrousSigmaDepth, new GUIContent("Sigma Depth"));
                    PropertyField(m_SpecularFilterStrength, new GUIContent("Specular Filter Strength"));
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Debug", EditorStyles.miniLabel);
            PropertyField(m_DebugView);
        }
    }
}
