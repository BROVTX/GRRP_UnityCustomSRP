using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    [CustomEditor(typeof(Camera)), CanEditMultipleObjects, SupportedOnRenderPipeline(typeof(GRRPAsset))]
    sealed class GRRPCameraEditor : UnityEditor.Editor
    {
        static readonly string[] s_BackendLabels = { "Off (Passthrough)", "AMD FSR 3.1 FG", "NVIDIA DLSS-G" };
        static readonly string[] s_DlssMultiLabels = { "2x (1 generated)", "3x (2 generated)", "4x (3 generated)" };

        CameraEditor.Settings m_Settings;
        GameObject m_DefaultsHost;
        SerializedObject m_Data;
        bool m_DataIsDefaults;
        double m_NextRepaintTime;

        [InitializeOnLoadMethod]
        static void RegisterFrameGenShutdownHooks()
        {
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReloadOrQuit;
            EditorApplication.quitting += OnBeforeReloadOrQuit;
            NativeFrameGen.FocusGameViewCallback = FocusGameView;
        }

        static bool IsGameViewFocused()
        {
            EditorWindow focused = EditorWindow.focusedWindow;
            return focused != null && focused.GetType().FullName == "UnityEditor.GameView";
        }

        static void FocusGameView()
        {
            if (IsGameViewFocused())
                return;
            System.Type gameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameViewType == null)
                return;
            EditorWindow gameView = EditorWindow.GetWindow(gameViewType, false, null, false);
            if (gameView != null)
                gameView.Focus();
        }

        static void OnBeforeReloadOrQuit()
        {
            NativeFrameGen.Close();
        }

        CameraEditor.Settings Settings => m_Settings ??= new CameraEditor.Settings(serializedObject);

        void OnEnable()
        {
            Settings.OnEnable();
            RebuildData();
            Undo.undoRedoPerformed += RebuildData;
            EditorApplication.update += OnEditorUpdate;
        }

        void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            Undo.undoRedoPerformed -= RebuildData;
            if (m_DefaultsHost != null)
                DestroyImmediate(m_DefaultsHost);
            m_Data = null;
        }

        void OnEditorUpdate()
        {
            if (!NativeFrameGen.IsOpen)
                return;
            double now = EditorApplication.timeSinceStartup;
            if (now >= m_NextRepaintTime)
            {
                m_NextRepaintTime = now + 0.25;
                Repaint();
            }
        }

        Camera[] Cameras => targets.OfType<Camera>().ToArray();

        bool AllHaveData() => Cameras.All(c => c.GetComponent<GRRPCamera>() != null);

        void RebuildData()
        {
            if (AllHaveData())
            {
                m_Data = new SerializedObject(Cameras.Select(c => (Object)c.GetComponent<GRRPCamera>()).ToArray());
                m_DataIsDefaults = false;
                return;
            }
            if (m_DefaultsHost == null)
            {
                m_DefaultsHost = new GameObject("GRRP Camera Defaults") { hideFlags = HideFlags.DontSave | HideFlags.HideInHierarchy };
                m_DefaultsHost.AddComponent<Camera>().enabled = false;
                m_DefaultsHost.AddComponent<GRRPCamera>();
            }
            GRRPCamera existing = Cameras.Select(c => c.GetComponent<GRRPCamera>()).FirstOrDefault(c => c != null);
            if (existing != null)
                EditorUtility.CopySerialized(existing, m_DefaultsHost.GetComponent<GRRPCamera>());
            m_Data = new SerializedObject(m_DefaultsHost.GetComponent<GRRPCamera>());
            m_DataIsDefaults = true;
        }

        void CommitDefaults()
        {
            GRRPCamera edited = m_DefaultsHost.GetComponent<GRRPCamera>();
            foreach (Camera camera in Cameras)
            {
                GRRPCamera data = camera.GetComponent<GRRPCamera>();
                if (data == null)
                    data = Undo.AddComponent<GRRPCamera>(camera.gameObject);
                else
                    Undo.RecordObject(data, "Change GRRP Camera Settings");
                EditorUtility.CopySerialized(edited, data);
                data.hideFlags |= HideFlags.HideInInspector;
                EditorUtility.SetDirty(data);
            }
            RebuildData();
        }

        public override void OnInspectorGUI()
        {
            if (m_Data == null || m_DataIsDefaults == AllHaveData() || m_Data.targetObjects.Any(o => o == null))
                RebuildData();

            Settings.Update();

            GRRPStyles.Header("Projection");
            Settings.DrawProjection();
            Settings.DrawClippingPlanes();

            GRRPStyles.Header("Rendering");
            Settings.DrawCullingMask();
            Settings.DrawOcclusionCulling();
            DrawAntialiasing();

            GRRPStyles.Header("Frame Generation");
            DrawFrameGen();

            GRRPStyles.Header("Environment");
            Settings.DrawClearFlags();
            if (Settings.clearFlags.hasMultipleDifferentValues || (CameraClearFlags)Settings.clearFlags.intValue == CameraClearFlags.SolidColor)
                Settings.DrawBackgroundColor();

            GRRPStyles.Header("Output");
            Settings.DrawTargetTexture(false);
            Settings.DrawNormalizedViewPort();
            Settings.DrawDepth();
            Settings.DrawMultiDisplay();

            Settings.ApplyModifiedProperties();
        }

        void DrawAntialiasing()
        {
            bool changed = GRRPAntialiasingGUI.Draw(m_Data);
            m_Data.Update();
            SerializedProperty fpsProp = m_Data.FindProperty("targetFrameRate");
            if (fpsProp != null)
            {
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.IntSlider(fpsProp, 0, 240, new GUIContent("Target FPS (0 = Off)"));
                if (EditorGUI.EndChangeCheck())
                {
                    m_Data.ApplyModifiedProperties();
                    changed = true;
                }
            }
            if (changed && m_DataIsDefaults)
                CommitDefaults();
        }

        void DrawFrameGen()
        {
            m_Data.Update();
            SerializedProperty fgProp = m_Data.FindProperty("frameGen");
            if (fgProp == null)
                return;

            SerializedProperty backendProp = fgProp.FindPropertyRelative("backend");
            SerializedProperty dlssMultiProp = fgProp.FindPropertyRelative("dlssMultiFrame");
            SerializedProperty resPresetProp = fgProp.FindPropertyRelative("resolutionPreset");
            SerializedProperty customWProp = fgProp.FindPropertyRelative("customWidth");
            SerializedProperty customHProp = fgProp.FindPropertyRelative("customHeight");
            SerializedProperty vsyncProp = fgProp.FindPropertyRelative("vsync");
            SerializedProperty topmostProp = fgProp.FindPropertyRelative("topmost");
            SerializedProperty renderUIProp = fgProp.FindPropertyRelative("renderUI");
            SerializedProperty forwardInputProp = fgProp.FindPropertyRelative("forwardInput");
            SerializedProperty enableInBuildProp = fgProp.FindPropertyRelative("enableInBuild");

            bool changed = false;
            EditorGUI.BeginChangeCheck();

            int backendIdx = EditorGUILayout.Popup("Backend", Mathf.Clamp(backendProp.intValue, 0, s_BackendLabels.Length - 1), s_BackendLabels);
            backendProp.intValue = backendIdx;

            if ((FrameGenBackend)backendIdx == FrameGenBackend.DLSSG)
            {
                int multiIdx = Mathf.Clamp(dlssMultiProp.intValue - 1, 0, s_DlssMultiLabels.Length - 1);
                dlssMultiProp.intValue = EditorGUILayout.Popup("DLSS Multi-Frame", multiIdx, s_DlssMultiLabels) + 1;
            }

            EditorGUILayout.PropertyField(resPresetProp, new GUIContent("Resolution"));
            if ((FrameGenResolutionPreset)resPresetProp.enumValueIndex == FrameGenResolutionPreset.Custom)
            {
                EditorGUI.indentLevel++;
                EditorGUILayout.PropertyField(customWProp, new GUIContent("Width"));
                EditorGUILayout.PropertyField(customHProp, new GUIContent("Height"));
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.PropertyField(vsyncProp, new GUIContent("VSync"));
            EditorGUILayout.PropertyField(topmostProp, new GUIContent("Always on Top"));
            EditorGUILayout.PropertyField(renderUIProp, new GUIContent("Render UI Overlay"));
            EditorGUILayout.PropertyField(forwardInputProp, new GUIContent("Forward Input & Lock Cursor"));
            EditorGUILayout.PropertyField(enableInBuildProp, new GUIContent("Enable in Build"));

            if (EditorGUI.EndChangeCheck())
            {
                m_Data.ApplyModifiedProperties();
                changed = true;
            }

            if (changed && m_DataIsDefaults)
                CommitDefaults();

            GRRPCamera activeCamData = m_Data.targetObject as GRRPCamera;
            FrameGenSettings fg = activeCamData != null && activeCamData.frameGen != null ? activeCamData.frameGen : GRRPCamera.DefaultFrameGen;

            if (changed && NativeFrameGen.IsOpen)
            {
                Vector2Int res = fg.GetResolution();
                NativeFrameGen.Configure(res.x, res.y, fg.backend, fg.dlssMultiFrame, fg.vsync, fg.topmost);
            }

            FrameGenStatus status = NativeFrameGen.GetStatus();

            EditorGUILayout.Space(4f);
            using (new EditorGUI.DisabledScope(!NativeFrameGen.IsAvailable))
            {
                if (!status.IsOpen)
                {
                    if (GUILayout.Button("Open Preview Window", GUILayout.Height(26f)))
                    {
                        if (m_DataIsDefaults)
                            CommitDefaults();
                        Vector2Int res = fg.GetResolution();
                        if (NativeFrameGen.Open(res.x, res.y, fg.backend, fg.dlssMultiFrame, fg.vsync, fg.topmost) && Application.isPlaying && fg.forwardInput)
                            FocusGameView();
                    }
                }
                else
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("Close Preview Window", GUILayout.Height(26f)))
                            NativeFrameGen.Close();
                        if (GUILayout.Button(status.IsFullscreen ? "Windowed (F11)" : "Fullscreen (F11)", GUILayout.Height(26f), GUILayout.Width(130f)))
                            NativeFrameGen.ToggleFullscreen();
                    }
                }
            }

            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                string windowLabel = status.IsOpen
                    ? (status.IsFullscreen ? $"Open ({status.Width} x {status.Height}, Fullscreen)" : $"Open ({status.Width} x {status.Height})")
                    : "Closed";
                EditorGUILayout.LabelField("Window", windowLabel);
                EditorGUILayout.LabelField("State", status.State.ToString());
                EditorGUILayout.LabelField("Active Backend", s_BackendLabels[Mathf.Clamp((int)status.ActiveBackend, 0, s_BackendLabels.Length - 1)]);
                if (status.IsOpen)
                {
                    EditorGUILayout.LabelField("Real FPS", $"{status.RealFps:F1}");
                    EditorGUILayout.LabelField("Presented FPS", $"{status.PresentedFps:F1}");
                    EditorGUILayout.LabelField("Presented Frames", status.PresentedFrames.ToString());
                    if (fg.forwardInput)
                    {
                        string inputState = status.IsCursorLocked
                            ? "Cursor Locked (Esc to unlock)"
                            : (status.IsFocused ? "Focused (Click to lock in Play Mode)" : "Unfocused");
                        EditorGUILayout.LabelField("Input", inputState);
                    }
                }
                if (!string.IsNullOrEmpty(status.Message))
                {
                    MessageType msgType = status.State == FrameGenState.Error || status.State == FrameGenState.Missing
                        ? MessageType.Error
                        : status.State == FrameGenState.Fallback ? MessageType.Warning : MessageType.Info;
                    EditorGUILayout.HelpBox(status.Message, msgType);
                }

                bool fsrHdr = (status.SdkFlags & FrameGenSdkFlags.FsrCompiled) != 0;
                bool fsrDll = (status.SdkFlags & FrameGenSdkFlags.FsrDllLoaded) != 0;
                bool dlssHdr = (status.SdkFlags & FrameGenSdkFlags.DlssCompiled) != 0;
                bool dlssDll = (status.SdkFlags & FrameGenSdkFlags.DlssDllLoaded) != 0;
                EditorGUILayout.LabelField("AMD FSR 3.1 FG", $"Headers: {(fsrHdr ? "OK" : "Missing")} | DLL: {(fsrDll ? "OK" : "Missing")}");
                EditorGUILayout.LabelField("NVIDIA DLSS-G", $"Headers: {(dlssHdr ? "OK" : "Missing")} | DLL: {(dlssDll ? "OK" : "Missing")}");
            }
        }
    }
}
