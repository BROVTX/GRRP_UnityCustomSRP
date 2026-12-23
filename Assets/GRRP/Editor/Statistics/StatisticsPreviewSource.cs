using UnityEngine;

namespace GRRP.Editor
{
    // Values for the layout preview: stable made-up values per statistic, so the preview shows
    // realistic text widths, graphs and bars without asking the pipeline to measure anything.
    sealed class StatisticsPreviewSource : IStatisticSource
    {
        readonly StatisticFrame m_Frame = new StatisticFrame();
        float m_TargetFrameRate = 60f;

        public void Begin(RenderStatistics settings)
        {
            m_TargetFrameRate = settings.targetFrameRate.value;
            m_Frame.Pipeline = GRRPPipeline.Current;
        }

        public StatisticReading Read(StatisticDefinition definition)
        {
            if (definition.IsText)
            {
                // Device names and similar are cheap and real; others use the definition's sample.
                string text = definition.Sample ?? definition.SampleText(m_Frame);
                return new StatisticReading { value = float.NaN, maximum = float.NaN, text = string.IsNullOrEmpty(text) ? "n/a" : text };
            }
            float value = Value(definition, out float maximum);
            return new StatisticReading { value = value, maximum = maximum, text = definition.Format(value, maximum) };
        }

        public int CopyHistory(StatisticDefinition definition, float[] destination, int count)
        {
            count = Mathf.Min(count, destination.Length);
            float value = Value(definition, out _);
            uint seed = Seed(definition.Id);
            for (int i = 0; i < count; i++)
            {
                float wave = Mathf.Sin(i * 0.09f + seed % 17u) * 0.12f + Mathf.Sin(i * 0.37f + seed % 5u) * 0.05f;
                float spike = Hash((uint)i ^ seed) % 37u == 0u ? 0.45f : 0f;
                destination[i] = Mathf.Max(0f, value * (1f + wave + spike));
            }
            return count;
        }

        float Value(StatisticDefinition definition, out float maximum)
        {
            uint seed = Seed(definition.Id);
            float budget = 1000f / Mathf.Max(1f, m_TargetFrameRate);
            float fraction = (seed % 1000u) / 1000f;
            float value;
            switch (definition.Unit)
            {
                case StatisticUnit.Milliseconds:
                    value = definition.Category == "Frame" ? budget * (0.55f + 0.3f * fraction) : 0.2f + 3.5f * fraction;
                    maximum = budget;
                    break;
                case StatisticUnit.FramesPerSecond:
                    value = m_TargetFrameRate * (1.1f + 0.6f * fraction);
                    maximum = m_TargetFrameRate;
                    break;
                case StatisticUnit.Bytes:
                    value = (0.25f + 2.5f * fraction) * 1024f * 1024f * 1024f;
                    maximum = 8f * 1024f * 1024f * 1024f;
                    break;
                case StatisticUnit.Percent:
                    value = 35f + 55f * fraction;
                    maximum = 100f;
                    break;
                default:
                    value = Mathf.Round(Mathf.Pow(10f, 1.5f + 4f * fraction));
                    maximum = Mathf.Round(value * 1.6f);
                    break;
            }
            if (!definition.HasMaximum)
                maximum = float.NaN;
            return value;
        }

        static uint Seed(string id)
        {
            uint hash = 2166136261u;
            foreach (char c in id)
                hash = (hash ^ c) * 16777619u;
            return Hash(hash);
        }

        static uint Hash(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }
    }
}
