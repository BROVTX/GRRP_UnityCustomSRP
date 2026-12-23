using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace GRRP.Editor
{
    // Measures many copies of one mesh drawn through GRRPInstanceBatch: registration time, frames
    // until the copies render, and the CPU time of a camera frame. Heavy: run it with no other
    // Unity instance open. Batch mode:
    //   Unity -batchmode -projectPath <GRRP> -executeMethod GRRP.Editor.GRRPInstancingPerfTest.Run -quit
    // The report goes to Logs/grrp_instancing.txt.
    static class GRRPInstancingPerfTest
    {
        static readonly int[] s_Counts = { 10000, 100000 };

        [MenuItem("Tools/GRRP/Tests/Instancing Performance", priority = 200)]
        public static void Run()
        {
            var report = new StringBuilder();
            RenderTexture target = null;
            try
            {
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                Terrain terrain = Terrain.activeTerrain;
                GameObject prefab = terrain != null ? terrain.terrainData.treePrototypes.Select(p => p.prefab).FirstOrDefault(p => p != null) : null;
                MeshRenderer source = prefab != null ? prefab.GetComponentInChildren<MeshRenderer>() : null;
                if (source == null || !source.TryGetComponent(out MeshFilter filter))
                    throw new InvalidOperationException("GRRPTest has no tree prototype to instance.");
                Mesh mesh = filter.sharedMesh;
                Material[] materials = source.sharedMaterials;
                report.AppendLine($"mesh {mesh.name}, {mesh.vertexCount} vertices");

                var camera = new GameObject("Instancing Test Camera").AddComponent<Camera>();
                camera.farClipPlane = 4000f;
                camera.transform.SetPositionAndRotation(new Vector3(0f, 60f, -200f), Quaternion.Euler(20f, 0f, 0f));
                target = new RenderTexture(1920, 1080, 0, GraphicsFormat.R8G8B8A8_SRGB);
                target.Create();
                camera.targetTexture = target;
                var owner = new GameObject("Instancing Test Owner");

                foreach (int count in s_Counts)
                {
                    var matrices = new List<Matrix4x4>(count);
                    int side = Mathf.CeilToInt(Mathf.Sqrt(count));
                    for (int i = 0; i < count; i++)
                        matrices.Add(Matrix4x4.TRS(new Vector3((i % side) * 6f - side * 3f, 0f, (i / side) * 6f),
                            Quaternion.Euler(0f, i * 37f % 360f, 0f), Vector3.one));

                    var register = System.Diagnostics.Stopwatch.StartNew();
                    var batch = new GRRPInstanceBatch(owner, mesh, materials, matrices);
                    Frame(camera);
                    double registerMs = register.Elapsed.TotalMilliseconds;
                    int frames = 1;
                    while (!batch.IsRendered && frames < 600)
                    {
                        Frame(camera);
                        frames++;
                    }
                    for (int i = 0; i < 30; i++)
                        Frame(camera);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    const int measured = 60;
                    for (int i = 0; i < measured; i++)
                        Frame(camera);
                    report.AppendLine($"{count} copies: register + first frame {registerMs:0.0} ms, rendered after {frames} frames, " +
                        $"{watch.Elapsed.TotalMilliseconds / measured:0.00} ms per frame (CPU, GPU waited)");
                    batch.Dispose();
                    Frame(camera);
                }
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            finally
            {
                if (target != null)
                {
                    RenderTexture.active = null;
                    foreach (var camera in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None))
                        if (camera.targetTexture == target)
                            camera.targetTexture = null;
                    target.Release();
                    UnityEngine.Object.DestroyImmediate(target);
                }
            }
            string path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_instancing.txt"));
            File.WriteAllText(path, report.ToString());
            Debug.Log("GRRP instancing test:\n" + report);
        }

        static void Frame(Camera camera)
        {
            GRRPPipeline.AdvanceFrame();
            camera.Render();
            var fence = new uint[1];
            GRRPPipeline.Current?.World.Clusters.Counters.GetData(fence, 0, 0, 1);
        }
    }
}
