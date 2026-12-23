using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Batchmode check of the statistics overlay: renders the test forest for a few seconds of real
    // editor frames, so profiling recorders and frame timings update, with live statistics in every
    // display and several anchors. Saves the overlay over the frame, the editor preview with sample
    // values, and the value of every statistic. Run without -quit; the test exits by itself.
    static class GRRPStatisticsTest
    {
        const double kSeconds = 8.0;

        static readonly (string id, StatisticDisplay display, StatisticAnchor anchor)[] s_Entries =
        {
            ("frame.fps", StatisticDisplay.Value, StatisticAnchor.TopLeft),
            ("frame.time", StatisticDisplay.Graph, StatisticAnchor.TopLeft),
            ("frame.gpu", StatisticDisplay.Bar, StatisticAnchor.TopLeft),
            ("render.resolution", StatisticDisplay.Value, StatisticAnchor.TopLeft),
            ("gpu.gi", StatisticDisplay.Graph, StatisticAnchor.TopRight),
            ("gpu.ao", StatisticDisplay.Value, StatisticAnchor.TopRight),
            ("gpu.shadows", StatisticDisplay.Bar, StatisticAnchor.TopRight),
            ("gpu.gbuffer", StatisticDisplay.Value, StatisticAnchor.TopRight),
            ("gpu.post", StatisticDisplay.Value, StatisticAnchor.TopRight),
            ("scene.instances", StatisticDisplay.Value, StatisticAnchor.BottomLeft),
            ("scene.clusters", StatisticDisplay.Graph, StatisticAnchor.BottomLeft),
            ("memory.geometry", StatisticDisplay.Bar, StatisticAnchor.BottomLeft),
            ("memory.graphics", StatisticDisplay.Bar, StatisticAnchor.BottomLeft),
            ("render.raster", StatisticDisplay.Value, StatisticAnchor.Bottom),
            ("render.gpu", StatisticDisplay.Value, StatisticAnchor.Right),
            ("frame.cpu.main", StatisticDisplay.Value, StatisticAnchor.BottomRight),
            ("memory.managed", StatisticDisplay.Value, StatisticAnchor.BottomRight)
        };

        static string s_Output;
        static GameObject s_Volume, s_CameraObject;
        static Camera s_Camera;
        static RenderTexture s_Target;
        static VolumeProfile s_Profile;
        static RenderStatistics s_Statistics;
        static double s_Start;
        static int s_Steps;

        public static void Run()
        {
            try
            {
                s_Output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_statistics"));
                Directory.CreateDirectory(s_Output);
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                s_Profile = ScriptableObject.CreateInstance<VolumeProfile>();
                s_Profile.hideFlags = HideFlags.DontSave;
                s_Statistics = s_Profile.Add<RenderStatistics>(true);
                s_Statistics.layout.value = new StatisticsLayout();
                foreach (var (id, display, anchor) in s_Entries)
                {
                    StatisticDefinition definition = StatisticRegistry.Find(id);
                    s_Statistics.layout.value.entries.Add(new StatisticEntry
                    {
                        id = id,
                        display = display,
                        anchor = anchor,
                        color = definition != null ? definition.DefaultColor : Color.white
                    });
                }
                // The inspector of the component must construct and enable without errors.
                UnityEditor.Editor inspector = UnityEditor.Editor.CreateEditor(s_Statistics);
                if (inspector == null || inspector.GetType() != typeof(RenderStatisticsEditor))
                    throw new InvalidOperationException("RenderStatisticsEditor was not created.");
                UnityEngine.Object.DestroyImmediate(inspector);

                s_Volume = new GameObject("Statistics Test Volume");
                var volume = s_Volume.AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 1000f;
                volume.sharedProfile = s_Profile;

                Terrain terrain = Terrain.activeTerrains.First();
                Vector3 origin = terrain.GetPosition(), size = terrain.terrainData.size;
                var eye = origin + new Vector3(size.x * 0.12f, 0f, size.z * 0.12f);
                eye.y = terrain.SampleHeight(eye) + origin.y + 2.2f;
                s_CameraObject = new GameObject("Statistics Test Camera");
                s_Camera = s_CameraObject.AddComponent<Camera>();
                s_Camera.farClipPlane = 3000f;
                s_Camera.transform.SetPositionAndRotation(eye, Quaternion.Euler(4f, 45f, 0f));
                s_Target = new RenderTexture(1920, 1080, 0, GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;

                s_Start = EditorApplication.timeSinceStartup;
                EditorApplication.update += Step;
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        // One editor frame: the overlay skips render texture cameras, so the test requests the
        // statistics itself and draws the overlay over the last frame when done.
        static void Step()
        {
            try
            {
                GRRPPipeline.Current?.Statistics.Request(s_Statistics);
                GRRPPipeline.AdvanceFrame();
                s_Camera.Render();
                s_Steps++;
                if (EditorApplication.timeSinceStartup - s_Start < kSeconds)
                    return;
                EditorApplication.update -= Step;
                Finish();
                Cleanup();
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        static void Finish()
        {
            GRRPPipeline pipeline = GRRPPipeline.Current ?? throw new InvalidOperationException("GRRP is not the active pipeline.");
            var report = new StringBuilder();
            double elapsed = EditorApplication.timeSinceStartup - s_Start;
            report.AppendLine($"{s_Steps} frames in {elapsed:0.0} s, {s_Steps / elapsed:0.0} per second");
            report.AppendLine($"gpu recorder {SystemInfo.supportsGpuRecorder}, frame timing {FrameTimingManager.IsFeatureEnabled()}, " +
                $"frame sampler gpu {Profiling.Frame.gpuElapsedTime:0.00} ms x{Profiling.Frame.gpuSampleCount}, cpu {Profiling.Frame.cpuElapsedTime:0.00} ms x{Profiling.Frame.cpuSampleCount}");

            using (var overlay = new StatisticsOverlay())
            {
                var cmd = new CommandBuffer { name = "Statistics Test" };
                cmd.SetRenderTarget(s_Target);
                overlay.Draw(cmd, s_Statistics, pipeline.Statistics, new Vector2Int(s_Target.width, s_Target.height), SystemInfo.graphicsUVStartsAtTop);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                Save(s_Target, Path.Combine(s_Output, "statistics_overlay.png"));
                report.AppendLine($"panels {overlay.Layout.panels.Count}, rows {overlay.Layout.rows.Count}, font size {overlay.Layout.metrics.fontSize}");
                foreach (StatisticPanel panel in overlay.Layout.panels)
                    report.AppendLine($"panel {panel.anchor}: {panel.rect}");
            }
            foreach (var (id, _, _) in s_Entries)
            {
                StatisticDefinition definition = StatisticRegistry.Find(id);
                report.AppendLine($"{definition.Name}: {pipeline.Statistics.Read(definition).text}");
            }

            s_Statistics.scale.value = 1.5f;
            using (var overlay = new StatisticsOverlay())
            {
                var preview = new RenderTexture(1920, 1080, 0, GraphicsFormat.R8G8B8A8_SRGB);
                preview.Create();
                var source = new StatisticsPreviewSource();
                source.Begin(s_Statistics);
                var cmd = new CommandBuffer { name = "Statistics Preview Test" };
                cmd.SetRenderTarget(preview);
                cmd.ClearRenderTarget(false, true, new Color(0.15f, 0.155f, 0.165f, 1f).linear);
                overlay.Draw(cmd, s_Statistics, source, new Vector2Int(preview.width, preview.height), SystemInfo.graphicsUVStartsAtTop);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                Save(preview, Path.Combine(s_Output, "statistics_preview_demo.png"));
                preview.Release();
                UnityEngine.Object.DestroyImmediate(preview);
            }
            File.WriteAllText(Path.Combine(s_Output, "report.txt"), report.ToString());
            Debug.Log("GRRP statistics test:\n" + report);
        }

        static void Fail(Exception e)
        {
            Debug.LogException(e);
            EditorApplication.update -= Step;
            Cleanup();
            EditorApplication.Exit(1);
        }

        static void Cleanup()
        {
            if (s_CameraObject != null)
                UnityEngine.Object.DestroyImmediate(s_CameraObject);
            if (s_Volume != null)
                UnityEngine.Object.DestroyImmediate(s_Volume);
            if (s_Profile != null)
                UnityEngine.Object.DestroyImmediate(s_Profile);
            if (s_Target != null)
            {
                s_Target.Release();
                UnityEngine.Object.DestroyImmediate(s_Target);
            }
        }

        static void Save(RenderTexture texture, string path)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = texture;
            var image = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
            image.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            image.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(path, image.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(image);
        }
    }
}
