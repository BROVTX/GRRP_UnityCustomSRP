using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    static class GRRPGIPerfTest
    {
        static readonly string[] s_Samplers =
        {
            "GRRP Global Illumination Trace", "GRRP Global Illumination Temporal", "GRRP Global Illumination Atrous",
            "GRRP Global Illumination Compose Clipmaps", "GRRP Terrain Trace Data"
        };

        static Camera s_Camera;
        static RenderTexture s_Target;
        static readonly uint[] s_Fence = new uint[1];
        static readonly Dictionary<string, UnityEngine.Profiling.Recorder> s_Recorders = new Dictionary<string, UnityEngine.Profiling.Recorder>();

        public static void Run()
        {
            string output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_gi_perf"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            var asset = (GRRPAsset)GraphicsSettings.defaultRenderPipeline;
            GlobalIllumination gi = null;
            try
            {
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                var profile = ScriptableObject.CreateInstance<VolumeProfile>();
                profile.hideFlags = HideFlags.DontSave;
                gi = profile.Add<GlobalIllumination>();
                var volume = new GameObject("GI Perf Volume").AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 1000f;
                volume.sharedProfile = profile;
                foreach (var name in s_Samplers)
                {
                    var recorder = UnityEngine.Profiling.Recorder.Get(name);
                    recorder.enabled = true;
                    s_Recorders[name] = recorder;
                }

                Terrain terrain = Terrain.activeTerrains.First();
                TerrainData data = terrain.terrainData;
                TreeInstance[] trees = data.treeInstances;
                Vector3 origin = terrain.GetPosition();
                Vector3 Tree(int i) => origin + Vector3.Scale(trees[i].position, data.size);
                Vector3 center = Tree(0);
                int best = 0;
                for (int i = 0; i < trees.Length; i += Math.Max(1, trees.Length / 400))
                {
                    int near = 0;
                    Vector3 p = Tree(i);
                    for (int j = 0; j < trees.Length; j += Math.Max(1, trees.Length / 2000))
                        if ((Tree(j) - p).sqrMagnitude < 30f * 30f)
                            near++;
                    if (near > best)
                    {
                        best = near;
                        center = p;
                    }
                }
                center += new Vector3(2.5f, 0f, 1.5f);
                center.y = terrain.SampleHeight(center) + origin.y + 1.7f;
                report.AppendLine($"trees {trees.Length}, prototypes {data.treePrototypes.Length}, camera {center}");

                s_Camera = new GameObject("GI Perf Camera").AddComponent<Camera>();
                s_Camera.farClipPlane = 1500f;
                s_Camera.transform.position = center;
                s_Camera.transform.rotation = Quaternion.Euler(4f, 35f, 0f);
                s_Target = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;

                Frames(400);
                gi.enabled.Override(false);
                Frames(20);
                double off = Measure(60, null);
                report.AppendLine($"GI off: {off:0.00} ms/frame");
                gi.enabled.Override(true);
                Frames(60);
                var stages = new Dictionary<string, double>();
                double on = Measure(60, stages);
                report.AppendLine($"GI on static: {on:0.00} ms/frame (+{on - off:0.00})");
                foreach (var pair in stages)
                    report.AppendLine($"  {pair.Key}: gpu {pair.Value:0.000} ms");
                Save(Path.Combine(output, "forest_gi.png"));

                report.AppendLine($"surfaces {SceneTracing.FieldSurfaces}, static prepare cpu: scene {SceneTracing.FieldMilliseconds:0.00} ms, clipmaps {SceneTracing.ClipmapMilliseconds:0.00} ms");

                var moving = new List<double>();
                var prepare = new List<(double scene, double clip)>();
                Vector3 start = s_Camera.transform.position;
                for (int f = 0; f < 160; f++)
                {
                    s_Camera.transform.position = start + new Vector3(f * 0.6f, 0f, f * 0.25f);
                    s_Camera.transform.rotation = Quaternion.Euler(4f, 35f + Mathf.Sin(f * 0.05f) * 30f, 0f);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GRRPPipeline.AdvanceFrame();
                    s_Camera.Render();
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                    moving.Add(watch.Elapsed.TotalMilliseconds);
                    prepare.Add((SceneTracing.FieldMilliseconds, SceneTracing.ClipmapMilliseconds));
                    if (SceneTracing.FieldMilliseconds > 10)
                        report.AppendLine($"  spike frame {f}: collect {MeshDistanceField.PhaseMilliseconds[0]:0.0} lods+atlas {MeshDistanceField.PhaseMilliseconds[1]:0.0} build {MeshDistanceField.PhaseMilliseconds[2]:0.0} total {SceneTracing.FieldMilliseconds:0.0}");
                }
                var spikes = prepare.Where(p => p.scene + p.clip > 2).ToList();
                moving.Sort();
                report.AppendLine($"GI on moving: median {moving[80]:0.00} ms, p95 {moving[152]:0.00} ms, max {moving[159]:0.00} ms; " +
                    $"prepare spikes {spikes.Count}, worst scene {prepare.Max(p => p.scene):0.0} ms, worst clipmaps {prepare.Max(p => p.clip):0.0} ms, mean {prepare.Average(p => p.scene + p.clip):0.00} ms");
                s_Camera.transform.position = start;
                s_Camera.transform.rotation = Quaternion.Euler(4f, 35f, 0f);
                Frames(60);

                var movers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None)
                    .Where(r => r.enabled && r.gameObject.activeInHierarchy).Take(20).Select(r => r.transform).ToArray();
                var anchors = movers.Select(m => m.position).ToArray();
                var objectFrames = new List<double>();
                double objectScene = 0, objectClip = 0, worstObject = 0;
                for (int f = 0; f < 90; f++)
                {
                    for (int i = 0; i < movers.Length; i++)
                        movers[i].position = anchors[i] + new Vector3(Mathf.Sin(f * 0.1f + i), 0f, 0f) * 0.5f;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GRRPPipeline.AdvanceFrame();
                    s_Camera.Render();
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                    objectFrames.Add(watch.Elapsed.TotalMilliseconds);
                    objectScene += SceneTracing.FieldMilliseconds;
                    objectClip += SceneTracing.ClipmapMilliseconds;
                    worstObject = Math.Max(worstObject, SceneTracing.FieldMilliseconds + SceneTracing.ClipmapMilliseconds);
                }
                for (int i = 0; i < movers.Length; i++)
                    movers[i].position = anchors[i];
                objectFrames.Sort();
                report.AppendLine($"{movers.Length} moving renderers: median frame {objectFrames[45]:0.00} ms, prepare mean scene {objectScene / 90:0.00} ms clipmaps {objectClip / 90:0.00} ms, worst {worstObject:0.00} ms");
                gi.enabled.Override(false);
                Frames(10);
                objectFrames.Clear();
                for (int f = 0; f < 90; f++)
                {
                    for (int i = 0; i < movers.Length; i++)
                        movers[i].position = anchors[i] + new Vector3(Mathf.Sin(f * 0.1f + i), 0f, 0f) * 0.5f;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GRRPPipeline.AdvanceFrame();
                    s_Camera.Render();
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                    objectFrames.Add(watch.Elapsed.TotalMilliseconds);
                }
                for (int i = 0; i < movers.Length; i++)
                    movers[i].position = anchors[i];
                objectFrames.Sort();
                report.AppendLine($"same movement with GI off: median frame {objectFrames[45]:0.00} ms; movers: {string.Join(", ", movers.Take(5).Select(m => m.name + " " + m.GetComponent<Renderer>().bounds.size.magnitude.ToString("0.0")))}");
                gi.enabled.Override(true);
                Frames(30);

                void Ablate(string label, Action apply, Action revert)
                {
                    var deltas = new List<double>();
                    double variant = 0;
                    for (int round = 0; round < 4; round++)
                    {
                        Frames(10);
                        double baseTime = Measure(30, null);
                        apply();
                        Frames(20);
                        variant = Measure(30, null);
                        revert();
                        deltas.Add(variant - baseTime);
                    }
                    deltas.Sort();
                    report.AppendLine($"{label}: {variant:0.00} ms/frame, delta vs current {0.5 * (deltas[1] + deltas[2]):+0.00;-0.00} ms");
                }
                Ablate("GI off", () => gi.enabled.Override(false), () => gi.enabled.Override(true));
                Ablate("skip trace dispatch", () => GlobalIlluminationEffect.SkipTrace = true, () => GlobalIlluminationEffect.SkipTrace = false);
                foreach (var (mask, label) in new[] { (1, "no secondary rays"), (2, "no terrain"), (4, "no screen trace"), (8, "no mesh fields"), (16, "no clipmaps"), (8 | 16, "no fields at all"), (1 | 2 | 4 | 8 | 16, "no traces at all"), (256, "mesh traversal without marching") })
                    Ablate("mask " + label, () => GlobalIlluminationEffect.DebugMask = mask, () => GlobalIlluminationEffect.DebugMask = 0);
                Ablate("mesh trace 16 (old)", () => gi.meshTraceDistance.Override(16f), () => gi.meshTraceDistance.overrideState = false);
                Ablate("mesh trace 1", () => gi.meshTraceDistance.Override(1f), () => gi.meshTraceDistance.overrideState = false);
                Ablate("1 ray per probe", () => gi.raysPerProbe.Override(1), () => gi.raysPerProbe.overrideState = false);
                Ablate("pixel spacing 8", () => gi.pixelSpacing.Override(8), () => gi.pixelSpacing.overrideState = false);
                Ablate("pixel spacing 4", () => gi.pixelSpacing.Override(4), () => gi.pixelSpacing.overrideState = false);
                Ablate("pixel spacing 2", () => gi.pixelSpacing.Override(2), () => gi.pixelSpacing.overrideState = false);
                gi.pixelSpacing.Override(8);
                Frames(5);
                report.AppendLine($"probe grid at spacing 8: {GlobalIlluminationEffect.LastProbeGrid}");
                gi.pixelSpacing.overrideState = false;
                Frames(5);
                report.AppendLine($"probe grid at default: {GlobalIlluminationEffect.LastProbeGrid}");
                gi.debugView.Override(GlobalIlluminationDebug.IndirectLighting);
                Frames(60);
                Save(Path.Combine(output, "forest_indirect.png"));
                gi.meshTraceDistance.Override(16f);
                Frames(60);
                Save(Path.Combine(output, "forest_indirect_mesh16.png"));
                gi.meshTraceDistance.overrideState = false;
                gi.debugView.overrideState = false;
                Frames(30);
                gi.enabled.Override(false);
                s_Target.Release();
                s_Target.width = 960;
                s_Target.height = 540;
                s_Target.Create();
                Frames(30);
                double offHalf = Measure(40, null);
                gi.enabled.Override(true);
                Frames(60);
                report.AppendLine($"half resolution: GI off {offHalf:0.00} ms, GI on {Measure(40, null):0.00} ms");
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        static void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                GRRPPipeline.AdvanceFrame();
                s_Camera.Render();
                GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                AsyncGPUReadback.WaitAllRequests();
            }
        }

        static double Measure(int frames, Dictionary<string, double> stages)
        {
            var samples = new List<double>();
            for (int batch = 0; batch < 3; batch++)
            {
                GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int f = 0; f < frames; f++)
                {
                    GRRPPipeline.AdvanceFrame();
                    s_Camera.Render();
                }
                GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
                samples.Add(watch.Elapsed.TotalMilliseconds / frames);
            }
            samples.Sort();
            return samples[1];
        }

        static void Save(string path)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = s_Target;
            var texture = new Texture2D(s_Target.width, s_Target.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, s_Target.width, s_Target.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(path, texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}
