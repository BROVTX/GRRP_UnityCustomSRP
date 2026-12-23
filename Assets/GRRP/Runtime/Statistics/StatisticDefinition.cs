using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum StatisticUnit
    {
        Count,
        Milliseconds,
        FramesPerSecond,
        Bytes,
        Percent,
        Text
    }

    // Data a statistic needs the renderer to produce while it is shown.
    [Flags]
    public enum StatisticRequirements
    {
        None = 0,
        // Read back the visible cluster counts of the Game camera.
        VisibleClusters = 1 << 0,
        // Unity frame timings; players need Frame Timing Stats enabled in the Player settings.
        FrameTiming = 1 << 1
    }

    [Flags]
    public enum StatisticDisplays
    {
        None = 0,
        Value = 1 << 0,
        Graph = 1 << 1,
        Bar = 1 << 2,
        All = Value | Graph | Bar
    }

    // Describes one statistic: how it is sampled, formatted and which displays suit it. Numbers
    // are sampled once per frame by StatisticsCollector; NaN marks an unavailable value.
    public sealed class StatisticDefinition
    {
        static readonly CultureInfo s_Culture = CultureInfo.InvariantCulture;

        readonly Func<StatisticFrame, float> m_Value;
        readonly Func<StatisticFrame, float> m_Maximum;
        readonly Func<StatisticFrame, string> m_Text;
        Func<StatisticFrame, float, float, string> m_Format;

        public string Id { get; }
        public string Name { get; }
        public string Category { get; }
        public string Description { get; }
        public StatisticUnit Unit { get; }
        public Color DefaultColor { get; }
        public StatisticDisplays Displays { get; }
        // GPU time source. The collector records it only while the statistic is shown.
        public ProfilingSampler Sampler { get; }
        public StatisticRequirements Requirements { get; private set; }
        // Typical text of a text statistic, for previews.
        public string Sample { get; private set; }

        StatisticDefinition(string id, string name, string category, string description, StatisticUnit unit, Color color,
            Func<StatisticFrame, float> value, Func<StatisticFrame, float> maximum, Func<StatisticFrame, string> text, ProfilingSampler sampler)
        {
            Id = id;
            Name = name;
            Category = category;
            Description = description;
            Unit = unit;
            DefaultColor = color;
            m_Value = value;
            m_Maximum = maximum;
            m_Text = text;
            Sampler = sampler;
            Displays = unit == StatisticUnit.Text ? StatisticDisplays.Value
                : maximum != null ? StatisticDisplays.All
                : StatisticDisplays.Value | StatisticDisplays.Graph;
        }

        // A numeric statistic. maximum, when given, fills bars and is shown as "value / maximum".
        // sampler, when given, is recorded while the statistic is shown, for value to read.
        public static StatisticDefinition Number(string id, string name, string category, string description, StatisticUnit unit, Color color,
            Func<StatisticFrame, float> value, Func<StatisticFrame, float> maximum = null, ProfilingSampler sampler = null)
        {
            if (unit == StatisticUnit.Text)
                throw new ArgumentException("Use StatisticDefinition.Text for text statistics.", nameof(unit));
            return new StatisticDefinition(id, name, category, description, unit, color, value ?? throw new ArgumentNullException(nameof(value)), maximum, null, sampler);
        }

        // A text statistic, shown as a value only. sample is a typical value that layout previews
        // show while no real value is available.
        public static StatisticDefinition Text(string id, string name, string category, string description, Color color,
            Func<StatisticFrame, string> text, string sample = null)
        {
            return new StatisticDefinition(id, name, category, description, StatisticUnit.Text, color, null, null,
                text ?? throw new ArgumentNullException(nameof(text)), null) { Sample = sample };
        }

        // GPU time of a profiling sampler, in milliseconds, with the frame budget as maximum.
        public static StatisticDefinition GpuTime(string id, string name, string category, string description, Color color, ProfilingSampler sampler)
        {
            if (sampler == null)
                throw new ArgumentNullException(nameof(sampler));
            return new StatisticDefinition(id, name, category, description, StatisticUnit.Milliseconds, color,
                frame => frame.GpuMilliseconds(sampler), frame => frame.BudgetMilliseconds, null, sampler);
        }

        // Adds renderer data this statistic needs; returns this definition.
        public StatisticDefinition Requires(StatisticRequirements requirements)
        {
            Requirements |= requirements;
            return this;
        }

        internal StatisticDefinition WithFormat(Func<StatisticFrame, float, float, string> format)
        {
            m_Format = format;
            return this;
        }

        public bool IsText => Unit == StatisticUnit.Text;
        public bool HasMaximum => m_Maximum != null;
        public bool Supports(StatisticDisplay display) => (Displays & (StatisticDisplays)(1 << (int)display)) != 0;

        // The display to use when display is not supported.
        public StatisticDisplay Resolve(StatisticDisplay display) => Supports(display) ? display : StatisticDisplay.Value;

        internal float SampleValue(StatisticFrame frame) => m_Value != null ? m_Value(frame) : float.NaN;
        internal float SampleMaximum(StatisticFrame frame) => m_Maximum != null ? m_Maximum(frame) : float.NaN;
        internal string SampleText(StatisticFrame frame) => m_Text != null ? m_Text(frame) ?? string.Empty : string.Empty;

        internal string Format(StatisticFrame frame, float value, float maximum)
        {
            if (m_Format != null)
            {
                string custom = m_Format(frame, value, maximum);
                if (custom != null)
                    return custom;
            }
            return Format(value, maximum);
        }

        public string Format(float value, float maximum)
        {
            if (float.IsNaN(value))
                return "n/a";
            bool hasMaximum = PrintsMaximum && !float.IsNaN(maximum) && maximum > 0f;
            switch (Unit)
            {
                case StatisticUnit.Milliseconds:
                    return FormatMilliseconds(value) + " ms";
                case StatisticUnit.FramesPerSecond:
                    return Mathf.RoundToInt(value).ToString(s_Culture) + " FPS";
                case StatisticUnit.Percent:
                    return Mathf.RoundToInt(value).ToString(s_Culture) + "%";
                case StatisticUnit.Bytes:
                    return hasMaximum ? FormatBytes(value, maximum) : FormatBytes(value);
                default:
                    string count = Mathf.RoundToInt(value).ToString("N0", s_Culture);
                    return hasMaximum ? count + " / " + Mathf.RoundToInt(maximum).ToString("N0", s_Culture) : count;
            }
        }

        // Widest text Format produces in practice, so panels keep a stable width.
        public string FormatTemplate(float maximum)
        {
            bool hasMaximum = PrintsMaximum && !float.IsNaN(maximum) && maximum > 0f;
            switch (Unit)
            {
                case StatisticUnit.Milliseconds: return "00.00 ms";
                case StatisticUnit.FramesPerSecond: return "000 FPS";
                case StatisticUnit.Percent: return "100%";
                case StatisticUnit.Bytes: return hasMaximum ? "00.00 / 00.00 GB" : "0000 MB";
                case StatisticUnit.Count:
                    string template = Mathf.Max(1, Mathf.RoundToInt(hasMaximum ? maximum : 99999f)).ToString("N0", s_Culture);
                    return hasMaximum ? template + " / " + template : template;
                default: return string.Empty;
            }
        }

        // Time statistics use the frame budget as their maximum; it fills bars but is not printed.
        bool IsBudget => Unit == StatisticUnit.Milliseconds || Unit == StatisticUnit.FramesPerSecond;

        internal bool PrintsMaximum => HasMaximum && !IsBudget;

        static string FormatMilliseconds(float value)
        {
            if (value < 10f)
                return value.ToString("0.00", s_Culture);
            return value < 100f ? value.ToString("0.0", s_Culture) : value.ToString("0", s_Culture);
        }

        static string FormatBytes(float bytes)
        {
            const float mb = 1024f * 1024f;
            const float gb = mb * 1024f;
            if (bytes >= gb)
                return (bytes / gb).ToString("0.00", s_Culture) + " GB";
            return (bytes / mb).ToString("0", s_Culture) + " MB";
        }

        static string FormatBytes(float bytes, float maximum)
        {
            const float mb = 1024f * 1024f;
            const float gb = mb * 1024f;
            if (maximum >= gb)
                return (bytes / gb).ToString("0.00", s_Culture) + " / " + (maximum / gb).ToString("0.00", s_Culture) + " GB";
            return (bytes / mb).ToString("0", s_Culture) + " / " + (maximum / mb).ToString("0", s_Culture) + " MB";
        }
    }
}
