using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    public sealed class GRRPFrameGenPreviewWindow : EditorWindow
    {
        static readonly string[] s_BackendLabels = { "Off (Passthrough)", "AMD FSR 3.1 FG", "NVIDIA DLSS-G" };
        static readonly string[] s_DlssMultiLabels = { "2x (1 generated)", "3x (2 generated)", "4x (3 generated)" };
        static readonly string[] s_ResolutionLabels =
        {
            "1280 x 720 (720p)",
            "1600 x 900 (900p)",
            "1920 x 1080 (1080p)",
            "2560 x 1440 (1440p)",
            "3840 x 2160 (2160p)",
            "Custom"
        };
        static readonly Vector2Int[] s_ResolutionPresets =
        {
            new Vector2Int(1280, 720),
            new Vector2Int(1600, 900),
            new Vector2Int(1920, 1080),
            new Vector2Int(2560, 1440),
            new Vector2Int(3840, 2160)
        };

        FrameGenBackend m_Backend = FrameGenBackend.Off;
        int m_DlssMultiFrame = 1;
        int m_ResolutionPreset = 2;
        int m_CustomWidth = 1920;
        int m_CustomHeight = 1080;
        bool m_Vsync;
        bool m_Topmost = true;
        double m_NextRepaintTime;

        [InitializeOnLoadMethod]
        static void RegisterShutdownHooks()
        {
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReloadOrQuit;
            EditorApplication.quitting += OnBeforeReloadOrQuit;
        }

        static void OnBeforeReloadOrQuit()
        {
            NativeFrameGen.Close();
        }

        [MenuItem("GRRP/Frame Generation Preview")]
        [MenuItem("Window/GRRP/Frame Generation Preview")]
        public static void ShowWindow()
        {
            var window = GetWindow<GRRPFrameGenPreviewWindow>("GRRP FrameGen");
            window.minSize = new Vector2(340f, 320f);
            window.Show();
        }

        void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
        }

        void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
        }

        void OnEditorUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now >= m_NextRepaintTime)
            {
                m_NextRepaintTime = now + 0.25;
                Repaint();
            }
        }

        Vector2Int SelectedResolution()
        {
            if (m_ResolutionPreset >= 0 && m_ResolutionPreset < s_ResolutionPresets.Length)
                return s_ResolutionPresets[m_ResolutionPreset];
            return new Vector2Int(Mathf.Clamp(m_CustomWidth, 320, 7680), Mathf.Clamp(m_CustomHeight, 320, 7680));
        }

        void ApplyIfOpen()
        {
            if (!NativeFrameGen.IsOpen)
                return;
            Vector2Int res = SelectedResolution();
            NativeFrameGen.Configure(res.x, res.y, m_Backend, m_DlssMultiFrame, m_Vsync, m_Topmost);
        }

        void OnGUI()
        {
            FrameGenStatus status = NativeFrameGen.GetStatus();

            EditorGUILayout.Space(6f);
            EditorGUILayout.LabelField("Native Frame Generation Window", EditorStyles.boldLabel);
            EditorGUILayout.Space(4f);

            EditorGUI.BeginChangeCheck();
            m_Backend = (FrameGenBackend)EditorGUILayout.Popup("Backend", (int)m_Backend, s_BackendLabels);
            if (m_Backend == FrameGenBackend.DLSSG)
                m_DlssMultiFrame = EditorGUILayout.Popup("DLSS Multi-Frame", m_DlssMultiFrame - 1, s_DlssMultiLabels) + 1;

            m_ResolutionPreset = EditorGUILayout.Popup("Resolution", m_ResolutionPreset, s_ResolutionLabels);
            if (m_ResolutionPreset == s_ResolutionPresets.Length)
            {
                EditorGUI.indentLevel++;
                m_CustomWidth = EditorGUILayout.IntField("Width", m_CustomWidth);
                m_CustomHeight = EditorGUILayout.IntField("Height", m_CustomHeight);
                EditorGUI.indentLevel--;
            }

            m_Vsync = EditorGUILayout.Toggle("VSync", m_Vsync);
            m_Topmost = EditorGUILayout.Toggle("Always on Top", m_Topmost);
            if (EditorGUI.EndChangeCheck())
                ApplyIfOpen();

            EditorGUILayout.Space(8f);
            using (new EditorGUI.DisabledScope(!NativeFrameGen.IsAvailable))
            {
                if (!status.IsOpen)
                {
                    if (GUILayout.Button("Open Preview Window", GUILayout.Height(30f)))
                    {
                        Vector2Int res = SelectedResolution();
                        NativeFrameGen.Open(res.x, res.y, m_Backend, m_DlssMultiFrame, m_Vsync, m_Topmost);
                    }
                }
                else
                {
                    if (GUILayout.Button("Close Preview Window", GUILayout.Height(30f)))
                        NativeFrameGen.Close();
                }
            }

            EditorGUILayout.Space(10f);
            EditorGUILayout.LabelField("Status", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Window", status.IsOpen ? $"Open ({status.Width} x {status.Height})" : "Closed");
                EditorGUILayout.LabelField("State", status.State.ToString());
                EditorGUILayout.LabelField("Active Backend", s_BackendLabels[(int)status.ActiveBackend]);
                if (status.IsOpen)
                {
                    EditorGUILayout.LabelField("Real FPS", $"{status.RealFps:F1}");
                    EditorGUILayout.LabelField("Presented FPS", $"{status.PresentedFps:F1}");
                    EditorGUILayout.LabelField("Presented Frames", status.PresentedFrames.ToString());
                }
                if (!string.IsNullOrEmpty(status.Message))
                    EditorGUILayout.HelpBox(status.Message, status.State == FrameGenState.Error || status.State == FrameGenState.Missing ? MessageType.Error : status.State == FrameGenState.Fallback ? MessageType.Warning : MessageType.Info);
            }

            EditorGUILayout.Space(6f);
            EditorGUILayout.LabelField("SDK Detection", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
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
