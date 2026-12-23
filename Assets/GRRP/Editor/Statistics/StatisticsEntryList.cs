using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    // Inspector list of the statistics of a RenderStatistics layout. One row per statistic, grouped
    // by screen anchor in stacking order; rows reorder by dragging their handle, also across anchors.
    sealed class StatisticsEntryList
    {
        const float kHeader = 26f;
        const float kSection = 20f;
        const float kRow = 24f;
        const float kEmpty = 70f;
        const float kMaxBody = 320f;
        const float kHandle = 14f;
        const float kSwatch = 22f;
        const float kDisplay = 70f;
        const float kAnchor = 20f;
        const float kRemove = 20f;
        const float kGap = 4f;

        enum ItemKind { Section, Row }

        struct Item
        {
            public ItemKind kind;
            public StatisticAnchor anchor;
            public int entry;
            public int slot;
            public Rect rect;
        }

        // Icons load on first draw: icon contents may not be created while editors are constructed.
        static GUIContent s_Plus, s_Menu, s_Remove;
        static GUIContent Plus => s_Plus ??= EditorGUIUtility.TrIconContent("Toolbar Plus", "Add a statistic");
        static GUIContent Menu => s_Menu ??= EditorGUIUtility.TrIconContent("_Menu", "More");
        static GUIContent RemoveIcon => s_Remove ??= EditorGUIUtility.TrIconContent("Toolbar Minus", "Remove");
        static readonly int s_DragHash = "GRRPStatisticsListDrag".GetHashCode();

        readonly List<Item> m_Items = new List<Item>();
        readonly List<int> m_Members = new List<int>();
        Vector2 m_Scroll;
        int m_DragEntry = -1;
        bool m_Dragging;
        Vector2 m_DragStart;
        StatisticAnchor m_DropAnchor;
        int m_DropSlot = -1;
        float m_DropLine;

        public void Draw(SerializedObject serializedObject, StatisticsSelection selection)
        {
            SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
            Rect header = GUILayoutUtility.GetRect(0f, kHeader, GUILayout.ExpandWidth(true));
            DrawHeader(header, serializedObject, entries, selection);

            BuildItems(entries);
            float content = 0f;
            foreach (Item item in m_Items)
                content += item.kind == ItemKind.Section ? kSection : kRow;
            content += m_Items.Count > 0 ? 4f : 0f;
            float bodyHeight = m_Items.Count == 0 ? kEmpty : Mathf.Min(content, kMaxBody);
            Rect body = GUILayoutUtility.GetRect(0f, bodyHeight, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(body, StatisticsEditorStyles.Panel);
            StatisticsEditorStyles.Outline(new Rect(header.x, header.y, header.width, header.height + body.height), StatisticsEditorStyles.Border);

            if (m_Items.Count == 0)
            {
                DrawEmpty(body, serializedObject);
                return;
            }

            bool scrolls = content > bodyHeight;
            var view = new Rect(0f, 0f, body.width - (scrolls ? 14f : 2f), content);
            m_Scroll = GUI.BeginScrollView(new Rect(body.x + 1f, body.y, body.width - 1f, body.height), m_Scroll, view, false, scrolls);
            float y = 2f;
            for (int i = 0; i < m_Items.Count; i++)
            {
                Item item = m_Items[i];
                float height = item.kind == ItemKind.Section ? kSection : kRow;
                item.rect = new Rect(0f, y, view.width, height);
                m_Items[i] = item;
                y += height;
            }
            HandleDrag(serializedObject, entries, selection);
            foreach (Item item in m_Items)
            {
                if (item.kind == ItemKind.Section)
                    DrawSection(item, entries);
                else
                    DrawRow(item, serializedObject, entries, selection);
            }
            if (m_Dragging && m_DropSlot >= 0)
                EditorGUI.DrawRect(new Rect(4f, m_DropLine - 1f, view.width - 8f, 2f), StatisticsEditorStyles.Accent);
            GUI.EndScrollView();
        }

        void BuildItems(SerializedProperty entries)
        {
            m_Items.Clear();
            for (int anchor = 0; anchor < 9; anchor++)
            {
                StatisticsEditing.Members(entries, (StatisticAnchor)anchor, m_Members);
                if (m_Members.Count == 0)
                    continue;
                m_Items.Add(new Item { kind = ItemKind.Section, anchor = (StatisticAnchor)anchor, entry = -1 });
                for (int slot = 0; slot < m_Members.Count; slot++)
                    m_Items.Add(new Item { kind = ItemKind.Row, anchor = (StatisticAnchor)anchor, entry = m_Members[slot], slot = slot });
            }
        }

        void DrawHeader(Rect rect, SerializedObject serializedObject, SerializedProperty entries, StatisticsSelection selection)
        {
            EditorGUI.DrawRect(rect, StatisticsEditorStyles.PanelHeader);
            var title = new Rect(rect.x + 8f, rect.y, rect.width - 80f, rect.height);
            GUI.Label(title, $"Statistics  <color=#888888>{entries.arraySize}</color>", StatisticsEditorStyles.ListTitle);

            var menu = new Rect(rect.xMax - 26f, rect.y + 3f, 22f, rect.height - 6f);
            var plus = new Rect(menu.x - 26f, menu.y, 24f, menu.height);
            if (GUI.Button(plus, Plus, EditorStyles.iconButton))
                OpenPicker(plus, serializedObject, selection);
            if (GUI.Button(menu, Menu, EditorStyles.iconButton))
            {
                var context = new GenericMenu();
                context.AddItem(new GUIContent("Add Essentials"), false, () => StatisticsEditing.ModifyDeferred(serializedObject, StatisticsEditing.AddEssentials));
                if (entries.arraySize > 0)
                    context.AddItem(new GUIContent("Remove All"), false, () =>
                    {
                        selection.entry = -1;
                        StatisticsEditing.ModifyDeferred(serializedObject, e => e.ClearArray());
                    });
                else
                    context.AddDisabledItem(new GUIContent("Remove All"));
                context.DropDown(menu);
            }
        }

        public static void OpenPicker(Rect activator, SerializedObject serializedObject, StatisticsSelection selection)
        {
            SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
            bool hasSelection = selection.entry >= 0 && selection.entry < entries.arraySize;
            StatisticAnchor anchor = hasSelection ? StatisticsEditing.GetAnchor(entries, selection.entry) : StatisticAnchor.TopLeft;
            StatisticPickerWindow.Show(GUIUtility.GUIToScreenRect(activator),
                id => StatisticsEditing.CountOf(StatisticsEditing.Entries(serializedObject), id),
                definition =>
                {
                    StatisticsEditing.ModifyDeferred(serializedObject, e =>
                    {
                        bool after = selection.entry >= 0 && selection.entry < e.arraySize;
                        selection.entry = StatisticsEditing.Insert(e, definition, anchor, after ? selection.entry + 1 : -1);
                    });
                });
        }

        static void DrawEmpty(Rect rect, SerializedObject serializedObject)
        {
            var message = new Rect(rect.x + 8f, rect.y + 6f, rect.width - 16f, 30f);
            GUI.Label(message, "No statistics yet. Add them with + or start from the essentials.", StatisticsEditorStyles.CenteredMuted);
            var button = new Rect(rect.center.x - 70f, message.yMax + 4f, 140f, 20f);
            if (GUI.Button(button, "Add Essentials"))
                StatisticsEditing.Modify(serializedObject, StatisticsEditing.AddEssentials);
        }

        static void DrawSection(Item item, SerializedProperty entries)
        {
            Rect rect = item.rect;
            StatisticsEditorStyles.AnchorIcon(new Rect(rect.x + 6f, rect.y + 4f, 12f, 12f), item.anchor, StatisticsEditorStyles.Muted);
            GUI.Label(new Rect(rect.x + 24f, rect.y + 1f, rect.width - 24f, rect.height), StatisticsEditing.AnchorNames[(int)item.anchor].ToUpperInvariant(), StatisticsEditorStyles.SectionLabel);
        }

        void DrawRow(Item item, SerializedObject serializedObject, SerializedProperty entries, StatisticsSelection selection)
        {
            Rect rect = item.rect;
            int index = item.entry;
            Event e = Event.current;
            bool selected = selection.entry == index;
            bool dragged = m_Dragging && m_DragEntry == index;
            if (e.type == EventType.Repaint)
            {
                if (selected)
                    EditorGUI.DrawRect(rect, StatisticsEditorStyles.Selected);
                else if (rect.Contains(e.mousePosition))
                    EditorGUI.DrawRect(rect, StatisticsEditorStyles.Hover);
            }

            string id = StatisticsEditing.GetId(entries, index);
            StatisticDefinition definition = StatisticRegistry.Find(id);
            using (new EditorGUI.DisabledScope(dragged))
            {
                float x = rect.x + 4f;
                float middle = rect.y + rect.height * 0.5f;
                var handle = new Rect(x, rect.y, kHandle, rect.height);
                DrawGrip(handle);
                EditorGUIUtility.AddCursorRect(handle, MouseCursor.Pan);
                x += kHandle + kGap;

                var swatch = new Rect(x, middle - 7f, kSwatch, 14f);
                EditorGUI.BeginChangeCheck();
                Color color = EditorGUI.ColorField(swatch, GUIContent.none, StatisticsEditing.GetColor(entries, index), false, false, false);
                if (EditorGUI.EndChangeCheck())
                    StatisticsEditing.Modify(serializedObject, p => StatisticsEditing.SetColor(p, index, color));
                x += kSwatch + kGap + 2f;

                float right = rect.xMax - 4f;
                var remove = new Rect(right - kRemove, middle - 9f, kRemove, 18f);
                var anchorRect = new Rect(remove.x - kGap - kAnchor, middle - 9f, kAnchor, 18f);
                var display = new Rect(anchorRect.x - kGap - kDisplay, middle - 9f, kDisplay, 18f);
                var name = new Rect(x, rect.y, display.x - kGap - x, rect.height);

                var label = definition != null
                    ? new GUIContent(definition.Name, definition.Description)
                    : new GUIContent(StatisticsScreenLayout.MissingLabel(id), "This statistic is not registered.");
                Color previous = GUI.contentColor;
                if (definition == null)
                    GUI.contentColor = StatisticsEditorStyles.Missing;
                GUI.Label(name, label, StatisticsEditorStyles.RowLabel);
                GUI.contentColor = previous;

                DrawDisplayPopup(display, serializedObject, entries, index, definition);

                StatisticAnchor anchor = StatisticsEditing.GetAnchor(entries, index);
                if (GUI.Button(anchorRect, new GUIContent(string.Empty, "Screen position: " + StatisticsEditing.AnchorNames[(int)anchor]), EditorStyles.iconButton))
                    ShowAnchorMenu(anchorRect, serializedObject, index, anchor, selection);
                StatisticsEditorStyles.AnchorIcon(new Rect(anchorRect.x + 3f, anchorRect.y + 3f, 13f, 13f), anchor, StatisticsEditorStyles.Accent);

                if (GUI.Button(remove, RemoveIcon, EditorStyles.iconButton))
                {
                    if (selection.entry == index)
                        selection.entry = -1;
                    else if (selection.entry > index)
                        selection.entry--;
                    StatisticsEditing.Modify(serializedObject, p => StatisticsEditing.Remove(p, index));
                    GUIUtility.ExitGUI();
                }
            }

            if (e.type == EventType.MouseDown && e.button == 0 && rect.Contains(e.mousePosition))
            {
                selection.entry = index;
                e.Use();
            }
        }

        static void DrawDisplayPopup(Rect rect, SerializedObject serializedObject, SerializedProperty entries, int index, StatisticDefinition definition)
        {
            if (definition == null)
                return;
            var options = new List<StatisticDisplay>(3);
            for (int d = 0; d < 3; d++)
                if (definition.Supports((StatisticDisplay)d))
                    options.Add((StatisticDisplay)d);
            StatisticDisplay current = definition.Resolve(StatisticsEditing.GetDisplay(entries, index));
            var names = new GUIContent[options.Count];
            int selected = 0;
            for (int i = 0; i < options.Count; i++)
            {
                names[i] = new GUIContent(options[i].ToString());
                if (options[i] == current)
                    selected = i;
            }
            using (new EditorGUI.DisabledScope(options.Count < 2))
            {
                EditorGUI.BeginChangeCheck();
                int chosen = EditorGUI.Popup(rect, selected, names, EditorStyles.miniPullDown);
                if (EditorGUI.EndChangeCheck())
                    StatisticsEditing.Modify(serializedObject, p => StatisticsEditing.SetDisplay(p, index, options[chosen]));
            }
        }

        static void ShowAnchorMenu(Rect rect, SerializedObject serializedObject, int index, StatisticAnchor current, StatisticsSelection selection)
        {
            var menu = new GenericMenu();
            for (int a = 0; a < 9; a++)
            {
                var anchor = (StatisticAnchor)a;
                menu.AddItem(new GUIContent(StatisticsEditing.AnchorNames[a]), anchor == current, () =>
                    StatisticsEditing.ModifyDeferred(serializedObject, p => selection.entry = StatisticsEditing.Move(p, index, anchor, int.MaxValue)));
            }
            menu.DropDown(rect);
        }

        static void DrawGrip(Rect rect)
        {
            if (Event.current.type != EventType.Repaint)
                return;
            Color color = StatisticsEditorStyles.Muted;
            color.a = 0.8f;
            float y = Mathf.Round(rect.center.y) - 4f;
            for (int i = 0; i < 3; i++)
                EditorGUI.DrawRect(new Rect(rect.x + 2f, y + i * 3f + 1f, rect.width - 4f, 1f), color);
        }

        void HandleDrag(SerializedObject serializedObject, SerializedProperty entries, StatisticsSelection selection)
        {
            Event e = Event.current;
            int control = GUIUtility.GetControlID(s_DragHash, FocusType.Passive);
            switch (e.GetTypeForControl(control))
            {
                case EventType.MouseDown:
                    if (e.button != 0)
                        break;
                    foreach (Item item in m_Items)
                    {
                        if (item.kind != ItemKind.Row)
                            continue;
                        var handle = new Rect(item.rect.x, item.rect.y, kHandle + 6f, item.rect.height);
                        if (!handle.Contains(e.mousePosition))
                            continue;
                        GUIUtility.hotControl = control;
                        m_DragEntry = item.entry;
                        m_DragStart = e.mousePosition;
                        m_Dragging = false;
                        selection.entry = item.entry;
                        e.Use();
                        break;
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != control)
                        break;
                    if (!m_Dragging && (e.mousePosition - m_DragStart).sqrMagnitude > 16f)
                        m_Dragging = true;
                    if (m_Dragging)
                        UpdateDrop(e.mousePosition.y);
                    e.Use();
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl != control)
                        break;
                    GUIUtility.hotControl = 0;
                    if (m_Dragging && m_DropSlot >= 0 && m_DragEntry >= 0 && m_DragEntry < entries.arraySize)
                    {
                        int from = m_DragEntry;
                        StatisticAnchor anchor = m_DropAnchor;
                        int slot = m_DropSlot;
                        StatisticsEditing.Modify(serializedObject, p => selection.entry = StatisticsEditing.Move(p, from, anchor, slot));
                    }
                    m_Dragging = false;
                    m_DragEntry = -1;
                    m_DropSlot = -1;
                    e.Use();
                    break;
                case EventType.KeyDown:
                    if (GUIUtility.hotControl == control && e.keyCode == KeyCode.Escape)
                    {
                        GUIUtility.hotControl = 0;
                        m_Dragging = false;
                        m_DragEntry = -1;
                        m_DropSlot = -1;
                        e.Use();
                    }
                    break;
            }
        }

        // Insertion point for a drag at height y: before the first row below y, or at the end of
        // the section that ends above y.
        void UpdateDrop(float y)
        {
            m_DropSlot = -1;
            Item last = default;
            bool hasLast = false;
            int slotInSection = 0;
            StatisticAnchor section = StatisticAnchor.TopLeft;
            foreach (Item item in m_Items)
            {
                if (item.kind == ItemKind.Section)
                {
                    if (hasLast && y < item.rect.y + item.rect.height * 0.5f)
                        break;
                    section = item.anchor;
                    slotInSection = 0;
                    if (y < item.rect.yMax)
                    {
                        SetDrop(item.anchor, 0, item.rect.yMax);
                        return;
                    }
                    continue;
                }
                if (item.entry == m_DragEntry)
                    continue;
                if (y < item.rect.center.y)
                {
                    SetDrop(section, slotInSection, item.rect.y);
                    return;
                }
                slotInSection++;
                last = item;
                hasLast = true;
            }
            if (hasLast)
                SetDrop(section, slotInSection, last.rect.yMax);
            else
                SetDrop(section, 0, y);
        }

        void SetDrop(StatisticAnchor anchor, int slot, float line)
        {
            m_DropAnchor = anchor;
            m_DropSlot = slot;
            m_DropLine = line;
        }
    }

    // Statistic selected in the inspector list and the layout preview.
    sealed class StatisticsSelection
    {
        public int entry = -1;
    }
}
