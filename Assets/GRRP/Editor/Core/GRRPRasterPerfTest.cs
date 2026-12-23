using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Batchmode profile of geometry rendering in the test forest. Each feature is measured by A/B
    // alternation against the full frame; visible cluster counts come from the raster arguments.
    static class GRRPRasterPerfTest
    {
        static Camera s_Camera;
        static RenderTexture s_Target;
        static readonly uint[] s_Fence = new uint[1];
        static StringBuilder s_Report;
        static string s_Output;

        [StructLayout(LayoutKind.Sequential)]
        struct VisibleEntry
        {
            public uint instance;
            public uint cluster;
        }

        public static void Run()
        {
            s_Output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_raster_perf"));
            Directory.CreateDirectory(s_Output);
            s_Report = new StringBuilder();
            var asset = (GRRPAsset)GraphicsSettings.defaultRenderPipeline;
            string saved = JsonUtility.ToJson(asset);
            try
            {
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                string[] args = Environment.GetCommandLineArgs();
                bool triangleForest = args.Contains("-grrpForestTriangles");
                asset.geometry.softwareRaster = triangleForest ? SoftwareRasterMode.Off : SoftwareRasterMode.Auto;
                if (triangleForest)
                {
                    asset.geometry.occlusionCulling = true;
                    asset.foliage.cameraTriangleFoliageOnly = true;
                    s_Report.AppendLine("Triangle forest. Camera voxels off.");
                }
                if (args.Contains("-grrpHardwareVoxels"))
                    asset.foliage.softwareVoxelRaster = false;
                Terrain terrain = Terrain.activeTerrains.First();
                s_Report.AppendLine($"trees {terrain.terrainData.treeInstanceCount}, terrain {terrain.terrainData.size}, shadows {asset.shadows.technique}, triangle pixel error {asset.geometry.pixelError}, voxel pixel error {asset.foliage.voxelPixelError}, software triangle pixels {asset.geometry.softwareTrianglePixels}");

                var profile = ScriptableObject.CreateInstance<VolumeProfile>();
                profile.hideFlags = HideFlags.DontSave;
                var gi = profile.Add<GlobalIllumination>();
                var ao = profile.Add<AmbientOcclusion>();
                var volume = new GameObject("Raster Test Volume").AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 1000f;
                volume.sharedProfile = profile;

                s_Camera = new GameObject("Raster Test Camera").AddComponent<Camera>();
                s_Camera.farClipPlane = 3000f;
                s_Target = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;

                Vector3 size = terrain.terrainData.size, origin = terrain.GetPosition();
                TreeInstance[] trees = terrain.terrainData.treeInstances;
                Vector3 TreePosition(int i) => origin + Vector3.Scale(trees[i].position, size);
                Vector3 densest = TreePosition(0);
                int best = 0;
                for (int i = 0; i < trees.Length; i += Math.Max(1, trees.Length / 300))
                {
                    int near = 0;
                    for (int j = 0; j < trees.Length; j += Math.Max(1, trees.Length / 3000))
                        if ((TreePosition(j) - TreePosition(i)).sqrMagnitude < 40f * 40f)
                            near++;
                    if (near > best)
                    {
                        best = near;
                        densest = TreePosition(i);
                    }
                }
                Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
                for (int i = 0; i < trees.Length; i++)
                {
                    min = Vector3.Min(min, TreePosition(i));
                    max = Vector3.Max(max, TreePosition(i));
                }
                s_Report.AppendLine($"forest bounds {min} - {max}, densest {densest}");
                Vector3 eye = densest + new Vector3(2.5f, 0f, 1.5f);
                eye.y = terrain.SampleHeight(eye) + origin.y + 1.7f;
                Vector3 center = (min + max) * 0.5f;
                Vector3 edge = new Vector3(min.x, 0f, min.z);
                edge.y = terrain.SampleHeight(edge) + origin.y + 45f;
                Vector3 look = center - edge;
                look.y = 0f;
                var views = new (string name, Vector3 position, Quaternion rotation)[]
                {
                    ("eye", eye, Quaternion.Euler(3f, 35f, 0f)),
                    ("overview", edge, Quaternion.LookRotation(look) * Quaternion.Euler(15f, 0f, 0f))
                };

                foreach (var view in views)
                {
                    s_Report.AppendLine($"== view {view.name}");
                    s_Camera.transform.SetPositionAndRotation(view.position, view.rotation);
                    Settle();
                    if (triangleForest)
                    {
                        ProfileTriangleForest(asset, gi, view.name);
                        continue;
                    }
                    Save(view.name);
                    GRRPDebugView debug = asset.debugView;
                    SaveTriangleComparison(asset, view.name);
                    asset.debugView = GRRPDebugView.RasterPath;
                    Frames(5);
                    Save(view.name + "_raster_path");
                    asset.debugView = GRRPDebugView.Representation;
                    Frames(5);
                    Save(view.name + "_representation");
                    asset.debugView = GRRPDebugView.LodLevels;
                    Frames(5);
                    Save(view.name + "_lods");
                    asset.debugView = GRRPDebugView.Overdraw;
                    Frames(5);
                    Save(view.name + "_overdraw");
                    asset.foliage.softwareVoxelRaster = false;
                    Frames(5);
                    Save(view.name + "_overdraw_hardware_voxels");
                    asset.debugView = debug;
                    Frames(30);
                    Save(view.name + "_hardware_voxels");
                    asset.foliage.softwareVoxelRaster = true;
                    Frames(30);
                    ReportClusters(asset, gi, view.name);
                    if (Environment.GetCommandLineArgs().Contains("-grrpGIBias"))
                        SaveGIBias(gi, view.name);
                    float foliageOcclusion = asset.foliage.voxelOcclusionCoverage;
                    foreach (float coverage in new[] { 1f, 0.5f })
                    {
                        asset.foliage.voxelOcclusionCoverage = coverage;
                        Frames(5);
                        ReportClusters(asset, gi, $"{view.name}, foliage occlusion {coverage}");
                    }
                    asset.foliage.voxelOcclusionCoverage = foliageOcclusion;

                    Ablate("full frame (reference)", () => { }, () => { });
                    float impostorPixels = asset.geometry.impostorPixelSize;
                    if (impostorPixels > 0f)
                        Ablate("impostors off", () => asset.geometry.impostorPixelSize = 0f,
                            () => asset.geometry.impostorPixelSize = impostorPixels);
                    Ablate("software triangles off", () => asset.geometry.softwareRaster = SoftwareRasterMode.Off,
                        () => asset.geometry.softwareRaster = SoftwareRasterMode.Auto);
                    Ablate("hardware voxel raster", () => asset.foliage.softwareVoxelRaster = false, () => asset.foliage.softwareVoxelRaster = true);
                    Ablate("shadows off", () => asset.shadows.enabled = false, () => asset.shadows.enabled = true);
                    Ablate("GI off", () => gi.enabled.Override(false), () => gi.enabled.overrideState = false);
                    Ablate("AO off", () => ao.enabled.Override(false), () => ao.enabled.overrideState = false);
                    float occlusion = asset.foliage.voxelOcclusionCoverage;
                    Ablate("voxel occlusion culling off", () => asset.foliage.voxelOcclusionCulling = false, () => asset.foliage.voxelOcclusionCulling = true);
                    Ablate("foliage occlusion off", () => asset.foliage.voxelOcclusionCoverage = 1f, () => asset.foliage.voxelOcclusionCoverage = occlusion);
                    Ablate("voxel foliage off", () => asset.foliage.voxelFoliage = false, () => asset.foliage.voxelFoliage = true);
                    float pixelError = asset.geometry.pixelError;
                    Ablate($"pixel error x2 ({pixelError * 2f})", () => asset.geometry.pixelError = pixelError * 2f, () => asset.geometry.pixelError = pixelError);
                    Ablate("occlusion culling off", () => asset.geometry.occlusionCulling = false, () => asset.geometry.occlusionCulling = true);
                    Ablate("raster: skip opaque list", () => ClusterRenderer.DebugListMask = 0xEu, () => ClusterRenderer.DebugListMask = 0xFu);
                    Ablate("raster: skip voxel list", () => ClusterRenderer.DebugListMask = 0xBu, () => ClusterRenderer.DebugListMask = 0xFu);
                    Ablate("raster: skip all lists", () => ClusterRenderer.DebugListMask = 0u, () => ClusterRenderer.DebugListMask = 0xFu);
                    float voxelError = asset.foliage.voxelPixelError;
                    Ablate($"voxel pixel error x2 ({voxelError * 2f})", () => asset.foliage.voxelPixelError = voxelError * 2f, () => asset.foliage.voxelPixelError = voxelError);
                    Ablate("render scale 0.5", () => asset.quality.renderScale = 0.5f, () => asset.quality.renderScale = 1f);
                    Ablate("everything but raster off", () =>
                    {
                        asset.shadows.enabled = false;
                        gi.enabled.Override(false);
                        ao.enabled.Override(false);
                    }, () =>
                    {
                        asset.shadows.enabled = true;
                        gi.enabled.overrideState = false;
                        ao.enabled.overrideState = false;
                    });
                }
            }
            catch (Exception e)
            {
                s_Report.AppendLine("EXCEPTION: " + e);
            }
            JsonUtility.FromJsonOverwrite(saved, asset);
            File.WriteAllText(Path.Combine(s_Output, "report.txt"), s_Report.ToString());
        }

        static void Settle()
        {
            for (int i = 0; i < 600; i++)
            {
                Frames(1);
                if (i > 120 && !GRRPPipeline.Current.Streaming && GRRPPipeline.Current.PendingInstanceCount == 0)
                    break;
            }
            Frames(60);
        }

        static void ProfileTriangleForest(GRRPAsset asset, GlobalIllumination gi, string view)
        {
            float baseline = asset.geometry.pixelError;
            float coarser = Mathf.Min(8f, baseline * 2f);
            Save(view + "_triangle_forest_baseline");
            ReportClusters(asset, gi, view + " baseline", countTriangles: true);
            Ablate($"triangle pixel error {coarser}", () => asset.geometry.pixelError = coarser,
                () => asset.geometry.pixelError = baseline);
            asset.geometry.pixelError = coarser;
            Settle();
            Save(view + "_triangle_forest_coarser");
            ReportClusters(asset, gi, view + " coarser triangles", countTriangles: true);
            asset.geometry.pixelError = baseline;
        }

        // Main view only: shadows and effects off so the last raster arguments belong to the camera.
        // Saves the view with parts of the GI temporal filter disabled, to find which one changes
        // brightness. Every variant converges for 90 frames first.
        static void SaveGIBias(GlobalIllumination gi, string view)
        {
            var variants = new (string label, Action apply, Action revert)[]
            {
                ("gi_reference", () => { }, () => { }),
                ("gi_no_history", () => gi.temporalWeight.Override(0f), () => gi.temporalWeight.overrideState = false),
                ("gi_no_relaxed", () => gi.relaxedHistoryTolerance.Override(1f), () => gi.relaxedHistoryTolerance.overrideState = false),
                ("gi_no_clamp", () => gi.temporalClamp.Override(0f), () => gi.temporalClamp.overrideState = false),
                ("gi_no_cache", () => gi.irradianceCache.Override(false), () => gi.irradianceCache.overrideState = false),
                ("gi_no_miss_fill", () => gi.rayMissFallback.Override(false), () => gi.rayMissFallback.overrideState = false),
                ("gi_no_filter", () => gi.filterRadius.Override(0), () => gi.filterRadius.overrideState = false),
            };
            foreach (var variant in variants)
            {
                variant.apply();
                Frames(90);
                Save(view + "_" + variant.label);
                variant.revert();
            }
        }

        static void ReportClusters(GRRPAsset asset, GlobalIllumination gi, string label, bool countTriangles = false)
        {
            bool shadows = asset.shadows.enabled;
            bool giOverride = gi.enabled.overrideState;
            bool giEnabled = gi.enabled.value;
            asset.shadows.enabled = false;
            gi.enabled.Override(false);
            Frames(5);
            var world = GRRPPipeline.Current.World;
            var clusters = world.Clusters;
            var args = clusters.RasterArgs;
            var data = new uint[args.count];
            args.GetData(data);
            string[] names = { "hw opaque", "hw masked", "voxel", "terrain", "sw opaque", "sw masked", "impostor" };
            var line = new StringBuilder($"visible clusters ({label}):");
            long total = 0;
            var entries = countTriangles ? new VisibleEntry[4096] : null;
            for (int list = 0; list < ClusterRenderer.ListCount; list++)
            {
                uint Count(int pass)
                {
                    uint candidates = data[ClusterRenderer.RasterArgsOffset(pass, list) / 4 + 1];
                    if (list == ClusterRenderer.ListOpaque || list == ClusterRenderer.ListMasked)
                        return candidates + data[ClusterRenderer.FallbackArgsOffset(pass, list) / 4 + 1];
                    if (list == ClusterRenderer.ListSoftwareOpaque || list == ClusterRenderer.ListSoftwareMasked)
                        return candidates - data[ClusterRenderer.FallbackArgsOffset(pass, list - ClusterRenderer.ListSoftwareOpaque) / 4 + 1];
                    return candidates;
                }
                uint first = Count(0);
                uint second = Count(1);
                line.Append($" {names[list]} {first}+{second}");
                if (countTriangles && (list == ClusterRenderer.ListOpaque || list == ClusterRenderer.ListMasked))
                {
                    long Triangles(int pass)
                    {
                        int address = ClusterRenderer.RasterArgsOffset(pass, list) / 4;
                        int firstEntry = (int)data[address];
                        int count = (int)data[address + 1];
                        long sum = 0;
                        for (int i = 0; i < count; i += entries.Length)
                        {
                            int batch = Math.Min(entries.Length, count - i);
                            clusters.Visible.GetData(entries, 0, firstEntry + i, batch);
                            for (int j = 0; j < batch; j++)
                                sum += world.Geometry.TriangleCountOfCluster(entries[j].cluster);
                        }
                        return sum;
                    }
                    line.Append($" ({Triangles(0)}+{Triangles(1)} input tris)");
                }
                total += first + second;
            }
            line.Append($", total {total} clusters");
            s_Report.AppendLine(line.ToString());
            asset.shadows.enabled = shadows;
            gi.enabled.value = giEnabled;
            gi.enabled.overrideState = giOverride;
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

        static void SaveTriangleComparison(GRRPAsset asset, string name)
        {
            GRRPDebugView debug = asset.debugView;
            SoftwareRasterMode mode = asset.geometry.softwareRaster;
            // The representation view disables camera temporal jitter and identifies coverage
            // mismatches without differences from stochastic lighting or temporal history.
            asset.debugView = GRRPDebugView.Representation;
            Frames(5);
            Color32[] software = Save(name + "_sw_triangles", readPixels: true);
            asset.geometry.softwareRaster = SoftwareRasterMode.Off;
            Frames(5);
            Color32[] hardware = Save(name + "_hw_triangles", readPixels: true);
            asset.geometry.softwareRaster = mode;
            asset.debugView = debug;

            int changed = 0;
            for (int i = 0; i < software.Length; i++)
            {
                Color32 a = software[i], b = hardware[i];
                byte r = (byte)Math.Abs(a.r - b.r);
                byte g = (byte)Math.Abs(a.g - b.g);
                byte blue = (byte)Math.Abs(a.b - b.b);
                if ((r | g | blue) != 0)
                    changed++;
                software[i] = new Color32(r, g, blue, 255);
            }
            var difference = new Texture2D(s_Target.width, s_Target.height, TextureFormat.RGBA32, false);
            difference.SetPixels32(software);
            difference.Apply();
            WriteImage(name + "_triangles_diff", difference);
            UnityEngine.Object.DestroyImmediate(difference);
            s_Report.AppendLine($"{name} triangle comparison: {changed} of {software.Length} pixels differ");
        }

        static Color32[] Save(string name, bool readPixels = false)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = s_Target;
            var texture = new Texture2D(s_Target.width, s_Target.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, s_Target.width, s_Target.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            WriteImage(name, texture);
            Color32[] pixels = readPixels ? texture.GetPixels32() : null;
            UnityEngine.Object.DestroyImmediate(texture);
            return pixels;
        }

        static void WriteImage(string name, Texture2D texture)
        {
            File.WriteAllBytes(Path.Combine(s_Output, name + ".png"), texture.EncodeToPNG());
        }
    }
}
