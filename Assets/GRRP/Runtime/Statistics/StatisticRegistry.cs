using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Everything a statistic may sample in one frame.
    public sealed class StatisticFrame
    {
        public GRRPPipeline Pipeline { get; internal set; }
        // Average frame time in seconds since the previous sample, NaN when no frame was measured.
        public float DeltaTime { get; internal set; }
        public float TargetFrameRate { get; internal set; } = 60f;
        public float BudgetMilliseconds => 1000f / Mathf.Max(1f, TargetFrameRate);
        // Unity frame timings, when FrameTimingManager provides them on this platform.
        public bool HasFrameTiming { get; internal set; }
        public FrameTiming FrameTiming { get; internal set; }
        // Camera the scene statistics describe: the Game camera when there is one.
        internal CameraRenderer Camera { get; set; }

        // Last frame GPU time of a sampler in milliseconds, NaN when the platform reports none.
        public float GpuMilliseconds(ProfilingSampler sampler)
        {
            return sampler != null && sampler.gpuSampleCount > 0 ? sampler.gpuElapsedTime : float.NaN;
        }

        public float FrameTimingMilliseconds(Func<FrameTiming, double> select)
        {
            if (!HasFrameTiming)
                return float.NaN;
            double value = select(FrameTiming);
            return value > 0.0 ? (float)value : float.NaN;
        }
    }

    // All statistics available to RenderStatistics. Built-in statistics register on first use;
    // other code may register more, replacing statistics with the same id.
    public static class StatisticRegistry
    {
        static readonly List<StatisticDefinition> s_All = new List<StatisticDefinition>();
        static readonly Dictionary<string, StatisticDefinition> s_ById = new Dictionary<string, StatisticDefinition>();
        static readonly List<string> s_Categories = new List<string>();
        static bool s_Initialized;

        public static event Action Changed;

        public static IReadOnlyList<StatisticDefinition> All
        {
            get
            {
                EnsureInitialized();
                return s_All;
            }
        }

        // Categories in registration order.
        public static IReadOnlyList<string> Categories
        {
            get
            {
                EnsureInitialized();
                return s_Categories;
            }
        }

        public static StatisticDefinition Find(string id)
        {
            EnsureInitialized();
            return id != null && s_ById.TryGetValue(id, out StatisticDefinition definition) ? definition : null;
        }

        public static void Register(StatisticDefinition definition)
        {
            if (definition == null)
                throw new ArgumentNullException(nameof(definition));
            EnsureInitialized();
            Add(definition);
            Changed?.Invoke();
        }

        static void Add(StatisticDefinition definition)
        {
            if (s_ById.TryGetValue(definition.Id, out StatisticDefinition existing))
                s_All[s_All.IndexOf(existing)] = definition;
            else
                s_All.Add(definition);
            s_ById[definition.Id] = definition;
            if (!s_Categories.Contains(definition.Category))
                s_Categories.Add(definition.Category);
        }

        static void EnsureInitialized()
        {
            if (s_Initialized)
                return;
            s_Initialized = true;
            foreach (StatisticDefinition definition in BuiltinStatistics.Create())
                Add(definition);
        }
    }
}
