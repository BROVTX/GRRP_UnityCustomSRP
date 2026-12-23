using System.Collections.Generic;
using UnityEngine;

namespace GRRP
{
    // Current state of one statistic as displays show it.
    public struct StatisticReading
    {
        // Value averaged over the update interval, NaN when unavailable.
        public float value;
        public float maximum;
        public string text;
    }

    // Values the statistics overlay draws.
    public interface IStatisticSource
    {
        StatisticReading Read(StatisticDefinition definition);
        // Copies the most recent count samples, oldest first, and returns how many were copied.
        int CopyHistory(StatisticDefinition definition, float[] destination, int count);
    }

    // Samples the statistics that are on screen once per frame. Statistics nobody displayed for a
    // while stop sampling and stop recording their profiling samplers.
    sealed class StatisticsCollector : IStatisticSource, System.IDisposable
    {
        public const int MaxHistory = 512;
        const int kIdleSamples = 240;

        sealed class Track
        {
            public StatisticDefinition definition;
            public readonly float[] history = new float[MaxHistory];
            public int head;
            public int count;
            public long lastRequest = long.MinValue;
            public bool recording;
            public float accumulated;
            public int accumulatedCount;
            public double lastRefresh = double.NegativeInfinity;
            public StatisticReading reading = new StatisticReading { value = float.NaN, maximum = float.NaN, text = "n/a" };
        }

        readonly Dictionary<string, Track> m_Tracks = new Dictionary<string, Track>();
        readonly List<Track> m_Active = new List<Track>();
        readonly StatisticFrame m_Frame = new StatisticFrame();
        readonly FrameTiming[] m_Timings = new FrameTiming[1];
        long m_Sample;
        float m_Interval = 0.25f;

        // Keeps the statistics of settings sampled; call every frame they are displayed.
        public void Request(RenderStatistics settings)
        {
            if (settings == null)
                return;
            m_Interval = settings.updateInterval.value;
            m_Frame.TargetFrameRate = settings.targetFrameRate.value;
            foreach (StatisticEntry entry in settings.Entries)
                Request(entry.id);
        }

        public void Request(string id)
        {
            StatisticDefinition definition = StatisticRegistry.Find(id);
            if (definition == null)
                return;
            if (!m_Tracks.TryGetValue(id, out Track track) || track.definition != definition)
            {
                track = new Track { definition = definition };
                m_Tracks[id] = track;
            }
            track.lastRequest = m_Sample;
        }

        // Renderer data the displayed statistics need, as of the last sample.
        public StatisticRequirements Requirements { get; private set; }

        public bool HasRequests
        {
            get
            {
                foreach (Track track in m_Tracks.Values)
                    if (m_Sample - track.lastRequest <= kIdleSamples)
                        return true;
                return false;
            }
        }

        // frameTime is the average frame time in seconds since the previous sample, NaN when no
        // frame was measured.
        public void Sample(GRRPPipeline pipeline, CameraRenderer camera, float frameTime)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            m_Frame.DeltaTime = frameTime;
            m_Frame.Pipeline = pipeline;
            m_Frame.Camera = camera;
            CaptureFrameTiming();
            m_Sample++;

            m_Active.Clear();
            StatisticRequirements requirements = StatisticRequirements.None;
            foreach (Track track in m_Tracks.Values)
            {
                bool active = m_Sample - track.lastRequest <= kIdleSamples;
                SetRecording(track, active);
                if (!active)
                    continue;
                m_Active.Add(track);
                requirements |= track.definition.Requirements;
            }
            Requirements = requirements;
            foreach (Track track in m_Active)
                SampleTrack(track, now);
        }

        void CaptureFrameTiming()
        {
            m_Frame.HasFrameTiming = false;
            if (!FrameTimingManager.IsFeatureEnabled())
                return;
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, m_Timings) == 0)
                return;
            m_Frame.FrameTiming = m_Timings[0];
            m_Frame.HasFrameTiming = m_Timings[0].cpuFrameTime > 0.0;
        }

        static void SetRecording(Track track, bool recording)
        {
            if (track.recording == recording || track.definition.Sampler == null)
                return;
            track.recording = recording;
            track.definition.Sampler.enableRecording = recording;
        }

        void SampleTrack(Track track, double now)
        {
            StatisticDefinition definition = track.definition;
            bool refresh = now - track.lastRefresh >= m_Interval;
            if (definition.IsText)
            {
                if (refresh)
                {
                    track.lastRefresh = now;
                    track.reading.text = definition.SampleText(m_Frame);
                }
                return;
            }

            float value = definition.SampleValue(m_Frame);
            float maximum = definition.SampleMaximum(m_Frame);
            track.history[track.head] = value;
            track.head = (track.head + 1) % MaxHistory;
            track.count = Mathf.Min(track.count + 1, MaxHistory);
            if (!float.IsNaN(value) && !float.IsInfinity(value))
            {
                track.accumulated += value;
                track.accumulatedCount++;
            }
            if (!refresh)
                return;
            track.lastRefresh = now;
            float shown = track.accumulatedCount > 0 ? track.accumulated / track.accumulatedCount : float.NaN;
            track.accumulated = 0f;
            track.accumulatedCount = 0;
            track.reading.value = shown;
            track.reading.maximum = maximum;
            track.reading.text = definition.Format(m_Frame, shown, maximum);
        }

        public StatisticReading Read(StatisticDefinition definition)
        {
            if (definition != null && m_Tracks.TryGetValue(definition.Id, out Track track))
                return track.reading;
            return new StatisticReading { value = float.NaN, maximum = float.NaN, text = "n/a" };
        }

        public int CopyHistory(StatisticDefinition definition, float[] destination, int count)
        {
            if (definition == null || !m_Tracks.TryGetValue(definition.Id, out Track track))
                return 0;
            count = Mathf.Min(Mathf.Min(count, track.count), destination.Length);
            int start = track.head - count;
            for (int i = 0; i < count; i++)
                destination[i] = track.history[(start + i + MaxHistory) % MaxHistory];
            return count;
        }

        public void Dispose()
        {
            foreach (Track track in m_Tracks.Values)
                SetRecording(track, false);
            m_Tracks.Clear();
        }
    }
}
