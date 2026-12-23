using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    // Searchable dropdown listing every registered statistic by category.
    sealed class StatisticPickerWindow : EditorWindow
    {
        const float kWidth = 360f;
        const float kHeight = 460f;
        const float kSearch = 30f;
        const float kFooter = 22f;
        const float kCategory = 22f;
        const float kItem = 40f;
        const string kSearchControl = "GRRPStatisticSearch";

        struct Row
        {
            public string category;
            public StatisticDefinition definition;
            public float y;
            public float height;
        }

        readonly List<Row> m_Rows = new List<Row>();
        Func<string, int> m_Usage;
        Action<StatisticDefinition> m_Pick;
        string m_Search = string.Empty;
        string m_BuiltSearch;
        Vector2 m_Scroll;
        int m_Keyboard = -1;
        bool m_FocusSearch = true;
        bool m_ScrollToKeyboard;
        GUIStyle m_Name;
        GUIStyle m_Description;
        GUIStyle m_Chip;
        GUIStyle m_Category;

        public static void Show(Rect activatorScreen, Func<string, int> usage, Action<StatisticDefinition> pick)
        {
            var window = CreateInstance<StatisticPickerWindow>();
            window.m_Usage = usage;
            window.m_Pick = pick;
            window.wantsMouseMove = true;
            window.ShowAsDropDown(activatorScreen, new Vector2(kWidth, kHeight));
        }

        void OnEnable() => StatisticRegistry.Changed += Rebuild;
        void OnDisable() => StatisticRegistry.Changed -= Rebuild;

        void Rebuild() => m_BuiltSearch = null;

        void BuildRows()
        {
            if (m_BuiltSearch == m_Search)
                return;
            m_BuiltSearch = m_Search;
            m_Rows.Clear();
            string search = m_Search.Trim();
            float y = 0f;
            foreach (string category in StatisticRegistry.Categories)
            {
                bool header = false;
                foreach (StatisticDefinition definition in StatisticRegistry.All)
                {
                    if (definition.Category != category || !Matches(definition, search))
                        continue;
                    if (!header)
                    {
                        m_Rows.Add(new Row { category = category, y = y, height = kCategory });
                        y += kCategory;
                        header = true;
                    }
                    m_Rows.Add(new Row { definition = definition, y = y, height = kItem });
                    y += kItem;
                }
            }
            m_Keyboard = NextItem(-1, 1);
        }

        static bool Matches(StatisticDefinition definition, string search)
        {
            if (search.Length == 0)
                return true;
            foreach (string word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                bool found = definition.Name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    definition.Category.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    definition.Description.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!found)
                    return false;
            }
            return true;
        }

        int NextItem(int from, int direction)
        {
            for (int i = from + direction; i >= 0 && i < m_Rows.Count; i += direction)
                if (m_Rows[i].definition != null)
                    return i;
            return from >= 0 && from < m_Rows.Count ? from : -1;
        }

        void CreateStyles()
        {
            if (m_Name != null)
                return;
            m_Name = new GUIStyle(EditorStyles.boldLabel) { clipping = TextClipping.Clip };
            m_Description = new GUIStyle(EditorStyles.miniLabel) { clipping = TextClipping.Clip, normal = { textColor = StatisticsEditorStyles.Muted } };
            m_Chip = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleCenter, normal = { textColor = StatisticsEditorStyles.Muted } };
            m_Category = new GUIStyle(EditorStyles.miniBoldLabel) { normal = { textColor = StatisticsEditorStyles.Muted } };
        }

        void OnGUI()
        {
            CreateStyles();
            Rect window = new Rect(0f, 0f, position.width, position.height);
            EditorGUI.DrawRect(window, StatisticsEditorStyles.Panel);
            StatisticsEditorStyles.Outline(window, StatisticsEditorStyles.Border);
            HandleKeyboard();

            var search = new Rect(6f, 6f, window.width - 12f, 18f);
            GUI.SetNextControlName(kSearchControl);
            m_Search = EditorGUI.TextField(search, m_Search, EditorStyles.toolbarSearchField);
            if (m_FocusSearch)
            {
                EditorGUI.FocusTextInControl(kSearchControl);
                m_FocusSearch = false;
            }
            BuildRows();

            var list = new Rect(1f, kSearch, window.width - 2f, window.height - kSearch - kFooter);
            float content = m_Rows.Count > 0 ? m_Rows[m_Rows.Count - 1].y + m_Rows[m_Rows.Count - 1].height : 0f;
            if (m_ScrollToKeyboard && m_Keyboard >= 0)
            {
                Row row = m_Rows[m_Keyboard];
                if (row.y < m_Scroll.y)
                    m_Scroll.y = row.y;
                else if (row.y + row.height > m_Scroll.y + list.height)
                    m_Scroll.y = row.y + row.height - list.height;
                m_ScrollToKeyboard = false;
            }
            var view = new Rect(0f, 0f, list.width - (content > list.height ? 14f : 0f), content);
            m_Scroll = GUI.BeginScrollView(list, m_Scroll, view);
            if (m_Rows.Count == 0)
                GUI.Label(new Rect(0f, 20f, view.width, 20f), "No statistic matches the search.", StatisticsEditorStyles.CenteredMuted);
            for (int i = 0; i < m_Rows.Count; i++)
            {
                Row row = m_Rows[i];
                if (row.y + row.height < m_Scroll.y || row.y > m_Scroll.y + list.height)
                    continue;
                var rect = new Rect(0f, row.y, view.width, row.height);
                if (row.definition == null)
                    DrawCategory(rect, row.category);
                else
                    DrawItem(rect, i, row.definition);
            }
            GUI.EndScrollView();

            var footer = new Rect(0f, window.height - kFooter, window.width, kFooter);
            EditorGUI.DrawRect(footer, StatisticsEditorStyles.PanelHeader);
            GUI.Label(footer, "Click to add  ·  Shift+Click adds and keeps the list open", StatisticsEditorStyles.CenteredMuted);

            if (Event.current.type == EventType.MouseMove)
                Repaint();
        }

        void DrawCategory(Rect rect, string category)
        {
            EditorGUI.DrawRect(rect, StatisticsEditorStyles.PanelHeader);
            GUI.Label(new Rect(rect.x + 10f, rect.y + 2f, rect.width - 20f, rect.height - 2f), category.ToUpperInvariant(), m_Category);
        }

        void DrawItem(Rect rect, int index, StatisticDefinition definition)
        {
            Event e = Event.current;
            bool hover = rect.Contains(e.mousePosition);
            if (e.type == EventType.Repaint)
            {
                if (index == m_Keyboard)
                    EditorGUI.DrawRect(rect, StatisticsEditorStyles.Selected);
                else if (hover)
                    EditorGUI.DrawRect(rect, StatisticsEditorStyles.Hover);
            }

            var dot = new Rect(rect.x + 12f, rect.y + 10f, 8f, 8f);
            EditorGUI.DrawRect(dot, definition.DefaultColor);
            int uses = m_Usage != null ? m_Usage(definition.Id) : 0;
            string unit = UnitLabel(definition.Unit);
            float chipWidth = m_Chip.CalcSize(new GUIContent(unit)).x + 10f;
            var chip = new Rect(rect.xMax - chipWidth - 10f, rect.y + 5f, chipWidth, 16f);
            if (e.type == EventType.Repaint)
                StatisticsEditorStyles.Outline(chip, StatisticsEditorStyles.Border);
            GUI.Label(chip, unit, m_Chip);
            float textX = dot.xMax + 10f;
            float nameRight = chip.x - 6f;
            if (uses > 0)
            {
                var added = new Rect(nameRight - 52f, rect.y + 5f, 50f, 16f);
                GUI.Label(added, uses > 1 ? $"✓ ×{uses}" : "✓ added", m_Chip);
                nameRight = added.x - 4f;
            }
            GUI.Label(new Rect(textX, rect.y + 3f, nameRight - textX, 18f), definition.Name, m_Name);
            GUI.Label(new Rect(textX, rect.y + 20f, rect.xMax - textX - 10f, 16f), new GUIContent(definition.Description, definition.Description), m_Description);

            if (e.type == EventType.MouseDown && e.button == 0 && hover)
            {
                m_Keyboard = index;
                Pick(definition, e.shift);
                e.Use();
            }
        }

        static string UnitLabel(StatisticUnit unit) => unit switch
        {
            StatisticUnit.Milliseconds => "ms",
            StatisticUnit.FramesPerSecond => "FPS",
            StatisticUnit.Bytes => "MB",
            StatisticUnit.Percent => "%",
            StatisticUnit.Text => "text",
            _ => "count"
        };

        void HandleKeyboard()
        {
            Event e = Event.current;
            if (e.type != EventType.KeyDown)
                return;
            switch (e.keyCode)
            {
                case KeyCode.DownArrow:
                    m_Keyboard = NextItem(m_Keyboard, 1);
                    m_ScrollToKeyboard = true;
                    e.Use();
                    break;
                case KeyCode.UpArrow:
                    m_Keyboard = NextItem(m_Keyboard, -1);
                    m_ScrollToKeyboard = true;
                    e.Use();
                    break;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    if (m_Keyboard >= 0 && m_Keyboard < m_Rows.Count && m_Rows[m_Keyboard].definition != null)
                        Pick(m_Rows[m_Keyboard].definition, e.shift);
                    e.Use();
                    break;
                case KeyCode.Escape:
                    Close();
                    e.Use();
                    break;
            }
        }

        void Pick(StatisticDefinition definition, bool keepOpen)
        {
            m_Pick?.Invoke(definition);
            if (keepOpen)
                Repaint();
            else
                Close();
        }
    }
}
