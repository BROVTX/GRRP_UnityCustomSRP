using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    // Edits the entries of a RenderStatistics layout through serialized properties, so every change
    // supports undo and marks the layout parameter as overridden.
    static class StatisticsEditing
    {
        const string kEntries = "layout.m_Value.entries";
        const string kOverride = "layout.m_OverrideState";

        public static SerializedProperty Entries(SerializedObject serializedObject) => serializedObject.FindProperty(kEntries);

        // Applies change during OnGUI of the editor that owns serializedObject.
        public static void Modify(SerializedObject serializedObject, Action<SerializedProperty> change)
        {
            change(Entries(serializedObject));
            serializedObject.FindProperty(kOverride).boolValue = true;
            serializedObject.ApplyModifiedProperties();
        }

        // Applies change from a callback outside OnGUI, such as a menu or another window.
        public static void ModifyDeferred(SerializedObject serializedObject, Action<SerializedProperty> change)
        {
            if (serializedObject == null || serializedObject.targetObject == null)
                return;
            serializedObject.Update();
            Modify(serializedObject, change);
            // The inspector and the preview window both show the layout.
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
        }

        public static string GetId(SerializedProperty entries, int index) => Element(entries, index, "id").stringValue;
        public static StatisticDisplay GetDisplay(SerializedProperty entries, int index) => (StatisticDisplay)Element(entries, index, "display").enumValueIndex;
        public static Color GetColor(SerializedProperty entries, int index) => Element(entries, index, "color").colorValue;
        public static StatisticAnchor GetAnchor(SerializedProperty entries, int index) => (StatisticAnchor)Element(entries, index, "anchor").enumValueIndex;

        public static void SetDisplay(SerializedProperty entries, int index, StatisticDisplay display) => Element(entries, index, "display").enumValueIndex = (int)display;
        public static void SetColor(SerializedProperty entries, int index, Color color) => Element(entries, index, "color").colorValue = color;
        public static void SetAnchor(SerializedProperty entries, int index, StatisticAnchor anchor) => Element(entries, index, "anchor").enumValueIndex = (int)anchor;

        static SerializedProperty Element(SerializedProperty entries, int index, string field) =>
            entries.GetArrayElementAtIndex(index).FindPropertyRelative(field);

        // Inserts a statistic at index, or at the end when index is out of range; returns its index.
        public static int Insert(SerializedProperty entries, StatisticDefinition definition, StatisticAnchor anchor, int index = -1)
        {
            if (index < 0 || index > entries.arraySize)
                index = entries.arraySize;
            entries.InsertArrayElementAtIndex(index);
            SerializedProperty element = entries.GetArrayElementAtIndex(index);
            element.FindPropertyRelative("id").stringValue = definition.Id;
            element.FindPropertyRelative("display").enumValueIndex = (int)StatisticDisplay.Value;
            element.FindPropertyRelative("color").colorValue = definition.DefaultColor;
            element.FindPropertyRelative("anchor").enumValueIndex = (int)anchor;
            return index;
        }

        public static void Remove(SerializedProperty entries, int index)
        {
            if (index >= 0 && index < entries.arraySize)
                entries.DeleteArrayElementAtIndex(index);
        }

        // Entry indices of one anchor, in stacking order.
        public static void Members(SerializedProperty entries, StatisticAnchor anchor, List<int> result, int exclude = -1)
        {
            result.Clear();
            for (int i = 0; i < entries.arraySize; i++)
                if (i != exclude && GetAnchor(entries, i) == anchor)
                    result.Add(i);
        }

        static readonly List<int> s_Members = new List<int>();

        // Moves entry from to position slot of the stack of anchor; returns its new index.
        public static int Move(SerializedProperty entries, int from, StatisticAnchor anchor, int slot)
        {
            Members(entries, anchor, s_Members, from);
            // Indices below are in the list without the moved entry, which is its final index space.
            int target;
            if (s_Members.Count == 0)
                target = from;
            else if (slot < s_Members.Count)
                target = Collapse(s_Members[Mathf.Max(0, slot)], from);
            else
                target = Collapse(s_Members[s_Members.Count - 1], from) + 1;
            SetAnchor(entries, from, anchor);
            if (target != from)
                entries.MoveArrayElement(from, target);
            return target;
        }

        static int Collapse(int index, int removed) => index > removed ? index - 1 : index;

        public static readonly string[] AnchorNames =
        {
            "Top Left", "Top", "Top Right", "Left", "Center", "Right", "Bottom Left", "Bottom", "Bottom Right"
        };

        // Statistics added by the "essentials" shortcut of an empty layout.
        public static readonly (string id, StatisticDisplay display)[] Essentials =
        {
            ("frame.fps", StatisticDisplay.Value),
            ("frame.time", StatisticDisplay.Graph),
            ("frame.gpu", StatisticDisplay.Value),
            ("render.resolution", StatisticDisplay.Value)
        };

        public static void AddEssentials(SerializedProperty entries)
        {
            foreach (var (id, display) in Essentials)
            {
                StatisticDefinition definition = StatisticRegistry.Find(id);
                if (definition == null)
                    continue;
                int index = Insert(entries, definition, StatisticAnchor.TopLeft);
                SetDisplay(entries, index, definition.Resolve(display));
            }
        }

        public static int CountOf(SerializedProperty entries, string id)
        {
            int count = 0;
            for (int i = 0; i < entries.arraySize; i++)
                if (GetId(entries, i) == id)
                    count++;
            return count;
        }
    }

    static class StatisticsEditorStyles
    {
        public static Color Accent => EditorGUIUtility.isProSkin ? new Color(0.36f, 0.62f, 0.95f) : new Color(0.16f, 0.42f, 0.8f);
        public static Color Panel => EditorGUIUtility.isProSkin ? new Color(0.17f, 0.17f, 0.17f) : new Color(0.82f, 0.82f, 0.82f);
        public static Color PanelHeader => EditorGUIUtility.isProSkin ? new Color(0.21f, 0.21f, 0.21f) : new Color(0.76f, 0.76f, 0.76f);
        public static Color Border => EditorGUIUtility.isProSkin ? new Color(0.1f, 0.1f, 0.1f) : new Color(0.6f, 0.6f, 0.6f);
        public static Color Hover => EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.05f) : new Color(0f, 0f, 0f, 0.05f);
        public static Color Selected => EditorGUIUtility.isProSkin ? new Color(0.24f, 0.37f, 0.59f, 0.6f) : new Color(0.36f, 0.55f, 0.85f, 0.35f);
        public static Color Muted => EditorGUIUtility.isProSkin ? new Color(0.62f, 0.62f, 0.62f) : new Color(0.38f, 0.38f, 0.38f);
        public static Color Missing => new Color(1f, 0.42f, 0.38f);

        static GUIStyle s_SectionLabel;
        static GUIStyle s_RowLabel;
        static GUIStyle s_MutedLabel;
        static GUIStyle s_CenteredMuted;
        static GUIStyle s_ListTitle;
        static GUIStyle s_MutedRight;
        static GUIStyle s_OnPreview;
        static GUIStyle s_GhostLabel;
        static GUIStyle s_WindowPadding;

        public static GUIStyle SectionLabel => s_SectionLabel ??= new GUIStyle(EditorStyles.miniBoldLabel)
        {
            normal = { textColor = Muted },
            alignment = TextAnchor.MiddleLeft
        };

        public static GUIStyle RowLabel => s_RowLabel ??= new GUIStyle(EditorStyles.label)
        {
            alignment = TextAnchor.MiddleLeft,
            clipping = TextClipping.Clip
        };

        public static GUIStyle MutedLabel => s_MutedLabel ??= new GUIStyle(EditorStyles.miniLabel)
        {
            normal = { textColor = Muted },
            clipping = TextClipping.Clip
        };

        public static GUIStyle CenteredMuted => s_CenteredMuted ??= new GUIStyle(EditorStyles.wordWrappedMiniLabel)
        {
            normal = { textColor = Muted },
            alignment = TextAnchor.MiddleCenter
        };

        public static GUIStyle ListTitle => s_ListTitle ??= new GUIStyle(EditorStyles.boldLabel)
        {
            richText = true,
            alignment = TextAnchor.MiddleLeft
        };

        public static GUIStyle MutedRight => s_MutedRight ??= new GUIStyle(MutedLabel) { alignment = TextAnchor.MiddleRight };

        // Centered text over the dark preview image.
        public static GUIStyle OnPreview => s_OnPreview ??= new GUIStyle(CenteredMuted) { normal = { textColor = new Color(1f, 1f, 1f, 0.8f) } };

        public static GUIStyle GhostLabel => s_GhostLabel ??= new GUIStyle(EditorStyles.miniBoldLabel) { normal = { textColor = Color.white } };

        public static GUIStyle WindowPadding => s_WindowPadding ??= new GUIStyle { padding = new RectOffset(8, 8, 6, 8) };

        public static void Outline(Rect rect, Color color, float thickness = 1f)
        {
            EditorGUI.DrawRect(new Rect(rect.x, rect.y, rect.width, thickness), color);
            EditorGUI.DrawRect(new Rect(rect.x, rect.yMax - thickness, rect.width, thickness), color);
            EditorGUI.DrawRect(new Rect(rect.x, rect.y, thickness, rect.height), color);
            EditorGUI.DrawRect(new Rect(rect.xMax - thickness, rect.y, thickness, rect.height), color);
        }

        // 3x3 grid with the cell of anchor filled.
        public static void AnchorIcon(Rect rect, StatisticAnchor anchor, Color color)
        {
            float cell = Mathf.Floor(Mathf.Min(rect.width, rect.height) / 3f);
            float size = cell * 3f;
            float x0 = rect.x + Mathf.Floor((rect.width - size) * 0.5f);
            float y0 = rect.y + Mathf.Floor((rect.height - size) * 0.5f);
            Color dim = color;
            dim.a *= 0.28f;
            for (int i = 0; i < 9; i++)
            {
                var r = new Rect(x0 + (i % 3) * cell, y0 + (i / 3) * cell, cell - 1f, cell - 1f);
                EditorGUI.DrawRect(r, i == (int)anchor ? color : dim);
            }
        }
    }
}
