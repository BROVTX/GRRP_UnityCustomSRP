using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // How one statistic is shown.
    public enum StatisticDisplay
    {
        Value,
        Graph,
        Bar
    }

    // Screen position a statistic stacks at. Entries sharing an anchor stack vertically in list order.
    public enum StatisticAnchor
    {
        TopLeft,
        Top,
        TopRight,
        Left,
        Center,
        Right,
        BottomLeft,
        Bottom,
        BottomRight
    }

    [Serializable]
    public sealed class StatisticEntry
    {
        // Id of a StatisticDefinition in StatisticRegistry.
        public string id;
        public StatisticDisplay display;
        public Color color = Color.white;
        public StatisticAnchor anchor;

        public StatisticEntry Clone() => (StatisticEntry)MemberwiseClone();
    }

    [Serializable]
    public sealed class StatisticsLayout
    {
        // Global order. Entries of one anchor stack in this order from top to bottom.
        public List<StatisticEntry> entries = new List<StatisticEntry>();
    }

    [Serializable]
    public sealed class StatisticsLayoutParameter : VolumeParameter<StatisticsLayout>
    {
        public StatisticsLayoutParameter(StatisticsLayout value, bool overrideState = false) : base(value, overrideState) { }
    }

    // On-screen render statistics drawn over Game and Scene views.
    [Serializable, VolumeComponentMenu("Debug/Render Statistics"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class RenderStatistics : VolumeComponent
    {
        [Tooltip("Draws the statistics over Game view cameras.")]
        public BoolParameter showInGameView = new BoolParameter(true);
        [Tooltip("Draws the statistics over the Scene view.")]
        public BoolParameter showInSceneView = new BoolParameter(false);
        [Tooltip("Size of text, graphs and bars relative to their default size.")]
        public ClampedFloatParameter scale = new ClampedFloatParameter(1f, 0.5f, 3f);
        [Tooltip("Opacity of the panels behind the statistics.")]
        public ClampedFloatParameter backgroundOpacity = new ClampedFloatParameter(0.6f, 0f, 1f);
        [Tooltip("Frame rate the frame budget is derived from. Time bars fill at the budget and time graphs mark it.")]
        public ClampedFloatParameter targetFrameRate = new ClampedFloatParameter(60f, 15f, 360f);
        [Tooltip("Seconds between updates of displayed numbers. Values are averaged over the interval.")]
        public ClampedFloatParameter updateInterval = new ClampedFloatParameter(0.25f, 0f, 2f);
        [Tooltip("Number of frames shown by graphs.")]
        public ClampedIntParameter graphLength = new ClampedIntParameter(160, 16, StatisticsCollector.MaxHistory);
        public StatisticsLayoutParameter layout = new StatisticsLayoutParameter(new StatisticsLayout());

        public float FrameBudgetMilliseconds => 1000f / Mathf.Max(1f, targetFrameRate.value);

        public bool HasEntries => layout.value != null && layout.value.entries.Count > 0;

        public bool ShowsOn(Camera camera)
        {
            if (!active || !HasEntries)
                return false;
            return camera.cameraType switch
            {
                CameraType.Game => showInGameView.value && camera.targetTexture == null,
                CameraType.SceneView => showInSceneView.value,
                _ => false
            };
        }

        public IReadOnlyList<StatisticEntry> Entries => layout.value != null ? layout.value.entries : Array.Empty<StatisticEntry>();
    }
}
