using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Anti-aliasing and upscaling of the Scene view cameras, edited in the Scene Camera settings
    // window. One set of settings is shared by every Scene view and kept in the editor preferences;
    // each Scene view camera carries a hidden GRRPCamera copy, so rendering treats it like any
    // other camera.
    [InitializeOnLoad]
    static class GRRPSceneViewCameraSettings
    {
        const string kPreferenceKey = "GRRP.SceneViewCamera.Antialiasing";
        static readonly GUIContent s_Header = new GUIContent("Anti-aliasing");
        static readonly GUIContent s_Mode = new GUIContent("Mode", "Anti-aliasing and image reconstruction method of the Scene view cameras.");

        static GameObject s_Host;
        static GRRPCamera s_Settings;
        static SerializedObject s_Data;
        static int s_Version;
        // Settings version applied to the camera of each Scene view.
        static readonly System.Collections.Generic.Dictionary<SceneView, int> s_Applied = new System.Collections.Generic.Dictionary<SceneView, int>();

        static GRRPSceneViewCameraSettings()
        {
            SceneViewCameraWindow.additionalSettingsGui += DrawSettings;
            SceneView.beforeSceneGui += Apply;
        }

        static bool Active => GraphicsSettings.currentRenderPipeline is GRRPAsset;

        static GRRPCamera Settings
        {
            get
            {
                if (s_Settings != null)
                    return s_Settings;
                // Not HideAndDontSave: it includes NotEditable, which disables the settings GUI.
                s_Host = new GameObject("GRRP Scene View Camera Settings") { hideFlags = HideFlags.HideInHierarchy | HideFlags.DontSave };
                s_Host.SetActive(false);
                s_Settings = s_Host.AddComponent<GRRPCamera>();
                string json = EditorPrefs.GetString(kPreferenceKey, string.Empty);
                if (!string.IsNullOrEmpty(json))
                    EditorJsonUtility.FromJsonOverwrite(json, s_Settings);
                s_Data = null;
                s_Version++;
                return s_Settings;
            }
        }

        static void DrawSettings(SceneView sceneView)
        {
            if (!Active)
                return;
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(s_Header, EditorStyles.boldLabel);
            GRRPCamera settings = Settings;
            s_Data ??= new SerializedObject(settings);
            if (!GRRPAntialiasingGUI.Draw(s_Data, s_Mode))
                return;
            EditorPrefs.SetString(kPreferenceKey, EditorJsonUtility.ToJson(settings));
            s_Version++;
            SceneView.RepaintAll();
        }

        // Copies the shared settings onto the camera of sceneView when they changed.
        static void Apply(SceneView sceneView)
        {
            Camera camera = sceneView.camera;
            if (!Active || camera == null)
                return;
            GRRPCamera settings = Settings;
            if (!camera.TryGetComponent(out GRRPCamera data))
            {
                data = camera.gameObject.AddComponent<GRRPCamera>();
                s_Applied.Remove(sceneView);
            }
            if (s_Applied.TryGetValue(sceneView, out int version) && version == s_Version)
                return;
            EditorUtility.CopySerialized(settings, data);
            data.hideFlags = HideFlags.HideAndDontSave;
            data.ResetTemporalHistory();
            s_Applied[sceneView] = s_Version;
            if (s_Applied.Count > SceneView.sceneViews.Count)
                foreach (SceneView closed in System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(s_Applied.Keys, view => view == null)))
                    s_Applied.Remove(closed);
        }
    }
}
