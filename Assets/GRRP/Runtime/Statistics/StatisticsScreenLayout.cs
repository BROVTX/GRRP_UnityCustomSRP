using System.Collections.Generic;
using UnityEngine;

namespace GRRP
{
    // Font used by the statistics overlay. Characters must be requested for the frame before any
    // glyph is read, because requesting may rebuild the font texture.
    sealed class StatisticsFont
    {
        public Font Font { get; }

        public StatisticsFont()
        {
            Font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        }

        public Texture Texture => Font.material.mainTexture;

        public void Request(string text, int size)
        {
            if (!string.IsNullOrEmpty(text))
                Font.RequestCharactersInTexture(text, size, FontStyle.Normal);
        }

        public float Measure(string text, int size)
        {
            float width = 0f;
            if (string.IsNullOrEmpty(text))
                return width;
            foreach (char c in text)
                if (Font.GetCharacterInfo(c, out CharacterInfo info, size, FontStyle.Normal))
                    width += info.advance;
            return width;
        }

        // Height of capital letters, used to center text vertically on its line.
        public float CapHeight(int size)
        {
            return Font.GetCharacterInfo('H', out CharacterInfo info, size, FontStyle.Normal) ? info.maxY : size * 0.72f;
        }
    }

    // Pixel sizes of the overlay at a given scale.
    readonly struct StatisticsMetrics
    {
        public readonly float scale;
        public readonly int fontSize;
        public readonly float line;
        public readonly float padding;
        public readonly float rowGap;
        public readonly float columnGap;
        public readonly float graphHeight;
        public readonly float barHeight;
        public readonly float visualGap;
        public readonly float visualWidth;
        public readonly float margin;

        public StatisticsMetrics(float scale)
        {
            this.scale = scale;
            fontSize = Mathf.Max(6, Mathf.RoundToInt(12f * scale));
            line = Mathf.Round(fontSize * 1.45f);
            padding = Mathf.Round(7f * scale);
            rowGap = Mathf.Round(4f * scale);
            columnGap = Mathf.Round(16f * scale);
            graphHeight = Mathf.Round(34f * scale);
            barHeight = Mathf.Max(2f, Mathf.Round(5f * scale));
            visualGap = Mathf.Max(1f, Mathf.Round(3f * scale));
            visualWidth = Mathf.Round(190f * scale);
            margin = Mathf.Round(10f * scale);
        }
    }

    // One statistic on screen. Rects are in pixels with the origin at the top left.
    struct StatisticRow
    {
        public int entry;
        public StatisticDefinition definition;
        public StatisticDisplay display;
        public Color color;
        public Rect rect;
        public string label;
        public string value;
        public float labelWidth;
    }

    struct StatisticPanel
    {
        public StatisticAnchor anchor;
        public Rect rect;
        public int firstRow;
        public int rowCount;
    }

    // Places the entries of RenderStatistics on a screen: one panel per anchor, rows stacked in
    // entry order. Shared by the overlay and the editor preview so both agree on every rect.
    sealed class StatisticsScreenLayout
    {
        public readonly List<StatisticRow> rows = new List<StatisticRow>();
        public readonly List<StatisticPanel> panels = new List<StatisticPanel>();
        public StatisticsMetrics metrics;
        public Vector2 screen;

        readonly List<int>[] m_ByAnchor = new List<int>[9];

        public StatisticsScreenLayout()
        {
            for (int i = 0; i < m_ByAnchor.Length; i++)
                m_ByAnchor[i] = new List<int>();
        }

        public static string MissingLabel(string id) => "Missing: " + id;

        public void Build(RenderStatistics settings, IStatisticSource source, StatisticsFont font, Vector2 screenSize)
        {
            rows.Clear();
            panels.Clear();
            screen = screenSize;
            metrics = new StatisticsMetrics(settings.scale.value);
            IReadOnlyList<StatisticEntry> entries = settings.Entries;
            foreach (var list in m_ByAnchor)
                list.Clear();
            for (int i = 0; i < entries.Count; i++)
                if (entries[i] != null)
                    m_ByAnchor[(int)entries[i].anchor].Add(i);

            int size = metrics.fontSize;
            // Request every string of the frame before measuring.
            for (int i = 0; i < entries.Count; i++)
            {
                StatisticEntry entry = entries[i];
                if (entry == null)
                    continue;
                StatisticDefinition definition = StatisticRegistry.Find(entry.id);
                if (definition == null)
                {
                    font.Request(MissingLabel(entry.id), size);
                    continue;
                }
                StatisticReading reading = source.Read(definition);
                font.Request(definition.Name, size);
                font.Request(reading.text, size);
                font.Request(definition.FormatTemplate(reading.maximum), size);
            }

            for (int anchor = 0; anchor < m_ByAnchor.Length; anchor++)
            {
                List<int> indices = m_ByAnchor[anchor];
                if (indices.Count == 0)
                    continue;
                int first = rows.Count;
                float contentWidth = 0f;
                float height = 0f;
                foreach (int index in indices)
                {
                    StatisticRow row = MeasureRow(entries[index], index, source, font);
                    contentWidth = Mathf.Max(contentWidth, row.rect.width);
                    height += row.rect.height;
                    rows.Add(row);
                }
                height += metrics.rowGap * (indices.Count - 1);

                float width = contentWidth + 2f * metrics.padding;
                float panelHeight = height + 2f * metrics.padding;
                Rect panel = PlacePanel((StatisticAnchor)anchor, width, panelHeight);
                float y = panel.y + metrics.padding;
                for (int r = first; r < rows.Count; r++)
                {
                    StatisticRow row = rows[r];
                    row.rect = new Rect(panel.x + metrics.padding, y, contentWidth, row.rect.height);
                    y += row.rect.height + metrics.rowGap;
                    rows[r] = row;
                }
                panels.Add(new StatisticPanel { anchor = (StatisticAnchor)anchor, rect = panel, firstRow = first, rowCount = rows.Count - first });
            }
        }

        StatisticRow MeasureRow(StatisticEntry entry, int index, IStatisticSource source, StatisticsFont font)
        {
            int size = metrics.fontSize;
            var row = new StatisticRow { entry = index, color = entry.color };
            StatisticDefinition definition = StatisticRegistry.Find(entry.id);
            row.definition = definition;
            if (definition == null)
            {
                row.label = MissingLabel(entry.id);
                row.value = string.Empty;
                row.display = StatisticDisplay.Value;
                row.labelWidth = font.Measure(row.label, size);
                row.rect = new Rect(0f, 0f, row.labelWidth, metrics.line);
                return row;
            }

            StatisticReading reading = source.Read(definition);
            row.display = definition.Resolve(entry.display);
            row.label = definition.Name;
            row.value = reading.text;
            row.labelWidth = font.Measure(row.label, size);
            float valueWidth = definition.IsText ? font.Measure(reading.text, size)
                : Mathf.Max(font.Measure(reading.text, size), font.Measure(definition.FormatTemplate(reading.maximum), size));
            float width = row.labelWidth + metrics.columnGap + valueWidth;
            float height = metrics.line;
            switch (row.display)
            {
                case StatisticDisplay.Graph:
                    width = Mathf.Max(width, metrics.visualWidth);
                    height += metrics.visualGap + metrics.graphHeight;
                    break;
                case StatisticDisplay.Bar:
                    width = Mathf.Max(width, metrics.visualWidth);
                    height += metrics.visualGap + metrics.barHeight;
                    break;
            }
            row.rect = new Rect(0f, 0f, Mathf.Ceil(width), height);
            return row;
        }

        // Screen rect of a panel of the given size at anchor.
        public Rect PlacePanel(StatisticAnchor anchor, float width, float height)
        {
            int column = (int)anchor % 3;
            int line = (int)anchor / 3;
            float m = metrics.margin;
            float x = column == 0 ? m : column == 1 ? (screen.x - width) * 0.5f : screen.x - m - width;
            float y = line == 0 ? m : line == 1 ? (screen.y - height) * 0.5f : screen.y - m - height;
            return new Rect(Mathf.Round(x), Mathf.Round(y), width, height);
        }

        // Row under a screen point, or -1.
        public int RowAt(Vector2 point)
        {
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].rect.Contains(point))
                    return i;
            return -1;
        }

        public bool TryGetPanel(StatisticAnchor anchor, out StatisticPanel panel)
        {
            foreach (StatisticPanel candidate in panels)
                if (candidate.anchor == anchor)
                {
                    panel = candidate;
                    return true;
                }
            panel = default;
            return false;
        }
    }
}
