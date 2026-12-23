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
    // Batchmode check of hardware ray tracing: bakes the forest, compares software and hardware
    // GI, shadow maps and ray traced shadows, and measures them with A/B alternation.
    static class GRRPRayTracingTest
    {
        static Camera s_Camera;
        static RenderTexture s_Target;
        static readonly uint[] s_Fence = new uint[1];
        static StringBuilder s_Report;
        static string s_Output;

        public static void Run()
        {
            s_Output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_ray_tracing"));
            Directory.CreateDirectory(s_Output);
            s_Report = new StringBuilder();
            var asset = (GRRPAsset)GraphicsSettings.defaultRenderPipeline;
            ShadowTechnique technique = asset.shadows.technique;
            GRRPDebugView debugView = asset.debugView;
            try
            {
                s_Report.AppendLine($"inline ray tracing: {SystemInfo.supportsInlineRayTracing}, device {SystemInfo.graphicsDeviceName}");
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                Terrain terrain = Terrain.activeTerrains.First();

                var sources = new List<(Mesh, Material[])>();
                foreach (var renderer in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                    if (renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null)
                        sources.Add((filter.sharedMesh, renderer.sharedMaterials));
                foreach (var prototype in terrain.terrainData.treePrototypes)
                    if (prototype.prefab != null)
                        foreach (var renderer in prototype.prefab.GetComponentsInChildren<MeshRenderer>())
                            if (renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null)
                                sources.Add((filter.sharedMesh, renderer.sharedMaterials));
                var bake = System.Diagnostics.Stopwatch.StartNew();
                RayTracingGeometryBaker.BakeMissing(sources);
                s_Report.AppendLine($"bake: {bake.Elapsed.TotalSeconds:0.0} s for {sources.Select(s => s.Item1).Distinct().Count()} meshes");

                var profile = ScriptableObject.CreateInstance<VolumeProfile>();
                profile.hideFlags = HideFlags.DontSave;
                var gi = profile.Add<GlobalIllumination>();
                var volume = new GameObject("RT Test Volume").AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 1000f;
                volume.sharedProfile = profile;

                s_Camera = new GameObject("RT Test Camera").AddComponent<Camera>();
                s_Camera.farClipPlane = 1500f;
                Vector3 position = new Vector3(50.5f, 0f, 50.9f);
                position.y = terrain.SampleHeight(position) + terrain.GetPosition().y + 1.7f;
                s_Camera.transform.position = position;
                s_Camera.transform.rotation = Quaternion.Euler(4f, 35f, 0f);
                s_Target = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;

                gi.tracing.Override(GlobalIlluminationTracing.Software);
                Frames(300);
                Save("software_gi");
                gi.tracing.Override(GlobalIlluminationTracing.Hardware);
                Frames(120);
                RayTracingScene scene = GRRPPipeline.Current.World.RayTracing;
                s_Report.AppendLine($"ray tracing scene: {scene.InstanceCount} instances, {scene.GeometryCount} geometries, {scene.MissingCount} missing");
                Save("hardware_gi");
                foreach (var view in new[] { GlobalIlluminationDebug.RayTracedHitNormals, GlobalIlluminationDebug.RayTracedHitAlbedo, GlobalIlluminationDebug.IndirectLighting })
                {
                    gi.debugView.Override(view);
                    Frames(30);
                    Save("hardware_" + view);
                }
                gi.debugView.overrideState = false;
                gi.tracing.Override(GlobalIlluminationTracing.Software);
                gi.debugView.Override(GlobalIlluminationDebug.IndirectLighting);
                Frames(60);
                Save("software_IndirectLighting");
                gi.debugView.Override(GlobalIlluminationDebug.RayTracedHitAlbedo);
                Frames(30);
                Save("software_RayTracedHitAlbedo");
                gi.debugView.overrideState = false;

                asset.shadows.technique = ShadowTechnique.RayTraced;
                Frames(60);
                Save("rt_shadows");
                asset.debugView = GRRPDebugView.Shadows;
                Frames(10);
                Save("rt_shadows_mask");
                asset.shadows.technique = technique;
                Frames(30);
                Save("map_shadows_mask");
                asset.debugView = debugView;

                Ablate("GI hardware (2 rays) vs software", () => gi.tracing.Override(GlobalIlluminationTracing.Hardware), () => gi.tracing.Override(GlobalIlluminationTracing.Software));
                gi.tracing.Override(GlobalIlluminationTracing.Hardware);
                Ablate("GI hardware 1 ray vs 2", () => gi.rayTracedRaysPerProbe.Override(1), () => gi.rayTracedRaysPerProbe.overrideState = false);
                Ablate("GI hardware 8 rays vs 2", () => gi.rayTracedRaysPerProbe.Override(8), () => gi.rayTracedRaysPerProbe.overrideState = false);
                Ablate("GI hardware off", () => gi.enabled.Override(false), () => gi.enabled.overrideState = false);
                gi.tracing.Override(GlobalIlluminationTracing.Software);
                Ablate("GI software off", () => gi.enabled.Override(false), () => gi.enabled.overrideState = false);
                Ablate("shadows ray traced (1 ray) vs maps", () => asset.shadows.technique = ShadowTechnique.RayTraced, () => asset.shadows.technique = technique);
                asset.shadows.technique = ShadowTechnique.RayTraced;
                int samples = asset.shadows.rayTracedSamples;
                Ablate("shadows ray traced 4 rays vs 1", () => asset.shadows.rayTracedSamples = 4, () => asset.shadows.rayTracedSamples = samples);
                asset.shadows.technique = technique;
            }
            catch (Exception e)
            {
                s_Report.AppendLine("EXCEPTION: " + e);
            }
            asset.shadows.technique = technique;
            asset.debugView = debugView;
            File.WriteAllText(Path.Combine(s_Output, "report.txt"), s_Report.ToString());
        }

        static void Ablate(string label, Action apply, Action revert)
        {
            var deltas = new List<double>();
            double variant = 0, baseline = 0;
            for (int round = 0; round < 4; round++)
            {
                Frames(10);
                baseline = Measure(30);
                apply();
                Frames(20);
                variant = Measure(30);
                revert();
                deltas.Add(variant - baseline);
            }
            deltas.Sort();
            s_Report.AppendLine($"{label}: {variant:0.00} ms vs {baseline:0.00} ms, delta {0.5 * (deltas[1] + deltas[2]):+0.00;-0.00} ms");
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

        static double Measure(int frames)
        {
            GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int f = 0; f < frames; f++)
            {
                GRRPPipeline.AdvanceFrame();
                s_Camera.Render();
            }
            GRRPPipeline.Current.World.Clusters.Counters.GetData(s_Fence, 0, 0, 1);
            return watch.Elapsed.TotalMilliseconds / frames;
        }

        static void Save(string name)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = s_Target;
            var texture = new Texture2D(s_Target.width, s_Target.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, s_Target.width, s_Target.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(Path.Combine(s_Output, name + ".png"), texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}
