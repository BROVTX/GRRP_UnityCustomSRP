using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace GRRP.Editor
{
    [CustomEditor(typeof(RenderStatistics))]
    sealed class RenderStatisticsEditor : VolumeComponentEditor
    {

        SerializedDataParameter m_ShowInGameView, m_ShowInSceneView, m_Scale, m_BackgroundOpacity;
        SerializedDataParameter m_TargetFrameRate, m_UpdateInterval, m_GraphLength, m_Layout;
        // Created in OnEnable: editors are ScriptableObjects, whose initializers may not touch editor GUI.
        StatisticsEntryList m_List;
        StatisticsSelection m_Selection;
        StatisticsPreview m_Preview;

        public override void OnEnable()
        {
            var o = new PropertyFetcher<RenderStatistics>(serializedObject);
            m_ShowInGameView = Unpack(o.Find(x => x.showInGameView));
            m_ShowInSceneView = Unpack(o.Find(x => x.showInSceneView));
            m_Scale = Unpack(o.Find(x => x.scale));
            m_BackgroundOpacity = Unpack(o.Find(x => x.backgroundOpacity));
            m_TargetFrameRate = Unpack(o.Find(x => x.targetFrameRate));
            m_UpdateInterval = Unpack(o.Find(x => x.updateInterval));
            m_GraphLength = Unpack(o.Find(x => x.graphLength));
            m_Layout = Unpack(o.Find(x => x.layout));
            m_List = new StatisticsEntryList();
            m_Selection = new StatisticsSelection();
            m_Preview = new StatisticsPreview();
        }

        public override void OnDisable()
        {
            m_Preview?.Dispose();
            m_Preview = null;
            base.OnDisable();
        }

        public override void OnInspectorGUI()
        {
            GRRPStyles.Header("Display");
            PropertyField(m_ShowInGameView, new GUIContent("Game View"));
            PropertyField(m_ShowInSceneView, new GUIContent("Scene View"));
            PropertyField(m_Scale);
            PropertyField(m_BackgroundOpacity);
            PropertyField(m_TargetFrameRate);
            PropertyField(m_UpdateInterval);
            PropertyField(m_GraphLength);

            GRRPStyles.Header("Statistics");
            DrawOverride();
            m_List.Draw(serializedObject, m_Selection);
            DrawFrameTimingHint();

            GRRPStyles.Header("Layout Preview");
            EditorGUILayout.LabelField("Drag statistics to a corner, an edge or the center; drag within a stack to reorder. Right-click for options.", StatisticsEditorStyles.MutedLabel);
            m_Preview.Draw(serializedObject, (RenderStatistics)target, m_Selection, 280f,
                () => StatisticsPreviewWindow.Open((RenderStatistics)target, m_Selection));
        }

        // CPU and GPU frame timings in players come from FrameTimingManager, which needs a Player setting.
        void DrawFrameTimingHint()
        {
            if (PlayerSettings.enableFrameTimingStats || (Requirements() & StatisticRequirements.FrameTiming) == 0)
                return;
            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.HelpBox("CPU and GPU frame times need Frame Timing Stats in builds. Without it they fall back or show n/a.", MessageType.Info);
                if (GUILayout.Button("Enable", GUILayout.Width(64f), GUILayout.Height(38f)))
                    PlayerSettings.enableFrameTimingStats = true;
            }
        }

        StatisticRequirements Requirements()
        {
            StatisticRequirements requirements = StatisticRequirements.None;
            SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
            for (int i = 0; i < entries.arraySize; i++)
            {
                StatisticDefinition definition = StatisticRegistry.Find(StatisticsEditing.GetId(entries, i));
                if (definition != null)
                    requirements |= definition.Requirements;
            }
            return requirements;
        }

        // Layout changes enable the override themselves; this toggle allows turning it off.
        void DrawOverride()
        {
            SerializedProperty state = m_Layout.overrideState;
            Rect rect = EditorGUILayout.GetControlRect(false, 18f);
            EditorGUI.BeginChangeCheck();
            bool value = EditorGUI.ToggleLeft(rect, new GUIContent("Override Statistics",
                "Use the statistics below instead of those of lower priority volumes. Editing the list turns this on."), state.boolValue);
            if (EditorGUI.EndChangeCheck())
                state.boolValue = value;
        }
    }

    // Large preview of a RenderStatistics layout in its own window.
    sealed class StatisticsPreviewWindow : EditorWindow
    {
        [SerializeField] RenderStatistics m_Target;
        SerializedObject m_SerializedObject;
        StatisticsPreview m_Preview;
        StatisticsSelection m_Selection = new StatisticsSelection();

        public static void Open(RenderStatistics target, StatisticsSelection selection)
        {
            var window = GetWindow<StatisticsPreviewWindow>();
            window.titleContent = new GUIContent("Statistics Layout");
            window.minSize = new Vector2(420f, 280f);
            window.m_Target = target;
            window.m_Selection = selection ?? new StatisticsSelection();
            window.m_SerializedObject = null;
            window.Show();
        }

        void OnEnable()
        {
            m_Preview = new StatisticsPreview();
        }

        void OnDisable()
        {
            m_Preview?.Dispose();
            m_Preview = null;
        }

        void OnGUI()
        {
            if (m_Target == null)
            {
                EditorGUILayout.HelpBox("Select a volume profile with Render Statistics and press Open in Window.", MessageType.Info);
                return;
            }
            if (m_SerializedObject == null || m_SerializedObject.targetObject != m_Target)
                m_SerializedObject = new SerializedObject(m_Target);
            m_SerializedObject.Update();
            using (new EditorGUILayout.VerticalScope(StatisticsEditorStyles.WindowPadding))
            {
                Rect header = EditorGUILayout.GetControlRect(false, 20f);
                GUI.Label(header, m_Target.name + "  •  Render Statistics", EditorStyles.boldLabel);
                var add = new Rect(header.xMax - 110f, header.y + 1f, 110f, 18f);
                if (GUI.Button(add, "Add Statistic…", EditorStyles.miniButton))
                    StatisticsEntryList.OpenPicker(add, m_SerializedObject, m_Selection);
                m_Preview.Draw(m_SerializedObject, m_Target, m_Selection, position.height - 64f, null);
            }
            m_SerializedObject.ApplyModifiedProperties();
        }
    }
}
