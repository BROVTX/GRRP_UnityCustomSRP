using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Draws RenderStatistics into a render target: panels, text, graphs and bars as one mesh in
    // pixel coordinates. One instance per target, because the mesh is rebuilt every frame.
    sealed class StatisticsOverlay : IDisposable
    {
        static readonly int s_MainTex = Shader.PropertyToID("_MainTex");
        static readonly int s_Target = Shader.PropertyToID("_StatisticsTarget");

        static readonly Color s_PanelColor = new Color(0.05f, 0.055f, 0.065f, 1f);
        static readonly Color s_LabelColor = new Color(0.82f, 0.84f, 0.88f, 1f);
        static readonly Color s_MissingColor = new Color(1f, 0.45f, 0.4f, 1f);
        static readonly Color s_TrackColor = new Color(1f, 1f, 1f, 0.12f);
        static readonly Color s_GraphBackground = new Color(1f, 1f, 1f, 0.05f);
        static readonly Color s_BudgetColor = new Color(1f, 1f, 1f, 0.35f);

        readonly StatisticsFont m_Font = new StatisticsFont();
        readonly StatisticsScreenLayout m_Layout = new StatisticsScreenLayout();
        readonly List<Vector3> m_Positions = new List<Vector3>();
        readonly List<Vector3> m_UVs = new List<Vector3>();
        readonly List<Color> m_Colors = new List<Color>();
        readonly List<int> m_Indices = new List<int>();
        readonly float[] m_History = new float[StatisticsCollector.MaxHistory];
        readonly MaterialPropertyBlock m_Properties = new MaterialPropertyBlock();
        Mesh m_Mesh;
        Material m_Material;
        bool m_Linear;

        // Layout of the last Build, in target pixels.
        public StatisticsScreenLayout Layout => m_Layout;

        public bool Supported
        {
            get
            {
                if (m_Material == null && GRRPResources.StatisticsOverlay != null)
                    m_Material = CoreUtils.CreateEngineMaterial(GRRPResources.StatisticsOverlay);
                return m_Material != null && m_Font.Font != null;
            }
        }

        // Records the overlay into cmd. The layout is computed for a screen of size pixels and
        // fills the bound viewport, so a smaller viewport shows a scaled-down copy. flip writes rows
        // bottom up, for render textures on APIs whose texture origin is at the top.
        public void Draw(CommandBuffer cmd, RenderStatistics settings, IStatisticSource source, Vector2Int size, bool flip)
        {
            if (!Supported || size.x <= 0 || size.y <= 0)
                return;
            Build(settings, source, size);
            m_Properties.SetTexture(s_MainTex, m_Font.Texture);
            m_Properties.SetVector(s_Target, new Vector4(size.x, size.y, flip ? -1f : 1f, 0f));
            cmd.DrawMesh(m_Mesh, Matrix4x4.identity, m_Material, 0, 0, m_Properties);
        }

        void Build(RenderStatistics settings, IStatisticSource source, Vector2Int size)
        {
            m_Linear = UnityEngine.QualitySettings.activeColorSpace == ColorSpace.Linear;
            m_Layout.Build(settings, source, m_Font, size);
            m_Positions.Clear();
            m_UVs.Clear();
            m_Colors.Clear();
            m_Indices.Clear();

            StatisticsMetrics metrics = m_Layout.metrics;
            Color panel = s_PanelColor;
            panel.a = settings.backgroundOpacity.value;
            foreach (StatisticPanel p in m_Layout.panels)
                if (panel.a > 0f)
                    Quad(p.rect, panel);

            int graphLength = Mathf.Clamp(settings.graphLength.value, 2, StatisticsCollector.MaxHistory);
            foreach (StatisticRow row in m_Layout.rows)
                DrawRow(row, source, metrics, graphLength, settings.FrameBudgetMilliseconds, settings.targetFrameRate.value);

            m_Mesh ??= new Mesh { name = "GRRP Statistics", hideFlags = HideFlags.HideAndDontSave };
            m_Mesh.Clear();
            m_Mesh.indexFormat = m_Positions.Count > 65000 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
            m_Mesh.SetVertices(m_Positions);
            m_Mesh.SetUVs(0, m_UVs);
            m_Mesh.SetColors(m_Colors);
            m_Mesh.SetTriangles(m_Indices, 0, false);
            m_Mesh.bounds = new Bounds(Vector3.zero, new Vector3(1e6f, 1e6f, 1f));
        }

        void DrawRow(StatisticRow row, IStatisticSource source, in StatisticsMetrics metrics, int graphLength, float budget, float targetFrameRate)
        {
            Rect rect = row.rect;
            int size = metrics.fontSize;
            float baseline = rect.y + Mathf.Round((metrics.line + m_Font.CapHeight(size)) * 0.5f);
            if (row.definition == null)
            {
                Text(row.label, rect.x, baseline, size, s_MissingColor);
                return;
            }
            Color color = row.color;
            color.a = 1f;
            Text(row.label, rect.x, baseline, size, s_LabelColor);
            float valueWidth = m_Font.Measure(row.value, size);
            Text(row.value, rect.xMax - valueWidth, baseline, size, color);
            if (row.display == StatisticDisplay.Value)
                return;

            StatisticDefinition definition = row.definition;
            float top = rect.y + metrics.line + metrics.visualGap;
            if (row.display == StatisticDisplay.Bar)
            {
                var track = new Rect(rect.x, top, rect.width, metrics.barHeight);
                Quad(track, s_TrackColor);
                StatisticReading reading = source.Read(definition);
                float fraction = reading.maximum > 0f && !float.IsNaN(reading.value) ? Mathf.Clamp01(reading.value / reading.maximum) : 0f;
                if (fraction > 0f)
                    Quad(new Rect(track.x, track.y, Mathf.Max(1f, Mathf.Round(track.width * fraction)), track.height), color);
                return;
            }

            var area = new Rect(rect.x, top, rect.width, metrics.graphHeight);
            Quad(area, s_GraphBackground);
            int count = source.CopyHistory(definition, m_History, graphLength);
            float reference = definition.Unit == StatisticUnit.Milliseconds ? budget
                : definition.Unit == StatisticUnit.FramesPerSecond ? targetFrameRate : float.NaN;
            float peak = 0f;
            for (int i = 0; i < count; i++)
                if (!float.IsNaN(m_History[i]) && !float.IsInfinity(m_History[i]))
                    peak = Mathf.Max(peak, m_History[i]);
            float range = Mathf.Max(peak * 1.15f, float.IsNaN(reference) ? 1e-6f : reference * 1.15f);
            float column = area.width / graphLength;
            float cap = Mathf.Max(1f, Mathf.Round(1.5f * metrics.scale));
            Color fill = color;
            fill.a = 0.3f;
            for (int i = 0; i < count; i++)
            {
                float value = m_History[i];
                if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f)
                    continue;
                float height = Mathf.Max(cap, area.height * Mathf.Clamp01(value / range));
                float x0 = area.xMax - (count - i) * column;
                var bar = new Rect(x0, area.yMax - height, column, height);
                Quad(bar, fill);
                Quad(new Rect(bar.x, bar.y, column, cap), color);
            }
            if (!float.IsNaN(reference) && reference < range)
            {
                float y = Mathf.Round(area.yMax - area.height * reference / range);
                Quad(new Rect(area.x, y, area.width, Mathf.Max(1f, Mathf.Round(metrics.scale))), s_BudgetColor);
            }
        }

        Color ToTarget(Color color)
        {
            if (!m_Linear)
                return color;
            Color linear = color.linear;
            linear.a = color.a;
            return linear;
        }

        void Quad(Rect rect, Color color)
        {
            GradientQuad(rect, color, color);
        }

        void GradientQuad(Rect rect, Color top, Color bottom)
        {
            int start = m_Positions.Count;
            Color t = ToTarget(top), b = ToTarget(bottom);
            m_Positions.Add(new Vector3(rect.xMin, rect.yMin));
            m_Positions.Add(new Vector3(rect.xMax, rect.yMin));
            m_Positions.Add(new Vector3(rect.xMax, rect.yMax));
            m_Positions.Add(new Vector3(rect.xMin, rect.yMax));
            for (int i = 0; i < 4; i++)
                m_UVs.Add(new Vector3(0f, 0f, 1f));
            m_Colors.Add(t);
            m_Colors.Add(t);
            m_Colors.Add(b);
            m_Colors.Add(b);
            AddQuadIndices(start);
        }

        void Text(string text, float x, float baseline, int size, Color color)
        {
            if (string.IsNullOrEmpty(text))
                return;
            Color c = ToTarget(color);
            x = Mathf.Round(x);
            foreach (char character in text)
            {
                if (!m_Font.Font.GetCharacterInfo(character, out CharacterInfo info, size, FontStyle.Normal))
                    continue;
                if (info.maxX > info.minX && info.maxY > info.minY)
                {
                    int start = m_Positions.Count;
                    // Glyph extents are relative to the baseline with y up; screen y points down.
                    m_Positions.Add(new Vector3(x + info.minX, baseline - info.maxY));
                    m_Positions.Add(new Vector3(x + info.maxX, baseline - info.maxY));
                    m_Positions.Add(new Vector3(x + info.maxX, baseline - info.minY));
                    m_Positions.Add(new Vector3(x + info.minX, baseline - info.minY));
                    m_UVs.Add(new Vector3(info.uvTopLeft.x, info.uvTopLeft.y, 0f));
                    m_UVs.Add(new Vector3(info.uvTopRight.x, info.uvTopRight.y, 0f));
                    m_UVs.Add(new Vector3(info.uvBottomRight.x, info.uvBottomRight.y, 0f));
                    m_UVs.Add(new Vector3(info.uvBottomLeft.x, info.uvBottomLeft.y, 0f));
                    for (int i = 0; i < 4; i++)
                        m_Colors.Add(c);
                    AddQuadIndices(start);
                }
                x += info.advance;
            }
        }

        void AddQuadIndices(int start)
        {
            m_Indices.Add(start);
            m_Indices.Add(start + 1);
            m_Indices.Add(start + 2);
            m_Indices.Add(start);
            m_Indices.Add(start + 2);
            m_Indices.Add(start + 3);
        }

        public void Dispose()
        {
            CoreUtils.Destroy(m_Mesh);
            CoreUtils.Destroy(m_Material);
            m_Mesh = null;
            m_Material = null;
        }
    }
}
