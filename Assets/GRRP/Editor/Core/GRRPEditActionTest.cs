using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    static class GRRPEditActionTest
    {
        static RenderTexture s_Target;
        static Camera s_Camera;
        static string s_Output;
        static StringBuilder s_Report;

        public static void Run()
        {
            s_Output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_edit_actions"));
            Directory.CreateDirectory(s_Output);
            s_Report = new StringBuilder();
            try
            {
                var scene = EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                Terrain terrain = Terrain.activeTerrains.FirstOrDefault();
                s_Camera = new GameObject("Edit Test Camera").AddComponent<Camera>();
                s_Camera.farClipPlane = 2000f;
                if (terrain != null)
                {
                    Vector3 center = terrain.GetPosition() + terrain.terrainData.size * 0.5f;
                    center.y = terrain.SampleHeight(center) + terrain.GetPosition().y + 6f;
                    s_Camera.transform.position = center;
                    s_Camera.transform.rotation = Quaternion.Euler(25f, 30f, 0f);
                }
                s_Target = new RenderTexture(960, 540, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                s_Target.Create();
                s_Camera.targetTexture = s_Target;
                s_Report.AppendLine("terrain: " + (terrain != null ? terrain.name : "none"));

                Capture("0_baseline", 240);

                string copy = "Assets/GRRPTest/_EditActionCopy.unity";
                EditorSceneManager.SaveScene(scene, copy, true);
                Capture("1_after_save", 2);
                Capture("1_after_save_settled", 60);
                AssetDatabase.DeleteAsset(copy);
                var asset = (GRRPAsset)GraphicsSettings.defaultRenderPipeline;
                foreach (var view in new[] { GRRPDebugView.Albedo, GRRPDebugView.Normals, GRRPDebugView.Shadows, GRRPDebugView.Materials })
                {
                    asset.debugView = view;
                    Capture("1_view_" + view, 3);
                }
                asset.debugView = GRRPDebugView.None;
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public;
                object world = GRRPPipeline.Current.World;
                object system = world.GetType().GetProperty("Terrain").GetValue(world);
                system.GetType().GetField("m_DataDirty", flags).SetValue(system, true);
                Capture("1_try_datadirty", 30);
                foreach (object entry in (System.Collections.IList)system.GetType().GetField("m_Entries", flags).GetValue(system))
                {
                    var materials = system.GetType().GetField("m_Materials", flags).GetValue(system);
                    materials.GetType().GetMethod("Refresh").Invoke(materials, new[] { entry.GetType().GetField("material").GetValue(entry) });
                }
                Capture("1_try_material_refresh", 30);

                Transform target = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None).First().transform;
                Undo.RecordObject(target, "Edit Test Move");
                target.position += Vector3.up * 0.01f;
                Undo.IncrementCurrentGroup();
                Capture("2_after_change", 2);
                Undo.PerformUndo();
                Capture("3_after_undo", 2);
                Capture("3_after_undo_settled", 60);

                if (terrain != null)
                {
                    Undo.RegisterCompleteObjectUndo(terrain.terrainData, "Edit Test Terrain");
                    terrain.terrainData.SetHeights(0, 0, terrain.terrainData.GetHeights(0, 0, 4, 4));
                    Undo.IncrementCurrentGroup();
                    Undo.PerformUndo();
                    Capture("4_after_terrain_undo", 2);
                    Capture("4_after_terrain_undo_settled", 60);
                }
            }
            catch (Exception e)
            {
                s_Report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(s_Output, "report.txt"), s_Report.ToString());
        }

        static string Describe(Texture t) => t == null ? (ReferenceEquals(t, null) ? "null" : "destroyed") : $"{t.name}#{t.GetInstanceID()}";

        static void DescribeTerrain(string label)
        {
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            object world = GRRPPipeline.Current?.World;
            object system = world?.GetType().GetProperty("Terrain")?.GetValue(world);
            var entries = system?.GetType().GetField("m_Entries", flags)?.GetValue(system) as System.Collections.IList;
            if (entries == null)
                return;
            foreach (object entry in entries)
            {
                var material = (Material)entry.GetType().GetField("material").GetValue(entry);
                var terrain = (Terrain)entry.GetType().GetField("terrain").GetValue(entry);
                var data = terrain.terrainData;
                s_Report.AppendLine($"  material={(material == null ? "null" : material.name)} slot={entry.GetType().GetField("materialSlot").GetValue(entry)} " +
                    $"control0={Describe(material != null ? material.GetTexture("_Control0") : null)} splat0={Describe(material != null ? material.GetTexture("_Splat0") : null)} " +
                    $"layers={material?.GetFloat("_LayerCount")} dataAlpha={string.Join(",", data.alphamapTextures.Select(Describe))} " +
                    $"dataLayers={data.terrainLayers.Length} drawHeightmap={terrain.drawHeightmap}");
            }
        }

        static void Capture(string label, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                GRRPPipeline.AdvanceFrame();
                s_Camera.Render();
                AsyncGPUReadback.WaitAllRequests();
                System.Threading.Thread.Sleep(5);
            }
            var previous = RenderTexture.active;
            RenderTexture.active = s_Target;
            var texture = new Texture2D(s_Target.width, s_Target.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, s_Target.width, s_Target.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            Color32[] pixels = texture.GetPixels32();
            double r = 0, g = 0, b = 0;
            int lower = pixels.Length / 3;
            for (int i = 0; i < lower; i++)
            {
                r += pixels[i].r;
                g += pixels[i].g;
                b += pixels[i].b;
            }
            File.WriteAllBytes(Path.Combine(s_Output, label + ".png"), texture.EncodeToPNG());
            DescribeTerrain(label);
            UnityEngine.Object.DestroyImmediate(texture);
            s_Report.AppendLine($"{label}: lower third mean rgb {r / lower:0.0} {g / lower:0.0} {b / lower:0.0}");
        }
    }
}
