using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace GRRP.Editor
{
    // Batchmode measurement of what the statistics overlay costs per editor frame, in an empty scene:
    // no statistics, CPU statistics, GPU pass statistics, each with and without drawing the overlay.
    // Run without -quit; the test exits by itself and writes Logs/grrp_statistics/cost.txt.
    static class GRRPStatisticsCostTest
    {
        const double kSecondsPerCase = 6.0;

        // Which part of the overlay a case runs every frame.
        enum Overlay
        {
            None,
            // Request the characters of every string from the font.
            FontOnly,
            // Build the mesh and record the draw, without executing it.
            BuildOnly,
            // Execute a draw recorded once when the case starts.
            ExecuteStatic,
            // Build, record and execute every frame, as cameras do.
            Full
        }

        sealed class Case
        {
            public string name;
            public Func<StatisticDefinition, bool> select;
            public Overlay overlay;
            public double seconds = kSecondsPerCase;
            public int steps;
            public double stepMilliseconds;
            public double start = -1.0;
        }

        static readonly List<Case> s_Cases = new List<Case>();
        static int s_Case;
        static Camera s_Camera;
        static RenderTexture s_Target;
        static VolumeProfile s_Profile;
        static RenderStatistics s_Statistics;
        static StatisticsOverlay s_Overlay;
        static CommandBuffer s_Command;
        static StatisticsFont s_Font;

        public static void Run()
        {
            try
            {
                // -grrpScene <path> measures in a real scene with its main camera.
                string[] args = Environment.GetCommandLineArgs();
                int sceneArg = Array.IndexOf(args, "-grrpScene");
                if (sceneArg >= 0 && sceneArg + 1 < args.Length)
                    EditorSceneManager.OpenScene(args[sceneArg + 1], OpenSceneMode.Single);
                else
                {
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    for (int i = 0; i < 20; i++)
                    {
                        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        cube.transform.position = new Vector3(i % 5 - 2, i / 5 - 2, 6f);
                    }
                }
                s_Camera = Camera.main != null ? Camera.main : UnityEngine.Object.FindAnyObjectByType<Camera>();
                s_Target = new RenderTexture(1920, 1080, 0, GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;

                s_Profile = ScriptableObject.CreateInstance<VolumeProfile>();
                s_Profile.hideFlags = HideFlags.DontSave;
                s_Statistics = s_Profile.Add<RenderStatistics>(true);
                var volume = new GameObject("Statistics Cost Volume").AddComponent<Volume>();
                volume.isGlobal = true;
                volume.sharedProfile = s_Profile;

                Func<StatisticDefinition, bool> none = d => false;
                Func<StatisticDefinition, bool> cpu = d => d.Sampler == null && (d.Requirements & StatisticRequirements.VisibleClusters) == 0;
                Func<StatisticDefinition, bool> gpu = d => d.Sampler != null;
                Func<StatisticDefinition, bool> clusters = d => (d.Requirements & StatisticRequirements.VisibleClusters) != 0;
                Func<StatisticDefinition, bool> all = d => true;
                s_Cases.Add(new Case { name = "warm up", select = none, seconds = 15.0 });
                s_Cases.Add(new Case { name = "no statistics", select = none });
                s_Cases.Add(new Case { name = "all statistics", select = all });
                s_Cases.Add(new Case { name = "all + overlay", select = all, overlay = Overlay.Full });
                s_Cases.Add(new Case { name = "no statistics", select = none });
                s_Cases.Add(new Case { name = "all + font requests", select = all, overlay = Overlay.FontOnly });
                s_Cases.Add(new Case { name = "all + mesh build", select = all, overlay = Overlay.BuildOnly });
                s_Cases.Add(new Case { name = "all + static draw", select = all, overlay = Overlay.ExecuteStatic });
                s_Cases.Add(new Case { name = "no statistics", select = none });
                s_Cases.Add(new Case { name = "cpu + overlay", select = cpu, overlay = Overlay.Full });
                s_Cases.Add(new Case { name = "gpu + overlay", select = gpu, overlay = Overlay.Full });
                s_Cases.Add(new Case { name = "clusters + overlay", select = clusters, overlay = Overlay.Full });
                s_Overlay = new StatisticsOverlay();
                s_Command = new CommandBuffer { name = "Statistics Cost" };
                s_Font = new StatisticsFont();
                Begin(s_Cases[0]);
                EditorApplication.update += Step;
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        static void Begin(Case current)
        {
            var entries = s_Statistics.layout.value.entries;
            entries.Clear();
            foreach (StatisticDefinition definition in StatisticRegistry.All.Where(current.select))
                entries.Add(new StatisticEntry { id = definition.Id, display = definition.Resolve(StatisticDisplay.Graph), color = definition.DefaultColor });
            if (current.overlay == Overlay.ExecuteStatic && GRRPPipeline.Current != null)
                Record();
        }

        static void Record()
        {
            s_Command.Clear();
            s_Command.SetRenderTarget(s_Target);
            s_Overlay.Draw(s_Command, s_Statistics, GRRPPipeline.Current.Statistics, new Vector2Int(1920, 1080), SystemInfo.graphicsUVStartsAtTop);
        }

        static void Step()
        {
            try
            {
                Case current = s_Cases[s_Case];
                double now = EditorApplication.timeSinceStartup;
                if (current.start < 0.0)
                    current.start = now;
                var watch = Stopwatch.StartNew();
                if (s_Statistics.HasEntries)
                    GRRPPipeline.Current?.Statistics.Request(s_Statistics);
                GRRPPipeline.AdvanceFrame();
                s_Camera.Render();
                if (GRRPPipeline.Current != null)
                {
                    switch (current.overlay)
                    {
                        case Overlay.FontOnly:
                            foreach (StatisticEntry entry in s_Statistics.Entries)
                            {
                                StatisticDefinition definition = StatisticRegistry.Find(entry.id);
                                s_Font.Request(definition.Name, 12);
                                s_Font.Request(GRRPPipeline.Current.Statistics.Read(definition).text, 12);
                            }
                            break;
                        case Overlay.BuildOnly:
                            Record();
                            break;
                        case Overlay.ExecuteStatic:
                            Graphics.ExecuteCommandBuffer(s_Command);
                            break;
                        case Overlay.Full:
                            Record();
                            Graphics.ExecuteCommandBuffer(s_Command);
                            break;
                    }
                }
                current.stepMilliseconds += watch.Elapsed.TotalMilliseconds;
                current.steps++;
                if (now - current.start < current.seconds)
                    return;
                if (++s_Case < s_Cases.Count)
                {
                    Begin(s_Cases[s_Case]);
                    return;
                }
                EditorApplication.update -= Step;
                Report();
                Cleanup();
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        static void Report()
        {
            var report = new StringBuilder();
            foreach (Case c in s_Cases)
                report.AppendLine($"{c.name}: {c.steps / c.seconds:0.0} frames/s, {c.stepMilliseconds / Math.Max(1, c.steps):0.00} ms per step");
            string output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_statistics"));
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "cost.txt"), report.ToString());
            Debug.Log("GRRP statistics cost:\n" + report);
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
            s_Overlay?.Dispose();
            s_Command?.Release();
            if (s_Profile != null)
                UnityEngine.Object.DestroyImmediate(s_Profile);
            if (s_Target != null)
            {
                s_Target.Release();
                UnityEngine.Object.DestroyImmediate(s_Target);
            }
        }
    }
}
