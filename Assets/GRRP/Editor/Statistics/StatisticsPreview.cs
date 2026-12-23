using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Interactive preview of a RenderStatistics layout. The overlay renders with the same code as in
    // Game and Scene views at the real screen resolution. Statistics are dragged between the nine
    // anchors and reordered within an anchor; a click selects, the context menu edits.
    sealed class StatisticsPreview : IDisposable
    {
        enum Target
        {
            GameView,
            SceneView,
            FullHD,
            QuadHD,
            UltraHD
        }

        static readonly GUIContent[] s_TargetNames =
        {
            new GUIContent("Game View"), new GUIContent("Scene View"),
            new GUIContent("1920×1080"), new GUIContent("2560×1440"), new GUIContent("3840×2160")
        };

        const string kTargetPreference = "GRRP.Statistics.PreviewTarget";
        const float kToolbar = 22f;
        const float kDragThreshold = 4f;
        static readonly int s_PreviewHash = "GRRPStatisticsPreview".GetHashCode();

        // Dark gray stand-in for the game image behind the statistics, in display (gamma) space.
        static readonly Color s_Background = new Color(0.15f, 0.155f, 0.165f, 1f);

        readonly StatisticsOverlay m_Overlay = new StatisticsOverlay();
        readonly StatisticsPreviewSource m_Source = new StatisticsPreviewSource();
        readonly List<int> m_AnchorRows = new List<int>();
        RenderTexture m_Texture;
        int m_RenderedHash;
        CommandBuffer m_Command;
        Target m_Target;

        int m_Pressed = -1;
        bool m_Dragging;
        Vector2 m_PressPosition;
        Vector2 m_GrabOffset;
        Vector2 m_Mouse;
        StatisticAnchor m_DropAnchor;
        int m_DropSlot;

        public StatisticsPreview()
        {
            m_Target = (Target)EditorPrefs.GetInt(kTargetPreference, (int)Target.GameView);
        }

        static Vector2 ScreenSize(Target target)
        {
            switch (target)
            {
                case Target.GameView:
                    Vector2 game = Handles.GetMainGameViewSize();
                    return game.x >= 16f && game.y >= 16f ? game : new Vector2(1920f, 1080f);
                case Target.SceneView:
                    Camera camera = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView.camera : null;
                    return camera != null && camera.pixelWidth >= 16 ? new Vector2(camera.pixelWidth, camera.pixelHeight) : new Vector2(1920f, 1080f);
                case Target.QuadHD:
                    return new Vector2(2560f, 1440f);
                case Target.UltraHD:
                    return new Vector2(3840f, 2160f);
                default:
                    return new Vector2(1920f, 1080f);
            }
        }

        // Draws the toolbar and the preview with the given height limit.
        public void Draw(SerializedObject serializedObject, RenderStatistics settings, StatisticsSelection selection, float maxHeight, Action openWindow)
        {
            Vector2 screen = ScreenSize(m_Target);
            DrawToolbar(screen, openWindow);

            float width = Mathf.Max(64f, EditorGUIUtility.currentViewWidth - 40f);
            float aspect = screen.x / screen.y;
            float height = Mathf.Min(maxHeight, width / aspect);
            Rect area = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            if (area.width <= 1f)
                return;
            float previewWidth = Mathf.Min(area.width, area.height * aspect);
            var preview = new Rect(area.x + Mathf.Floor((area.width - previewWidth) * 0.5f), area.y, previewWidth, previewWidth / aspect);

            Event e = Event.current;
            if (e.type == EventType.Repaint)
            {
                Render(settings, screen, preview.size);
                GUI.DrawTexture(preview, m_Texture, ScaleMode.StretchToFill, false);
                StatisticsEditorStyles.Outline(new Rect(preview.x - 1f, preview.y - 1f, preview.width + 2f, preview.height + 2f), StatisticsEditorStyles.Border);
            }
            HandleEvents(serializedObject, settings, selection, preview, screen);
            if (e.type == EventType.Repaint)
                DrawOverlays(serializedObject, selection, preview, screen);
        }

        void DrawToolbar(Vector2 screen, Action openWindow)
        {
            Rect bar = GUILayoutUtility.GetRect(0f, kToolbar, GUILayout.ExpandWidth(true));
            var popup = new Rect(bar.x, bar.y + 2f, 110f, 18f);
            EditorGUI.BeginChangeCheck();
            m_Target = (Target)EditorGUI.Popup(popup, (int)m_Target, s_TargetNames, EditorStyles.miniPullDown);
            if (EditorGUI.EndChangeCheck())
                EditorPrefs.SetInt(kTargetPreference, (int)m_Target);
            GUI.Label(new Rect(popup.xMax + 6f, bar.y + 2f, 90f, 18f), $"{screen.x:0} × {screen.y:0}", StatisticsEditorStyles.MutedLabel);

            float right = bar.xMax;
            if (openWindow != null)
            {
                var open = new Rect(right - 108f, bar.y + 2f, 108f, 18f);
                if (GUI.Button(open, "Open in Window", EditorStyles.miniButton))
                    openWindow();
                right = open.x - 6f;
            }
            GUI.Label(new Rect(right - 120f, bar.y + 2f, 120f, 18f),
                new GUIContent("Sample values", "The preview shows typical values. Real values appear in the Game and Scene views."),
                StatisticsEditorStyles.MutedRight);
        }

        // The layout is computed at the screen resolution and rendered at twice the pixel size of
        // the preview, which is plenty for a downscaled copy. The texture is rendered again only
        // when the layout or the sizes change, so an idle inspector costs nothing.
        void Render(RenderStatistics settings, Vector2 screen, Vector2 previewSize)
        {
            float pixels = 2f * EditorGUIUtility.pixelsPerPoint;
            int width = Mathf.Clamp(Mathf.RoundToInt(Mathf.Min(screen.x, previewSize.x * pixels)), 16, 4096);
            int height = Mathf.Clamp(Mathf.RoundToInt(Mathf.Min(screen.y, previewSize.y * pixels)), 16, 4096);
            if (m_Texture == null || m_Texture.width != width || m_Texture.height != height)
            {
                Release();
                m_Texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "GRRP Statistics Preview",
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                m_Texture.Create();
                m_RenderedHash = 0;
            }
            int hash = ContentHash(settings, screen);
            if (hash == m_RenderedHash && m_Texture.IsCreated())
                return;
            m_RenderedHash = hash;
            m_Command ??= new CommandBuffer { name = "GRRP Statistics Preview" };
            m_Command.Clear();
            m_Command.SetRenderTarget(m_Texture);
            // Clear colors are linear when the project is; the texture stores sRGB.
            bool linear = UnityEngine.QualitySettings.activeColorSpace == ColorSpace.Linear;
            m_Command.ClearRenderTarget(false, true, linear ? s_Background.linear : s_Background);
            m_Source.Begin(settings);
            var layoutSize = new Vector2Int(Mathf.RoundToInt(screen.x), Mathf.RoundToInt(screen.y));
            m_Overlay.Draw(m_Command, settings, m_Source, layoutSize, SystemInfo.graphicsUVStartsAtTop);
            Graphics.ExecuteCommandBuffer(m_Command);
        }

        static int ContentHash(RenderStatistics settings, Vector2 screen)
        {
            unchecked
            {
                int hash = screen.GetHashCode();
                hash = hash * 31 + settings.scale.value.GetHashCode();
                hash = hash * 31 + settings.backgroundOpacity.value.GetHashCode();
                hash = hash * 31 + settings.targetFrameRate.value.GetHashCode();
                hash = hash * 31 + settings.graphLength.value;
                hash = hash * 31 + (int)UnityEngine.QualitySettings.activeColorSpace;
                foreach (StatisticEntry entry in settings.Entries)
                {
                    if (entry == null)
                        continue;
                    hash = hash * 31 + (entry.id?.GetHashCode() ?? 0);
                    hash = hash * 31 + (int)entry.display;
                    hash = hash * 31 + (int)entry.anchor;
                    hash = hash * 31 + entry.color.GetHashCode();
                }
                return hash;
            }
        }

        static Rect ToGui(Rect rect, Rect preview, Vector2 screen)
        {
            float k = preview.width / screen.x;
            return new Rect(preview.x + rect.x * k, preview.y + rect.y * k, rect.width * k, rect.height * k);
        }

        static Vector2 ToScreen(Vector2 point, Rect preview, Vector2 screen)
        {
            float k = screen.x / preview.width;
            return (point - preview.position) * k;
        }

        static StatisticAnchor ZoneAt(Vector2 point, Vector2 screen)
        {
            int column = Mathf.Clamp(Mathf.FloorToInt(point.x / screen.x * 3f), 0, 2);
            int line = Mathf.Clamp(Mathf.FloorToInt(point.y / screen.y * 3f), 0, 2);
            return (StatisticAnchor)(line * 3 + column);
        }

        // Rows of the overlay layout that belong to anchor, in stacking order, without exclude.
        void RowsOf(SerializedProperty entries, StatisticAnchor anchor, int exclude)
        {
            m_AnchorRows.Clear();
            List<StatisticRow> rows = m_Overlay.Layout.rows;
            for (int i = 0; i < rows.Count; i++)
            {
                int entry = rows[i].entry;
                if (entry != exclude && entry < entries.arraySize && StatisticsEditing.GetAnchor(entries, entry) == anchor)
                    m_AnchorRows.Add(i);
            }
        }

        void HandleEvents(SerializedObject serializedObject, RenderStatistics settings, StatisticsSelection selection, Rect preview, Vector2 screen)
        {
            Event e = Event.current;
            int control = GUIUtility.GetControlID(s_PreviewHash, FocusType.Keyboard, preview);
            SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
            Vector2 point = ToScreen(e.mousePosition, preview, screen);
            switch (e.GetTypeForControl(control))
            {
                case EventType.MouseDown:
                    if (!preview.Contains(e.mousePosition))
                        break;
                    GUIUtility.keyboardControl = control;
                    int row = m_Overlay.Layout.RowAt(point);
                    if (e.button == 1)
                    {
                        ShowContextMenu(serializedObject, selection, row >= 0 ? m_Overlay.Layout.rows[row].entry : -1, e.mousePosition, ZoneAt(point, screen));
                        e.Use();
                        break;
                    }
                    if (e.button != 0)
                        break;
                    if (row < 0)
                    {
                        selection.entry = -1;
                        e.Use();
                        break;
                    }
                    StatisticRow pressed = m_Overlay.Layout.rows[row];
                    selection.entry = pressed.entry;
                    m_Pressed = pressed.entry;
                    m_PressPosition = e.mousePosition;
                    m_GrabOffset = point - pressed.rect.position;
                    m_Dragging = false;
                    GUIUtility.hotControl = control;
                    e.Use();
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != control)
                        break;
                    m_Mouse = e.mousePosition;
                    if (!m_Dragging && (e.mousePosition - m_PressPosition).magnitude > kDragThreshold)
                        m_Dragging = true;
                    if (m_Dragging)
                        UpdateDrop(entries, point, screen);
                    e.Use();
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl != control)
                        break;
                    GUIUtility.hotControl = 0;
                    if (m_Dragging && m_Pressed >= 0 && m_Pressed < entries.arraySize)
                    {
                        int from = m_Pressed;
                        StatisticAnchor anchor = m_DropAnchor;
                        int slot = m_DropSlot;
                        StatisticsEditing.Modify(serializedObject, p => selection.entry = StatisticsEditing.Move(p, from, anchor, slot));
                    }
                    m_Pressed = -1;
                    m_Dragging = false;
                    e.Use();
                    break;
                case EventType.KeyDown:
                    if (GUIUtility.hotControl == control && e.keyCode == KeyCode.Escape)
                    {
                        GUIUtility.hotControl = 0;
                        m_Pressed = -1;
                        m_Dragging = false;
                        e.Use();
                    }
                    else if (GUIUtility.keyboardControl == control && (e.keyCode == KeyCode.Delete || e.keyCode == KeyCode.Backspace) &&
                             selection.entry >= 0 && selection.entry < entries.arraySize)
                    {
                        int index = selection.entry;
                        selection.entry = -1;
                        StatisticsEditing.Modify(serializedObject, p => StatisticsEditing.Remove(p, index));
                        e.Use();
                    }
                    break;
            }
        }

        void UpdateDrop(SerializedProperty entries, Vector2 point, Vector2 screen)
        {
            m_DropAnchor = ZoneAt(point, screen);
            RowsOf(entries, m_DropAnchor, m_Pressed);
            m_DropSlot = 0;
            foreach (int row in m_AnchorRows)
                if (m_Overlay.Layout.rows[row].rect.center.y < point.y)
                    m_DropSlot++;
        }

        void ShowContextMenu(SerializedObject serializedObject, StatisticsSelection selection, int entry, Vector2 mouse, StatisticAnchor zone)
        {
            var menu = new GenericMenu();
            if (entry >= 0)
            {
                selection.entry = entry;
                SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
                StatisticDefinition definition = StatisticRegistry.Find(StatisticsEditing.GetId(entries, entry));
                StatisticDisplay current = StatisticsEditing.GetDisplay(entries, entry);
                StatisticAnchor anchor = StatisticsEditing.GetAnchor(entries, entry);
                for (int d = 0; d < 3; d++)
                {
                    var display = (StatisticDisplay)d;
                    var label = new GUIContent("Display/" + display);
                    if (definition != null && definition.Supports(display))
                        menu.AddItem(label, definition.Resolve(current) == display, () =>
                            StatisticsEditing.ModifyDeferred(serializedObject, p => StatisticsEditing.SetDisplay(p, entry, display)));
                    else
                        menu.AddDisabledItem(label);
                }
                for (int a = 0; a < 9; a++)
                {
                    var target = (StatisticAnchor)a;
                    menu.AddItem(new GUIContent("Position/" + StatisticsEditing.AnchorNames[a]), target == anchor, () =>
                        StatisticsEditing.ModifyDeferred(serializedObject, p => selection.entry = StatisticsEditing.Move(p, entry, target, int.MaxValue)));
                }
                menu.AddSeparator(string.Empty);
                menu.AddItem(new GUIContent("Remove"), false, () =>
                {
                    selection.entry = -1;
                    StatisticsEditing.ModifyDeferred(serializedObject, p => StatisticsEditing.Remove(p, entry));
                });
            }
            else
            {
                Rect activator = GUIUtility.GUIToScreenRect(new Rect(mouse, Vector2.one));
                menu.AddItem(new GUIContent("Add Statistic Here…"), false, () =>
                {
                    StatisticPickerWindow.Show(activator,
                        id => StatisticsEditing.CountOf(StatisticsEditing.Entries(serializedObject), id),
                        definition => StatisticsEditing.ModifyDeferred(serializedObject, p => selection.entry = StatisticsEditing.Insert(p, definition, zone)));
                });
            }
            menu.ShowAsContext();
        }

        void DrawOverlays(SerializedObject serializedObject, StatisticsSelection selection, Rect preview, Vector2 screen)
        {
            StatisticsScreenLayout layout = m_Overlay.Layout;
            Vector2 mouse = Event.current.mousePosition;
            Color accent = StatisticsEditorStyles.Accent;

            if (m_Dragging)
            {
                DrawZones(preview, accent);
                foreach (StatisticRow row in layout.rows)
                    if (row.entry == m_Pressed)
                        EditorGUI.DrawRect(ToGui(row.rect, preview, screen), new Color(0f, 0f, 0f, 0.55f));
                DrawDropIndicator(serializedObject, preview, screen, accent);
                DrawGhost(preview, screen, accent);
                return;
            }

            if (preview.Contains(mouse) && GUIUtility.hotControl == 0)
            {
                int hover = layout.RowAt(ToScreen(mouse, preview, screen));
                if (hover >= 0 && layout.rows[hover].entry != selection.entry)
                    StatisticsEditorStyles.Outline(Expand(ToGui(layout.rows[hover].rect, preview, screen), 2f), new Color(1f, 1f, 1f, 0.45f));
                if (hover >= 0)
                    EditorGUIUtility.AddCursorRect(preview, MouseCursor.Pan);
            }
            foreach (StatisticRow row in layout.rows)
                if (row.entry == selection.entry)
                    StatisticsEditorStyles.Outline(Expand(ToGui(row.rect, preview, screen), 2f), accent, 2f);

            if (layout.rows.Count == 0)
                GUI.Label(preview, "Add statistics with + to see them here.", StatisticsEditorStyles.OnPreview);
        }

        void DrawZones(Rect preview, Color accent)
        {
            Color line = new Color(1f, 1f, 1f, 0.18f);
            for (int i = 1; i < 3; i++)
            {
                EditorGUI.DrawRect(new Rect(preview.x + preview.width * i / 3f, preview.y, 1f, preview.height), line);
                EditorGUI.DrawRect(new Rect(preview.x, preview.y + preview.height * i / 3f, preview.width, 1f), line);
            }
            int zone = (int)m_DropAnchor;
            var cell = new Rect(preview.x + preview.width * (zone % 3) / 3f, preview.y + preview.height * (zone / 3) / 3f, preview.width / 3f, preview.height / 3f);
            Color fill = accent;
            fill.a = 0.14f;
            EditorGUI.DrawRect(cell, fill);
        }

        void DrawDropIndicator(SerializedObject serializedObject, Rect preview, Vector2 screen, Color accent)
        {
            StatisticsScreenLayout layout = m_Overlay.Layout;
            SerializedProperty entries = StatisticsEditing.Entries(serializedObject);
            RowsOf(entries, m_DropAnchor, m_Pressed);
            StatisticRow dragged = default;
            foreach (StatisticRow row in layout.rows)
                if (row.entry == m_Pressed)
                    dragged = row;

            Rect target;
            if (m_AnchorRows.Count == 0)
            {
                // The anchor is empty: show where the new panel will appear.
                float padding = layout.metrics.padding;
                target = layout.PlacePanel(m_DropAnchor, dragged.rect.width + 2f * padding, dragged.rect.height + 2f * padding);
                Rect gui = ToGui(target, preview, screen);
                Color fill = accent;
                fill.a = 0.25f;
                EditorGUI.DrawRect(gui, fill);
                StatisticsEditorStyles.Outline(gui, accent, 2f);
                return;
            }
            float gap = layout.metrics.rowGap * 0.5f;
            Rect first = layout.rows[m_AnchorRows[0]].rect;
            float y = m_DropSlot < m_AnchorRows.Count
                ? layout.rows[m_AnchorRows[m_DropSlot]].rect.y - gap
                : layout.rows[m_AnchorRows[m_AnchorRows.Count - 1]].rect.yMax + gap;
            target = new Rect(first.x, y, Mathf.Max(first.width, dragged.rect.width), 0f);
            Rect line = ToGui(target, preview, screen);
            EditorGUI.DrawRect(new Rect(line.x - 2f, line.y - 1.5f, line.width + 4f, 3f), accent);
        }

        void DrawGhost(Rect preview, Vector2 screen, Color accent)
        {
            foreach (StatisticRow row in m_Overlay.Layout.rows)
            {
                if (row.entry != m_Pressed)
                    continue;
                Rect gui = ToGui(row.rect, preview, screen);
                float k = preview.width / screen.x;
                gui.position = m_Mouse - m_GrabOffset * k;
                Color fill = accent;
                fill.a = 0.3f;
                EditorGUI.DrawRect(gui, fill);
                StatisticsEditorStyles.Outline(gui, accent, 1f);
                var label = new Rect(gui.x, gui.yMax + 2f, Mathf.Max(gui.width, 120f), 16f);
                GUI.Label(label, row.label, StatisticsEditorStyles.GhostLabel);
            }
        }

        static Rect Expand(Rect rect, float amount) => new Rect(rect.x - amount, rect.y - amount, rect.width + 2f * amount, rect.height + 2f * amount);

        void Release()
        {
            if (m_Texture == null)
                return;
            m_Texture.Release();
            UnityEngine.Object.DestroyImmediate(m_Texture);
            m_Texture = null;
        }

        public void Dispose()
        {
            Release();
            m_Command?.Release();
            m_Command = null;
            m_Overlay.Dispose();
        }
    }
}
