using System.Linq;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    // Inspector GUI of the anti-aliasing and image reconstruction settings of GRRPCamera, shared by
    // the camera inspector and the Scene view camera settings.
    static class GRRPAntialiasingGUI
    {
        static class Content
        {
            public static readonly GUIContent Antialiasing = new GUIContent("Anti-aliasing", "Selects the camera's anti-aliasing and image reconstruction method.");
            public static readonly GUIContent StaticBlend = new GUIContent("Static Blend", "Weight of the current frame when the image is static. Lower values are smoother but resolve detail more slowly.");
            public static readonly GUIContent MotionBlend = new GUIContent("Motion Blend", "Weight of the current frame under fast motion. Higher values reduce ghosting.");
            public static readonly GUIContent HistoryClamp = new GUIContent("History Clamp", "Width of the neighborhood color box that rejects stale history, in standard deviations. Lower values reduce ghosting but flicker more.");
            public static readonly GUIContent JitterScale = new GUIContent("Jitter Scale", "Scale of the sub-pixel projection jitter. Lower values are sharper but alias more.");
            public static readonly GUIContent Quality = new GUIContent("Quality", "Internal render resolution preset. Geometry level of detail always targets the output resolution.");
            public static readonly GUIContent ScreenPercentage = new GUIContent("Screen Percentage", "Internal render resolution in percent of the output resolution.");
            public static readonly GUIContent Sharpness = new GUIContent("Sharpness", "Contrast adaptive sharpening applied after upscaling.");
            public static readonly GUIContent MaxSamples = new GUIContent("Max Samples", "Maximum accumulated samples per output pixel when the image is static, scaled by the upscale factor. Higher values resolve more detail but react slower.");
            public static readonly GUIContent UpscaleHistoryClamp = new GUIContent("History Clamp", "Width of the neighborhood color box that rejects stale history, in standard deviations. Lower values reduce ghosting but flicker more.");
            public static readonly GUIContent Model = new GUIContent("Model Preset", "DLSS Super Resolution model. Recommended selects the model for the current quality mode.");
            public static readonly GUIContent RayReconstruction = new GUIContent("Ray Reconstruction", "Uses NVIDIA DLSS Ray Reconstruction (Streamline D3D12) to replace all built-in denoisers (GI, Reflections, Shadows, AO, Foliage, and Path Tracing) and upscale simultaneously.");
            public static readonly GUIContent RayReconstructionPreset = new GUIContent("DLSS-RR Preset", "NVIDIA DLSS Ray Reconstruction model preset. Preset E and Preset F use the Transformer denoiser (Preset F is the latest model).");
            public static readonly GUIContent OutputUpscaleScale = new GUIContent("Output Upscale Resolution", "Scales only the upscaler output resolution while keeping the internal input resolution unchanged, then downsamples back to display resolution.");
            public static readonly GUIContent ResolutionPreview = new GUIContent("Effective Resolution", "Internal render resolution -> upscaler output resolution -> display resolution.");
            public static readonly GUIContent[] DLSSQuality = QualityOptions("DLAA");
            public static readonly GUIContent[] FSRQuality = QualityOptions("Native AA");

            static GUIContent[] QualityOptions(string native) => new[]
            {
                new GUIContent(native), new GUIContent("Quality"), new GUIContent("Balanced"),
                new GUIContent("Performance"), new GUIContent("Ultra Performance")
            };
        }

        static readonly int[] s_QualityValues = { 0, 1, 2, 3, 4 };
        static readonly GUIContent[] s_ModelLabels =
        {
            new GUIContent("Recommended"), new GUIContent("DLSS 3 · F (CNN)"), new GUIContent("DLSS 4 · J"),
            new GUIContent("DLSS 4 · K"), new GUIContent("DLSS 4.5 · L"), new GUIContent("DLSS 4.5 · M")
        };
        static readonly int[] s_Models = ((DLSSModel[])System.Enum.GetValues(typeof(DLSSModel)))
            .Where(DlssReconstruction.IsModelAvailable).Select(model => (int)model).ToArray();
        static readonly GUIContent[] s_AvailableModelLabels = s_Models.Select(model => s_ModelLabels[model]).ToArray();

        // Draws the anti-aliasing and reconstruction settings of GRRPCamera data. Returns whether
        // they changed; the changes are applied to data.
        public static bool Draw(SerializedObject data, GUIContent modeLabel = null)
        {
            data.Update();
            EditorGUI.BeginChangeCheck();
            SerializedProperty mode = data.FindProperty("antialiasing");
            EditorGUILayout.PropertyField(mode, modeLabel ?? Content.Antialiasing);
            if (!mode.hasMultipleDifferentValues)
            {
                EditorGUI.indentLevel++;
                var activeMode = (AntialiasingMode)mode.enumValueIndex;
                switch (activeMode)
                {
                    case AntialiasingMode.Temporal:
                        DrawTemporal(data.FindProperty("temporal"));
                        break;
                    case AntialiasingMode.TemporalSuperResolution:
                        DrawSuperResolution(data.FindProperty("superResolution"));
                        DrawUpscaleOutputScale(data, activeMode);
                        break;
                    case AntialiasingMode.DLSS:
                        DrawDLSS(data.FindProperty("dlss"));
                        DrawUpscaleOutputScale(data, activeMode);
                        break;
                    case AntialiasingMode.FSR3:
                        DrawFSR(data.FindProperty("fsr3"));
                        DrawUpscaleOutputScale(data, activeMode);
                        break;
                }
                EditorGUI.indentLevel--;
            }
            bool changed = EditorGUI.EndChangeCheck();
            data.ApplyModifiedProperties();
            return changed;
        }

        static void DrawSuperResolution(SerializedProperty settings)
        {
            SerializedProperty quality = settings.FindPropertyRelative("quality");
            EditorGUILayout.PropertyField(quality, Content.Quality);
            if (quality.hasMultipleDifferentValues || (UpscalingQuality)quality.enumValueIndex == UpscalingQuality.Custom)
                EditorGUILayout.PropertyField(settings.FindPropertyRelative("screenPercentage"), Content.ScreenPercentage);
            EditorGUILayout.PropertyField(settings.FindPropertyRelative("sharpness"), Content.Sharpness);
            EditorGUILayout.PropertyField(settings.FindPropertyRelative("maxSamples"), Content.MaxSamples);
            EditorGUILayout.PropertyField(settings.FindPropertyRelative("historyClamp"), Content.UpscaleHistoryClamp);
        }

        static void DrawTemporal(SerializedProperty temporal)
        {
            EditorGUILayout.PropertyField(temporal.FindPropertyRelative("staticBlend"), Content.StaticBlend);
            EditorGUILayout.PropertyField(temporal.FindPropertyRelative("motionBlend"), Content.MotionBlend);
            EditorGUILayout.PropertyField(temporal.FindPropertyRelative("historyClamp"), Content.HistoryClamp);
            EditorGUILayout.PropertyField(temporal.FindPropertyRelative("jitterScale"), Content.JitterScale);
        }

        static void DrawDLSS(SerializedProperty settings)
        {
            DrawOptions(settings.FindPropertyRelative("quality"), Content.Quality, Content.DLSSQuality, s_QualityValues);

            SerializedProperty rrProp = settings.FindPropertyRelative("rayReconstruction");
            SerializedProperty rrPresetProp = settings.FindPropertyRelative("rayReconstructionPreset");
            if (rrProp != null)
                EditorGUILayout.PropertyField(rrProp, Content.RayReconstruction);

            bool rrEnabled = rrProp != null && !rrProp.hasMultipleDifferentValues && rrProp.boolValue;
            if (rrEnabled)
            {
                if (rrPresetProp != null)
                    EditorGUILayout.PropertyField(rrPresetProp, Content.RayReconstructionPreset);

                DlssRRStatus status = NativeDlssRayReconstruction.GetStatus();
                if (status.State == DlssRRState.Ready)
                {
                    EditorGUILayout.HelpBox("NVIDIA DLSS Ray Reconstruction is ready (Streamline D3D12). All built-in effect denoisers are automatically disabled and low-resolution effects are interpolated to full resolution.", MessageType.Info);
                }
                else
                {
                    string message = string.IsNullOrEmpty(status.Message)
                        ? $"DLSS Ray Reconstruction unavailable ({status.State}). Falling back to standard DLSS/TSR and built-in denoisers."
                        : status.Message;
                    EditorGUILayout.HelpBox(message, MessageType.Warning);
                }
                return;
            }

            if (!DlssReconstruction.ModuleAvailable)
            {
                EditorGUILayout.HelpBox("DLSS Super Resolution requires Unity's NVIDIA module and an RTX GPU on Windows with Direct3D 11 or 12. This camera uses GRRP temporal reconstruction when DLSS is unavailable.", MessageType.Info);
#if UNITY_EDITOR_WIN
                if (GUILayout.Button("Install NVIDIA Module"))
                    UnityEditor.PackageManager.Client.Add("com.unity.modules.nvidia@1.0.0");
#endif
                return;
            }

            DrawOptions(settings.FindPropertyRelative("model"), Content.Model, s_AvailableModelLabels, s_Models);
            if (!DlssReconstruction.IsModelAvailable(DLSSModel.TransformerM) || !DlssReconstruction.IsModelAvailable(DLSSModel.TransformerL))
                EditorGUILayout.HelpBox("The L and M models require Unity 6000.3.11f1 or newer in the 6.3 LTS stream.", MessageType.Info);
        }

        static void DrawFSR(SerializedProperty settings)
        {
            DrawOptions(settings.FindPropertyRelative("quality"), Content.Quality, Content.FSRQuality, s_QualityValues);
            EditorGUILayout.PropertyField(settings.FindPropertyRelative("sharpness"), Content.Sharpness);
        }

        static void DrawUpscaleOutputScale(SerializedObject data, AntialiasingMode mode)
        {
            SerializedProperty scaleProp = data.FindProperty("upscaleOutputScale");
            if (scaleProp == null)
                return;
            EditorGUILayout.PropertyField(scaleProp, Content.OutputUpscaleScale);
            if (scaleProp.hasMultipleDifferentValues)
                return;

            var displaySize = new Vector2Int(1920, 1080);
            bool reference = true;
            if (data.targetObject is GRRPCamera grrpCam && (grrpCam.gameObject.hideFlags & HideFlags.HideInHierarchy) == 0 && grrpCam.TryGetComponent(out Camera cam) && cam.pixelWidth >= 8 && cam.pixelHeight >= 8)
            {
                displaySize = new Vector2Int(cam.pixelWidth, cam.pixelHeight);
                reference = false;
            }

            Vector2Int outputSize = CameraReconstruction.ResolveOutputSize(displaySize, scaleProp.floatValue);
            float inputRatio = 1f;
            if (mode == AntialiasingMode.DLSS)
            {
                SerializedProperty q = data.FindProperty("dlss")?.FindPropertyRelative("quality");
                if (q != null)
                    inputRatio = CameraReconstruction.QualityRatio((ReconstructionQuality)q.enumValueIndex);
            }
            else if (mode == AntialiasingMode.FSR3)
            {
                SerializedProperty q = data.FindProperty("fsr3")?.FindPropertyRelative("quality");
                if (q != null)
                    inputRatio = CameraReconstruction.QualityRatio((ReconstructionQuality)q.enumValueIndex);
            }
            else if (mode == AntialiasingMode.TemporalSuperResolution)
            {
                SerializedProperty tsr = data.FindProperty("superResolution");
                if (tsr != null)
                {
                    var quality = (UpscalingQuality)tsr.FindPropertyRelative("quality").enumValueIndex;
                    float customPct = tsr.FindPropertyRelative("screenPercentage").floatValue;
                    inputRatio = TemporalSuperResolutionSettings.GetScreenPercentage(quality, customPct) / 100f;
                }
            }

            Vector2Int inputSize = CameraReconstruction.ScaleSize(displaySize, inputRatio);
            string suffix = reference ? " (1080p ref)" : string.Empty;
            string preview = outputSize != displaySize
                ? $"{inputSize.x}×{inputSize.y} → {outputSize.x}×{outputSize.y} → {displaySize.x}×{displaySize.y}{suffix}"
                : $"{inputSize.x}×{inputSize.y} → {outputSize.x}×{outputSize.y}{suffix}";
            EditorGUILayout.LabelField(Content.ResolutionPreview, new GUIContent(preview), EditorStyles.miniLabel);
            if (mode == AntialiasingMode.DLSS && (outputSize.x > inputSize.x * 3 || outputSize.y > inputSize.y * 3))
                EditorGUILayout.HelpBox("Effective upscale ratio exceeds 3.0x; DLSS may fall back to TSR if unsupported by the driver.", MessageType.Info);
        }

        static void DrawOptions(SerializedProperty property, GUIContent label, GUIContent[] labels, int[] values)
        {
            bool mixed = EditorGUI.showMixedValue;
            EditorGUI.showMixedValue = property.hasMultipleDifferentValues;
            int current = System.Array.IndexOf(values, property.intValue) >= 0 ? property.intValue : values[0];
            EditorGUI.BeginChangeCheck();
            int value = EditorGUILayout.IntPopup(label, current, labels, values);
            if (EditorGUI.EndChangeCheck())
                property.intValue = value;
            EditorGUI.showMixedValue = mixed;
        }
    }
}
