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
    public static class GRRPValidation
    {
        const string ValidationFolder = "Assets/GRRPValidation";
        const string SampleFolder = "Assets/GRRPSample";
        static string TestFolder = ValidationFolder;

        static string Argument(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name)
                    return args[i + 1];
            return fallback;
        }

        static void EnsureFolder(string path)
        {
            if (!AssetDatabase.IsValidFolder(path))
                AssetDatabase.CreateFolder(Path.GetDirectoryName(path).Replace('\\', '/'), Path.GetFileName(path));
        }

        static Material CreateMaterial(string name, Color color, float smoothness, float metallic, Texture texture = null, bool clip = false, bool foliage = false)
        {
            string path = $"{TestFolder}/{name}.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("GRRP/Lit"));
                AssetDatabase.CreateAsset(material, path);
            }
            material.SetColor("_BaseColor", color);
            material.SetFloat("_Smoothness", smoothness);
            material.SetFloat("_Metallic", metallic);
            if (texture != null)
                material.SetTexture("_BaseMap", texture);
            material.SetFloat("_AlphaClip", clip ? 1f : 0f);
            material.SetFloat("_Cull", clip ? 0f : 2f);
            material.SetFloat("_Foliage", foliage ? 1f : 0f);
            material.SetFloat("_VoxelDistance", 25f);
            LitShaderGUI.UpdateKeywords(material);
            EditorUtility.SetDirty(material);
            return material;
        }

        static Mesh CreateSphereMesh(string name, int segments)
        {
            string path = $"{TestFolder}/{name}.asset";
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh != null)
                return mesh;
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tangents = new List<Vector4>();
            var indices = new List<int>();
            int rings = segments / 2;
            for (int r = 0; r <= rings; r++)
            {
                float v = (float)r / rings;
                float theta = v * Mathf.PI;
                for (int s = 0; s <= segments; s++)
                {
                    float u = (float)s / segments;
                    float phi = u * Mathf.PI * 2f;
                    var n = new Vector3(Mathf.Sin(theta) * Mathf.Cos(phi), Mathf.Cos(theta), Mathf.Sin(theta) * Mathf.Sin(phi));
                    float bump = 1f + 0.04f * Mathf.Sin(phi * 9f) * Mathf.Sin(theta * 7f);
                    vertices.Add(n * 0.5f * bump);
                    normals.Add(n);
                    uvs.Add(new Vector2(u * 4f, v * 2f));
                    tangents.Add(new Vector4(-Mathf.Sin(phi), 0f, Mathf.Cos(phi), 1f));
                }
            }
            int stride = segments + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < segments; s++)
                {
                    int a = r * stride + s, b = a + 1, c = a + stride, d = c + 1;
                    indices.Add(a); indices.Add(b); indices.Add(c);
                    indices.Add(b); indices.Add(d); indices.Add(c);
                }
            }
            mesh = new Mesh { name = name, indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTangents(tangents);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }

        static Mesh CreateFoliageMesh(string name, int cards)
        {
            string path = $"{TestFolder}/{name}.asset";
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh != null)
                return mesh;
            var random = new System.Random(7);
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var indices = new List<int>();
            for (int i = 0; i < cards; i++)
            {
                Vector3 center = UnityEngine.Random.insideUnitSphere;
                center = new Vector3((float)(random.NextDouble() * 2 - 1), (float)(random.NextDouble() * 2 - 1), (float)(random.NextDouble() * 2 - 1));
                if (center.sqrMagnitude > 1f)
                    center = center.normalized * (float)random.NextDouble();
                center = new Vector3(center.x * 2f, center.y * 1.6f + 3f, center.z * 2f);
                var rotation = Quaternion.Euler((float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f, 0f);
                Vector3 right = rotation * Vector3.right * 0.25f;
                Vector3 up = rotation * Vector3.up * 0.25f;
                Vector3 normal = rotation * Vector3.forward;
                int start = vertices.Count;
                vertices.Add(center - right - up);
                vertices.Add(center + right - up);
                vertices.Add(center + right + up);
                vertices.Add(center - right + up);
                for (int k = 0; k < 4; k++)
                    normals.Add(normal);
                uvs.Add(new Vector2(0, 0));
                uvs.Add(new Vector2(1, 0));
                uvs.Add(new Vector2(1, 1));
                uvs.Add(new Vector2(0, 1));
                indices.Add(start); indices.Add(start + 2); indices.Add(start + 1);
                indices.Add(start); indices.Add(start + 3); indices.Add(start + 2);
            }
            int trunkStart = vertices.Count;
            for (int s = 0; s <= 12; s++)
            {
                float a = s / 12f * Mathf.PI * 2f;
                var n = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                vertices.Add(n * 0.15f);
                vertices.Add(n * 0.08f + Vector3.up * 3.2f);
                normals.Add(n);
                normals.Add(n);
                uvs.Add(new Vector2(s / 12f, 0f));
                uvs.Add(new Vector2(s / 12f, 1f));
            }
            var trunkIndices = new List<int>();
            for (int s = 0; s < 12; s++)
            {
                int a = trunkStart + s * 2;
                trunkIndices.Add(a); trunkIndices.Add(a + 1); trunkIndices.Add(a + 2);
                trunkIndices.Add(a + 1); trunkIndices.Add(a + 3); trunkIndices.Add(a + 2);
            }
            mesh = new Mesh { name = name, indexFormat = UnityEngine.Rendering.IndexFormat.UInt32, subMeshCount = 2 };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(indices, 0);
            mesh.SetTriangles(trunkIndices, 1);
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }

        static Texture2D CreateLeafTexture()
        {
            string path = $"{TestFolder}/Leaf.png";
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (texture != null)
                return texture;
            var pixels = new Color32[256 * 256];
            for (int y = 0; y < 256; y++)
            {
                for (int x = 0; x < 256; x++)
                {
                    float u = (x + 0.5f) / 256f * 2f - 1f;
                    float v = (y + 0.5f) / 256f * 2f - 1f;
                    float leaf = 1f - (u * u / 0.35f + v * v);
                    float vein = Mathf.Abs(u) < 0.03f ? 0.7f : 1f;
                    byte alpha = (byte)(leaf > 0f ? 255 : 0);
                    pixels[y * 256 + x] = new Color32((byte)(70 * vein), (byte)(140 * vein), (byte)(40 * vein), alpha);
                }
            }
            var temp = new Texture2D(256, 256, TextureFormat.RGBA32, false);
            temp.SetPixels32(pixels);
            temp.Apply();
            File.WriteAllBytes(path, temp.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(temp);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.alphaIsTransparency = true;
            importer.mipmapEnabled = true;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        [MenuItem("Tools/GRRP/Create Test Scene", priority = 100)]
        public static void CreateTestScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;
            TestFolder = SampleFolder;
            try
            {
                BuildScene(Argument("-grrpInstances", "12"));
                EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), AssetDatabase.GenerateUniqueAssetPath($"{SampleFolder}/GRRP Sample.unity"));
            }
            finally
            {
                TestFolder = ValidationFolder;
            }
        }

        static GameObject BuildScene(string gridArgument)
        {
            EnsureFolder(TestFolder);
            GRRPProjectSetup.EnsureSetup(false);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            Material ground = CreateMaterial("Ground", new Color(0.45f, 0.43f, 0.4f), 0.35f, 0f);
            Material red = CreateMaterial("Red", new Color(0.8f, 0.12f, 0.08f), 0.6f, 0f);
            Material gold = CreateMaterial("Gold", new Color(1f, 0.78f, 0.34f), 0.85f, 1f);
            Material white = CreateMaterial("White", new Color(0.85f, 0.85f, 0.85f), 0.4f, 0f);
            Material leaves = CreateMaterial("Leaves", Color.white, 0.3f, 0f, CreateLeafTexture(), true, true);
            Material bark = CreateMaterial("Bark", new Color(0.3f, 0.2f, 0.12f), 0.2f, 0f, null, false, true);

            var plane = GameObject.CreatePrimitive(PrimitiveType.Plane);
            plane.name = "Ground";
            plane.transform.localScale = new Vector3(20f, 1f, 20f);
            plane.GetComponent<MeshRenderer>().sharedMaterial = ground;

            Mesh sphere = CreateSphereMesh("HighPolySphere", 360);
            Mesh tree = CreateFoliageMesh("TestTree", 12000);
            int grid = Mathf.Max(1, int.Parse(gridArgument));
            var root = new GameObject("Spheres");
            for (int z = 0; z < grid; z++)
            {
                for (int x = 0; x < grid; x++)
                {
                    var go = new GameObject($"Sphere {x}_{z}");
                    go.transform.SetParent(root.transform);
                    go.transform.position = new Vector3((x - grid * 0.5f) * 2.2f, 1f, z * 2.2f + 2f);
                    go.transform.localScale = Vector3.one * 1.6f;
                    go.AddComponent<MeshFilter>().sharedMesh = sphere;
                    go.AddComponent<MeshRenderer>().sharedMaterial = (x + z) % 3 == 0 ? gold : (x + z) % 3 == 1 ? red : white;
                }
            }

            var forest = new GameObject("Trees");
            for (int i = 0; i < 40; i++)
            {
                var go = new GameObject($"Tree {i}");
                go.transform.SetParent(forest.transform);
                float angle = i * 2.399f;
                float radius = 18f + (i % 7) * 6f;
                go.transform.position = new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius + 20f);
                go.AddComponent<MeshFilter>().sharedMesh = tree;
                go.AddComponent<MeshRenderer>().sharedMaterials = new[] { leaves, bark };
            }

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Legacy Cube";
            cube.transform.position = new Vector3(-4f, 0.75f, -1f);
            cube.transform.localScale = Vector3.one * 1.5f;
            cube.GetComponent<MeshRenderer>().sharedMaterial = red;

            var light = new GameObject("Sun").AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 3f;
            light.color = new Color(1f, 0.95f, 0.88f);
            light.shadows = LightShadows.Soft;
            light.transform.rotation = Quaternion.Euler(42f, -35f, 0f);
            RenderSettings.sun = light;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.45f, 0.55f, 0.75f);
            RenderSettings.ambientEquatorColor = new Color(0.35f, 0.35f, 0.33f);
            RenderSettings.ambientGroundColor = new Color(0.18f, 0.16f, 0.14f);

            var point = new GameObject("Point Light").AddComponent<Light>();
            point.type = LightType.Point;
            point.range = 8f;
            point.intensity = 6f;
            point.color = new Color(1f, 0.5f, 0.2f);
            point.transform.position = new Vector3(2f, 2f, 0f);

            var camera = new GameObject("Main Camera").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.transform.position = new Vector3(0f, 4.5f, -9f);
            camera.transform.rotation = Quaternion.Euler(18f, 0f, 0f);
            camera.farClipPlane = 500f;
            camera.clearFlags = CameraClearFlags.Skybox;
            camera.gameObject.AddComponent<GRRPCamera>();

            var volume = new GameObject("Global Volume").AddComponent<Volume>();
            volume.isGlobal = true;

            AssetDatabase.SaveAssets();
            return camera.gameObject;
        }

        public static void ImportReport()
        {
            var report = new StringBuilder();
            foreach (string guid in AssetDatabase.FindAssets("glob:\"*.usd\"", new[] { "Assets/Models" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var filter = model != null ? model.GetComponent<MeshFilter>() : null;
                var renderer = model != null ? model.GetComponent<MeshRenderer>() : null;
                string materials = renderer != null ? string.Join(", ", System.Linq.Enumerable.Select(renderer.sharedMaterials, m => m != null ? m.name : "null")) : "-";
                report.AppendLine($"{Path.GetFileName(path)}: " + (filter != null && filter.sharedMesh != null
                    ? $"{filter.sharedMesh.vertexCount} vertices, {filter.sharedMesh.subMeshCount} submeshes [{materials}]"
                    : "no mesh"));
            }
            File.WriteAllText(Path.Combine(Argument("-grrpOutput", "Logs"), "import.txt"), report.ToString());
        }

        public static void ResizeTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_resize"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            GRRPProjectSetup.EnsureSetup(true);
            GameObject cameraObject = BuildScene(Argument("-grrpInstances", "12"));
            var camera = cameraObject.GetComponent<Camera>();
            if (Argument("-grrpHeavy", "0") == "1")
            {
                var model = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_B.usd");
                for (int i = 0; i < 5; i++)
                {
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    tree.transform.position = new Vector3(-6f + i * 3f, 0f, 3f + (i % 2) * 2f);
                }
                camera.transform.position = new Vector3(0f, 3f, -8f);
                camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);
            }
            GeometryBaker.BakeScene();
            foreach (var size in new[] { new Vector2Int(1280, 720), new Vector2Int(1920, 1080), new Vector2Int(2560, 1440), new Vector2Int(1280, 720) })
            {
                var rt = new RenderTexture(size.x, size.y, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                RenderFrames(camera, 30, null);
                report.AppendLine($"{size.x}x{size.y}: ok");
                File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
                camera.targetTexture = null;
                rt.Release();
            }
        }

        public static void PerfTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_perf"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                GameObject cameraObject = BuildScene("12");
                var camera = cameraObject.GetComponent<Camera>();
                var model = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_B.usd");
                for (int i = 0; i < 5; i++)
                {
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    tree.transform.position = new Vector3(-6f + i * 3f, 0f, 3f + (i % 2) * 2f);
                }
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                camera.transform.position = new Vector3(0f, 3f, -8f);
                camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);
                RenderFrames(camera, 120, null);

                var fence = new uint[1];
                double Measure(int frames)
                {
                    var timings = new List<double>();
                    for (int f = 0; f < frames; f++)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        GRRPPipeline.AdvanceFrame();
                        camera.Render();
                        GRRPPipeline.Current.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                        timings.Add(watch.Elapsed.TotalMilliseconds);
                    }
                    timings.Sort();
                    return timings[frames / 2];
                }
                Measure(30);
                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                bool shadowsEnabled = asset.shadows.enabled;
                int cascades = asset.shadows.cascadeCount;
                asset.shadows.enabled = false;
                Measure(10);
                report.AppendLine($"shadows off: {Measure(60):0.00} ms");
                asset.shadows.enabled = true;
                foreach (bool stagger in new[] { false, true })
                    foreach (int count in new[] { 2, 4 })
                    {
                        asset.shadows.staggerFarCascades = stagger;
                        asset.shadows.cascadeCount = count;
                        Measure(10);
                        report.AppendLine($"shadows {count} cascades stagger={stagger}: {Measure(60):0.00} ms");
                    }
                asset.shadows.staggerFarCascades = true;
                asset.shadows.cascadeCount = 4;
                asset.shadows.enabled = false;
                Measure(10);
                double baseline = Measure(40);
                asset.shadows.enabled = true;
                ShadowCascadeFit fit = asset.shadows.cascadeFit;
                foreach (var mode in new[] { ShadowCascadeFit.ViewFrustum, ShadowCascadeFit.CameraCentered })
                {
                    asset.shadows.cascadeFit = mode;
                    Measure(10);
                    report.AppendLine($"fit={mode} static camera: shadow cost {Measure(40) - baseline:0.00} ms");
                    var timings = new List<double>();
                    Vector3 start = camera.transform.position;
                    for (int f = 0; f < 80; f++)
                    {
                        camera.transform.rotation = Quaternion.Euler(8f, Mathf.Sin(f * 0.08f) * 25f, 0f);
                        camera.transform.position = start + new Vector3(f * 0.02f, 0f, 0f);
                        timings.Add(Measure(1));
                    }
                    timings.Sort();
                    report.AppendLine($"fit={mode} moving camera: shadow cost {timings[40] - baseline:0.00} ms");
                    camera.transform.position = start;
                    camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);
                }
                asset.shadows.cascadeFit = fit;
                asset.shadows.enabled = shadowsEnabled;
                asset.shadows.cascadeCount = cascades;
                Save(rt, Path.Combine(output, "perf.png"));
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void VirtualShadowTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_vsm"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
            ShadowTechnique technique = asset.shadows.technique;
            GRRPDebugView debugView = asset.debugView;
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                CheckShaders(report);
                GameObject cameraObject = BuildScene("12");
                var camera = cameraObject.GetComponent<Camera>();
                var model = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_B.usd");
                var trees = new List<GameObject>();
                for (int i = 0; i < 5; i++)
                {
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    tree.transform.position = new Vector3(-6f + i * 3f, 0f, 3f + (i % 2) * 2f);
                    trees.Add(tree);
                }
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                camera.transform.position = new Vector3(0f, 3f, -8f);
                camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);

                var fence = new uint[1];
                var counters = new uint[16];
                double Measure(int frames)
                {
                    var timings = new List<double>();
                    for (int f = 0; f < frames; f++)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        GRRPPipeline.AdvanceFrame();
                        camera.Render();
                        GRRPPipeline.Current.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                        timings.Add(watch.Elapsed.TotalMilliseconds);
                    }
                    timings.Sort();
                    return timings[frames / 2];
                }
                ShadowRenderer Shadows() => GRRPPipeline.Current.GetCameraRenderer(camera).Shadows;
                void ReportPages(string label)
                {
                    VirtualShadowMap vsm = Shadows().Virtual;
                    if (!Shadows().VirtualActive || vsm == null)
                    {
                        report.AppendLine($"{label}: virtual shadows inactive");
                        return;
                    }
                    vsm.Counters.GetData(counters);
                    uint dirty = counters[VirtualShadowMap.DirtyPagesCounter];
                    uint incomplete = counters[VirtualShadowMap.IncompletePagesCounter];
                    report.AppendLine($"{label}: updated={vsm.UpdatedThisFrame} invalidations={vsm.LastInvalidations} levels={vsm.LevelCount} " +
                        $"requested={counters[VirtualShadowMap.RequestedPagesCounter]} rendered={dirty - incomplete} incomplete={incomplete} " +
                        $"failed={counters[VirtualShadowMap.FailedAllocationsCounter]} free={counters[0]} pool={vsm.PoolPages}");
                }

                asset.shadows.technique = ShadowTechnique.CascadedShadowMaps;
                RenderFrames(camera, 90, null);
                Save(rt, Path.Combine(output, "csm.png"));
                Color32[] csm = Capture(rt);

                asset.shadows.technique = ShadowTechnique.VirtualShadowMaps;
                RenderFrames(camera, 1, null);
                ReportPages("first frame");
                RenderFrames(camera, 60, report);
                ReportPages("settled");
                Save(rt, Path.Combine(output, "vsm.png"));
                Color32[] vsmPixels = Capture(rt);
                double difference = 0.0;
                for (int i = 0; i < csm.Length; i++)
                    difference += Math.Abs(csm[i].r - vsmPixels[i].r) + Math.Abs(csm[i].g - vsmPixels[i].g) + Math.Abs(csm[i].b - vsmPixels[i].b);
                report.AppendLine($"mean |csm - vsm| = {difference / (csm.Length * 3.0):0.00} / 255");

                asset.debugView = GRRPDebugView.Shadows;
                RenderFrames(camera, 2, null);
                Save(rt, Path.Combine(output, "vsm_levels.png"));
                asset.debugView = debugView;

                camera.transform.position = new Vector3(1.5f, 1.6f, 0.5f);
                camera.transform.rotation = Quaternion.Euler(20f, 15f, 0f);
                RenderFrames(camera, 30, null);
                ReportPages("close-up");
                Save(rt, Path.Combine(output, "vsm_close.png"));
                asset.shadows.technique = ShadowTechnique.CascadedShadowMaps;
                RenderFrames(camera, 30, null);
                Save(rt, Path.Combine(output, "csm_close.png"));
                camera.transform.position = new Vector3(0f, 3f, -8f);
                camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);

                asset.shadows.enabled = false;
                Measure(10);
                double baseline = Measure(40);
                asset.shadows.enabled = true;
                report.AppendLine($"shadows off: {baseline:0.00} ms");
                foreach (var mode in new[] { ShadowTechnique.CascadedShadowMaps, ShadowTechnique.VirtualShadowMaps })
                {
                    asset.shadows.technique = mode;
                    Measure(20);
                    report.AppendLine($"{mode} static camera: shadow cost {Measure(40) - baseline:0.00} ms");
                    var timings = new List<double>();
                    Vector3 start = camera.transform.position;
                    for (int f = 0; f < 80; f++)
                    {
                        camera.transform.rotation = Quaternion.Euler(8f, Mathf.Sin(f * 0.08f) * 25f, 0f);
                        camera.transform.position = start + new Vector3(f * 0.02f, 0f, 0f);
                        timings.Add(Measure(1));
                    }
                    timings.Sort();
                    report.AppendLine($"{mode} moving camera: shadow cost {timings[40] - baseline:0.00} ms");
                    if (mode == ShadowTechnique.VirtualShadowMaps)
                        ReportPages("moving camera last frame");
                    camera.transform.position = start;
                    camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);

                    timings.Clear();
                    Vector3 treeStart = trees[0].transform.position;
                    for (int f = 0; f < 60; f++)
                    {
                        trees[0].transform.position = treeStart + new Vector3(Mathf.Sin(f * 0.1f) * 0.5f, 0f, 0f);
                        timings.Add(Measure(1));
                    }
                    timings.Sort();
                    report.AppendLine($"{mode} one moving tree: shadow cost {timings[30] - baseline:0.00} ms");
                    if (mode == ShadowTechnique.VirtualShadowMaps)
                    {
                        trees[0].transform.position = treeStart + new Vector3(0f, 0f, -2.5f);
                        Measure(1);
                        ReportPages("tree moved 2.5 m");
                        Measure(3);
                        Save(rt, Path.Combine(output, "vsm_tree_moved.png"));
                    }
                    if (mode == ShadowTechnique.VirtualShadowMaps)
                        ReportPages("moving tree last frame");
                    trees[0].transform.position = treeStart;
                    Measure(5);
                }
                AppendStatus(report);
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            asset.shadows.technique = technique;
            asset.debugView = debugView;
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void QuantizationTest()
        {
            var report = new StringBuilder();
            string output = Argument("-grrpOutput", "Logs");
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var createJob = typeof(GeometryBaker).GetMethod("CreateJob", flags);
                var export = typeof(GeometryBaker).GetMethod("Export", flags);
                var items = new List<(string name, Mesh mesh, Material[] materials)>();
                foreach (string path in new[] { "Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_A.usd", "Assets/Models/Trees/MegaPlants/Common_Hazel/Tree_Common_Hazel_01_C.usd" })
                {
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    items.Add((Path.GetFileNameWithoutExtension(path), model.GetComponent<MeshFilter>().sharedMesh, model.GetComponent<MeshRenderer>().sharedMaterials));
                }
                items.Add(("HighPolySphere", AssetDatabase.LoadAssetAtPath<Mesh>($"{TestFolder}/HighPolySphere.asset"), new[] { AssetDatabase.LoadAssetAtPath<Material>($"{TestFolder}/White.mat") }));
                items.Add(("TestTree", AssetDatabase.LoadAssetAtPath<Mesh>($"{TestFolder}/TestTree.asset"), new[] { AssetDatabase.LoadAssetAtPath<Material>($"{TestFolder}/Leaves.mat"), AssetDatabase.LoadAssetAtPath<Material>($"{TestFolder}/Bark.mat") }));
                string builder = Path.GetFullPath(Path.Combine(Application.dataPath, "GRRP", "Tools~", "GRRPBuilder.exe"));
                foreach (var item in items)
                {
                    if (item.mesh == null)
                    {
                        report.AppendLine(item.name + ": missing");
                        continue;
                    }
                    object job = createJob.Invoke(null, new object[] { item.mesh, item.materials });
                    var jobType = job.GetType();
                    export.Invoke(null, new[] { job });
                    string input = (string)jobType.GetField("inputPath").GetValue(job);
                    string target = Path.Combine(Path.GetTempPath(), item.name + ".grrpgeo");
                    var info = new System.Diagnostics.ProcessStartInfo(builder, $"\"{input}\" \"{target}\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    using var process = System.Diagnostics.Process.Start(info);
                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    report.AppendLine($"{item.name}: vertices={item.mesh.vertexCount} file={new FileInfo(target).Length / (1024f * 1024f):0.0} MB");
                    report.AppendLine("  " + stdout.Replace("\n", "\n  ").TrimEnd() + stderr);
                    File.Delete(input);
                    File.Delete(target);
                }
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "quantization.txt"), report.ToString());
        }

        public static void VoxelNoiseTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_voxel_noise"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                GameObject cameraObject = BuildScene("1");
                var camera = cameraObject.GetComponent<Camera>();
                var settings = cameraObject.GetComponent<GRRPCamera>();
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1280, 720, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                camera.transform.position = new Vector3(0f, 12f, -30f);
                camera.transform.rotation = Quaternion.Euler(14f, 0f, 0f);
                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                VoxelCoverageMode previousMode = asset.foliage.coverageMode;
                float previousStrength = asset.foliage.jitterStrength;
                float previousThreshold = asset.foliage.coverageThreshold;
                foreach (AntialiasingMode aa in new[] { AntialiasingMode.None, AntialiasingMode.Temporal })
                {
                    settings.antialiasing = aa;
                    foreach (var (mode, strength, threshold) in new[] { (VoxelCoverageMode.Dithered, 1f, 0.5f), (VoxelCoverageMode.Dithered, 0f, 0.5f), (VoxelCoverageMode.Dithered, 0f, 0.2f), (VoxelCoverageMode.Opaque, 0f, 0.2f) })
                    {
                        asset.foliage.coverageMode = mode;
                        asset.foliage.jitterStrength = strength;
                        asset.foliage.coverageThreshold = threshold;
                        RenderFrames(camera, 60, null);
                        Color32[] previous = Capture(rt);
                        long changed = 0;
                        double difference = 0;
                        for (int f = 0; f < 8; f++)
                        {
                            RenderFrames(camera, 1, null);
                            Color32[] current = Capture(rt);
                            for (int i = 0; i < current.Length; i++)
                            {
                                int d = Mathf.Abs(current[i].r - previous[i].r) + Mathf.Abs(current[i].g - previous[i].g) + Mathf.Abs(current[i].b - previous[i].b);
                                difference += d;
                                if (d > 12)
                                    changed++;
                            }
                            previous = current;
                        }
                        report.AppendLine($"AA={aa} coverage={mode} strength={strength} threshold={threshold}: changed pixels per frame={changed / 8} mean abs diff={difference / (8.0 * previous.Length):0.000}");
                        Save(rt, Path.Combine(output, $"{aa}_{mode}_{strength:0.0}_{threshold:0.0}.png"));
                    }
                }
                asset.foliage.coverageMode = previousMode;
                asset.foliage.jitterStrength = previousStrength;
                asset.foliage.coverageThreshold = previousThreshold;
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void UpscaleTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_upscale"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                GameObject cameraObject = BuildScene("12");
                var camera = cameraObject.GetComponent<Camera>();
                var settings = cameraObject.GetComponent<GRRPCamera>();
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                float renderScale = asset.quality.renderScale;
                asset.quality.renderScale = 1f;
                asset.shadows.enabled = false;

                Color32[] reference = null;
                void Run(string name, AntialiasingMode mode, UpscalingQuality quality, float scale)
                {
                    settings.antialiasing = mode;
                    settings.superResolution.quality = quality;
                    asset.quality.renderScale = scale;
                    RenderFrames(camera, 90, null);
                    var counters = new uint[32];
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(counters);
                    Color32[] pixels = Capture(rt);
                    Save(rt, Path.Combine(output, name + ".png"));
                    string psnr = "";
                    if (reference == null)
                        reference = pixels;
                    else
                    {
                        double mse = 0;
                        for (int i = 0; i < pixels.Length; i++)
                        {
                            int dr = pixels[i].r - reference[i].r, dg = pixels[i].g - reference[i].g, db = pixels[i].b - reference[i].b;
                            mse += (dr * dr + dg * dg + db * db) / 3.0;
                        }
                        mse /= pixels.Length;
                        psnr = $" PSNR vs native={10.0 * Math.Log10(255.0 * 255.0 / Math.Max(mse, 1e-9)):0.00} dB";
                    }
                    report.AppendLine($"{name}: visible clusters opaque={counters[8]} masked={counters[9]} voxel={counters[10]}{psnr}");
                }

                camera.transform.position = new Vector3(0f, 4.5f, -9f);
                camera.transform.rotation = Quaternion.Euler(18f, 0f, 0f);
                Run("native_taa", AntialiasingMode.Temporal, UpscalingQuality.Native, 1f);
                Run("tsr_native", AntialiasingMode.TemporalSuperResolution, UpscalingQuality.Native, 1f);
                Run("tsr_quality", AntialiasingMode.TemporalSuperResolution, UpscalingQuality.Quality, 1f);
                Run("tsr_performance", AntialiasingMode.TemporalSuperResolution, UpscalingQuality.Performance, 1f);
                Run("taa_scale50", AntialiasingMode.Temporal, UpscalingQuality.Native, 0.5f);

                asset.quality.renderScale = renderScale;
                asset.shadows.enabled = true;
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void UsdDump()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_usd"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                var stage = new Import.Stage(Path.GetFullPath(Argument("-usdPath", "")));
                var cache = new Dictionary<string, long>();
                long Triangles(Import.Prim prim, int depth)
                {
                    if (prim == null || depth > 40)
                        return 0;
                    if (cache.TryGetValue(prim.Path, out long cached))
                        return cached;
                    long total = 0;
                    if (prim.TypeName == "Mesh" && prim.Get("faceVertexCounts") is int[] counts)
                        foreach (int c in counts)
                            total += Math.Max(0, c - 2);
                    else if (prim.TypeName == "PointInstancer")
                    {
                        var protos = prim.GetTargets("prototypes");
                        var indices = prim.Get("protoIndices") as int[] ?? new int[0];
                        foreach (int index in indices)
                            if (index >= 0 && index < protos.Count)
                                total += Triangles(protos[index], depth + 1);
                    }
                    else
                        foreach (var child in prim.Children)
                            total += Triangles(child, depth + 1);
                    cache[prim.Path] = total;
                    return total;
                }
                int lines = 0;
                void Dump(Import.Prim prim, int depth)
                {
                    if (prim == null || depth > 7 || lines > 400)
                        return;
                    string extra = "";
                    if (prim.TypeName == "PointInstancer")
                    {
                        var protos = prim.GetTargets("prototypes");
                        var indices = prim.Get("protoIndices") as int[] ?? new int[0];
                        var use = new int[protos.Count];
                        foreach (int index in indices)
                            if (index >= 0 && index < use.Length)
                                use[index]++;
                        extra = $" instances={indices.Length} protos=[{string.Join("; ", protos.Select((p, i) => $"{p.Path} x{use[i]} ({Triangles(p, 0)} tris)").Take(30))}]";
                    }
                    report.AppendLine($"{new string(' ', depth * 2)}{prim.Name} <{prim.TypeName}> purpose={prim.Get("purpose")} tris={Triangles(prim, 0)}{extra}");
                    lines++;
                    if (prim.TypeName == "PointInstancer")
                        return;
                    foreach (var child in prim.Children)
                        Dump(child, depth + 1);
                }
                Dump(stage.PseudoRoot, 0);
                foreach (string warning in stage.Warnings.Take(20))
                    report.AppendLine("WARNING " + warning);
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "dump.txt"), report.ToString());
        }

        public static void PreviewTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_preview"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                CheckShaders(report);
                var material = AssetDatabase.LoadAssetAtPath<Material>("Assets/Models/Trees/MegaPlants/Black_Alder/Materials/Alder_Bark.mat");
                var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Mesh mesh = sphere.GetComponent<MeshFilter>().sharedMesh;
                UnityEngine.Object.DestroyImmediate(sphere);
                var utility = new PreviewRenderUtility();
                try
                {
                    utility.camera.transform.position = new Vector3(0f, 0f, -4f);
                    utility.camera.transform.rotation = Quaternion.identity;
                    utility.camera.nearClipPlane = 0.1f;
                    utility.camera.farClipPlane = 20f;
                    utility.camera.clearFlags = CameraClearFlags.SolidColor;
                    utility.camera.backgroundColor = new Color(0.32f, 0.32f, 0.32f, 1f);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    utility.BeginStaticPreview(new Rect(0, 0, 128, 128));
                    utility.DrawMesh(mesh, Matrix4x4.identity, material, 0);
                    utility.Render(true);
                    Texture2D preview = utility.EndStaticPreview();
                    report.AppendLine($"preview rendered in {watch.Elapsed.TotalMilliseconds:0.0} ms, pipeline world created: {GRRPPipeline.Current?.InstanceCount}");
                    Color center = preview.GetPixel(64, 64);
                    Color corner = preview.GetPixel(2, 2);
                    report.AppendLine($"center={center} corner={corner}");
                    File.WriteAllBytes(Path.Combine(output, "preview.png"), preview.EncodeToPNG());
                }
                finally
                {
                    utility.Cleanup();
                }
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void TerrainLoadTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_terrain_load"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
            GRRPDebugView debugView = asset.debugView;
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var light = new GameObject("Sun").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(45f, 150f, 0f);

                var models = AssetDatabase.FindAssets("t:GameObject", new[] { "Assets/Models/Trees/MegaPlants" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => p.EndsWith(".usd", StringComparison.OrdinalIgnoreCase))
                    .Select(AssetDatabase.LoadAssetAtPath<GameObject>)
                    .Where(m => m != null && m.TryGetComponent(out MeshFilter _))
                    .ToList();
                int treeCount = int.Parse(Argument("-grrpTrees", "3000"));
                var data = new TerrainData { heightmapResolution = 129, size = new Vector3(1000f, 50f, 1000f) };
                data.treePrototypes = models.Select(m => new TreePrototype { prefab = m }).ToArray();
                var random = new System.Random(7);
                var trees = new TreeInstance[treeCount];
                for (int i = 0; i < treeCount; i++)
                    trees[i] = new TreeInstance
                    {
                        position = new Vector3((float)random.NextDouble(), 0f, (float)random.NextDouble()),
                        prototypeIndex = random.Next(models.Count),
                        widthScale = 1f,
                        heightScale = 1f,
                        rotation = (float)(random.NextDouble() * Math.PI * 2.0),
                        color = Color.white,
                        lightmapColor = Color.white
                    };
                data.SetTreeInstances(trees, true);
                var warmup = new GameObject("Warmup Camera").AddComponent<Camera>();
                var warmupTarget = new RenderTexture(256, 256, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                warmup.targetTexture = warmupTarget;
                RenderFrames(warmup, 3, null);
                warmup.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(warmup.gameObject);
                warmupTarget.Release();
                var terrainObject = Terrain.CreateTerrainGameObject(data);
                terrainObject.transform.position = new Vector3(-500f, 0f, -500f);
                report.AppendLine($"{treeCount} trees of {models.Count} species");

                var camera = new GameObject("Camera").AddComponent<Camera>();
                camera.farClipPlane = 2000f;
                camera.transform.position = new Vector3(0f, 4f, 0f);
                camera.transform.rotation = Quaternion.Euler(5f, 30f, 0f);
                var rt = new RenderTexture(1600, 900, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                var fence = new uint[1];

                void Settle(string label)
                {
                    var total = System.Diagnostics.Stopwatch.StartNew();
                    int frames = 0, settled = 0, lastPages = -1;
                    double worst = 0, scene = 0, streaming = 0;
                    while (frames < 3000 && settled < 20)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        GRRPPipeline.AdvanceFrame();
                        camera.Render();
                        GRRPPipeline pipeline = GRRPPipeline.Current;
                        pipeline.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                        AsyncGPUReadback.WaitAllRequests();
                        worst = Math.Max(worst, watch.Elapsed.TotalMilliseconds);
                        scene += pipeline.World.SceneMilliseconds;
                        streaming += pipeline.World.StreamingMilliseconds;
                        frames++;
                        settled = !pipeline.Streaming && pipeline.PendingInstanceCount == 0 && pipeline.ResidentPages == lastPages ? settled + 1 : 0;
                        lastPages = pipeline.ResidentPages;
                    }
                    GRRPPipeline p = GRRPPipeline.Current;
                    report.AppendLine($"{label}: {total.Elapsed.TotalMilliseconds:0} ms, {frames} frames, worst frame {worst:0.0} ms, scene {scene:0} ms, streaming {streaming:0} ms, instances {p.InstanceCount}, pages {p.ResidentPages}, resources {p.GeometryResourceCount}");
                    File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
                }

                Settle("first load");
                var timings = new List<double>();
                for (int f = 0; f < 30; f++)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GRRPPipeline.AdvanceFrame();
                    camera.Render();
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                    timings.Add(watch.Elapsed.TotalMilliseconds);
                }
                timings.Sort();
                report.AppendLine($"steady frame: {timings[15]:0.00} ms");
                Save(rt, Path.Combine(output, "forest.png"));
                RenderFrames(camera, 240, null);
                GRRPPipeline late = GRRPPipeline.Current;
                report.AppendLine($"after 240 more frames: pages {late.ResidentPages}, pending loads {late.PendingPageLoads}");
                Save(rt, Path.Combine(output, "forest_late.png"));
                foreach (var view in new[] { GRRPDebugView.LodLevels, GRRPDebugView.Representation })
                {
                    asset.debugView = view;
                    RenderFrames(camera, 3, null);
                    Save(rt, Path.Combine(output, $"forest_{view}.png"));
                }
                asset.debugView = debugView;

                GRRPPipeline.Current.RescanScene();
                Settle("rescan");
                asset.debugView = GRRPDebugView.Triangles;
                EditorUtility.SetDirty(asset);
                Settle("debug view on");
                asset.debugView = debugView;
                Settle("debug view off");
                var remove = System.Diagnostics.Stopwatch.StartNew();
                UnityEngine.Object.DestroyImmediate(terrainObject);
                GRRPPipeline.AdvanceFrame();
                camera.Render();
                report.AppendLine($"remove terrain: {remove.Elapsed.TotalMilliseconds:0} ms");
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            asset.debugView = debugView;
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void LoadTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_load"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var light = new GameObject("Sun").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(45f, 150f, 0f);
                var camera = new GameObject("Camera").AddComponent<Camera>();
                camera.farClipPlane = 2000f;
                camera.transform.position = new Vector3(0f, 6f, -14f);
                camera.transform.rotation = Quaternion.Euler(10f, 0f, 0f);
                var rt = new RenderTexture(1280, 720, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                RenderFrames(camera, 5, null);
                var fence = new uint[1];
                GRRPPipeline pipeline = GRRPPipeline.Current;

                double Frame(out double scene, out double streaming)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GRRPPipeline.AdvanceFrame();
                    camera.Render();
                    pipeline.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                    scene = pipeline.World.SceneMilliseconds;
                    streaming = pipeline.World.StreamingMilliseconds;
                    return watch.Elapsed.TotalMilliseconds;
                }

                foreach (string path in Argument("-grrpModels", "Assets/Models/Trees/MegaPlants/Black_Alder/Tree_Black_Alder_01_A.usd").Split(';'))
                {
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    var total = System.Diagnostics.Stopwatch.StartNew();
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    int frames = 0, settled = 0;
                    double worst = 0, sceneSum = 0, streamingSum = 0, firstFrame = 0;
                    int firstVisible = -1;
                    while (frames < 2000 && settled < 3)
                    {
                        double ms = Frame(out double scene, out double streaming);
                        if (frames == 0)
                            firstFrame = ms;
                        worst = Math.Max(worst, ms);
                        sceneSum += scene;
                        streamingSum += streaming;
                        frames++;
                        if (firstVisible < 0 && pipeline.InstanceCount > 0)
                            firstVisible = frames;
                        settled = pipeline.PendingInstanceCount == 0 && pipeline.PendingPageLoads == 0 ? settled + 1 : 0;
                        if (Environment.GetCommandLineArgs().Contains("-grrpTimeline") && frames <= 80)
                            report.AppendLine($"  f{frames}: {ms:0.0} ms active={pipeline.InstanceCount} pending={pipeline.PendingInstanceCount} loads={pipeline.PendingPageLoads} pages={pipeline.ResidentPages} resources={pipeline.GeometryResourceCount}");
                    }
                    report.AppendLine($"{model.name}: loaded in {frames} frames / {total.Elapsed.TotalMilliseconds:0} ms, first visible at frame {firstVisible}, first frame {firstFrame:0.0} ms, worst {worst:0.0} ms, scene update {sceneSum:0} ms, streaming {streamingSum:0} ms, instances {pipeline.InstanceCount}, pages {pipeline.ResidentPages}");

                    var moves = new List<double>();
                    double moveScene = 0;
                    for (int f = 0; f < 20; f++)
                    {
                        tree.transform.position = new Vector3(f * 0.05f, 0f, 0f);
                        moves.Add(Frame(out double scene, out _));
                        moveScene += scene;
                    }
                    moves.Sort();
                    report.AppendLine($"  dragging: median frame {moves[10]:0.0} ms, scene update {moveScene / 20:0.0} ms per frame");

                    var watchRemove = System.Diagnostics.Stopwatch.StartNew();
                    UnityEngine.Object.DestroyImmediate(tree);
                    Frame(out double removeScene, out _);
                    report.AppendLine($"  remove: {watchRemove.Elapsed.TotalMilliseconds:0.0} ms (scene update {removeScene:0.0} ms)");
                    File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
                    for (int f = 0; f < 10; f++)
                        Frame(out _, out _);
                }
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void AssemblyTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_assembly"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
            GRRPDebugView debugView = asset.debugView;
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var light = new GameObject("Sun").AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 3f;
                light.transform.rotation = Quaternion.Euler(45f, 150f, 0f);
                var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.transform.localScale = Vector3.one * 40f;
                var camera = new GameObject("Camera").AddComponent<Camera>();
                camera.farClipPlane = 2000f;

                string[] models =
                {
                    "Assets/Models/Trees/MegaPlants/Black_Alder/Tree_Black_Alder_01_A.usd",
                    "Assets/Models/Trees/MegaPlants/Black_Alder/Tree_Black_Alder_01_C.usd",
                    "Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_B.usd",
                    "Assets/Models/Trees/MegaPlants/Common_Hazel/Tree_Common_Hazel_01_B.usd"
                };
                for (int i = 0; i < models.Length; i++)
                {
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(models[i]);
                    if (model == null)
                    {
                        report.AppendLine($"missing {models[i]}");
                        continue;
                    }
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    tree.transform.position = new Vector3(-12f + i * 8f, 0f, 0f);
                    report.AppendLine($"{model.name}: assembly={(model.TryGetComponent(out GRRPAssembly a) ? $"{a.placements.Length} placements, switch {a.switchError * 100f:0.0} cm" : "none")}");
                }
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1600, 900, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                var fence = new uint[1];
                var counters = new uint[32];
                foreach (float distance in new[] { 8f, 25f, 60f, 150f })
                {
                    camera.transform.position = new Vector3(0f, 5f, -distance);
                    camera.transform.rotation = Quaternion.Euler(Mathf.Atan2(1f, distance) * Mathf.Rad2Deg + 4f, 0f, 0f);
                    asset.debugView = GRRPDebugView.None;
                    RenderFrames(camera, 60, distance == 8f ? report : null);
                    Save(rt, Path.Combine(output, $"lit_{distance:0}m.png"));
                    var timings = new List<double>();
                    for (int f = 0; f < 30; f++)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        GRRPPipeline.AdvanceFrame();
                        camera.Render();
                        GRRPPipeline.Current.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                        timings.Add(watch.Elapsed.TotalMilliseconds);
                    }
                    timings.Sort();
                    GRRPPipeline.Current.World.Clusters.Counters.GetData(counters);
                    report.AppendLine($"{distance:0} m: frame {timings[15]:0.00} ms, visible clusters opaque={counters[8]} masked={counters[9]} voxel={counters[10]}");
                    asset.debugView = GRRPDebugView.Instances;
                    RenderFrames(camera, 3, null);
                    Save(rt, Path.Combine(output, $"instances_{distance:0}m.png"));
                }
                AppendStatus(report);
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            asset.debugView = debugView;
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void RebuildMegaPlants()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_megaplants"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            const string root = "Assets/Models/Trees/MegaPlants";
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                var paths = AssetDatabase.FindAssets("t:GameObject", new[] { root })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => p.EndsWith(".usd", StringComparison.OrdinalIgnoreCase))
                    .Where(p => p.Contains(Argument("-grrpFilter", "")))
                    .OrderBy(p => p)
                    .ToList();
                bool bakeOnly = Environment.GetCommandLineArgs().Contains("-grrpBakeOnly");
                foreach (string path in bakeOnly ? new List<string>() : paths)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    Mesh proxy = model != null && model.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
                    string line = $"{Path.GetFileNameWithoutExtension(path)}: import {watch.Elapsed.TotalSeconds:0.0} s";
                    if (proxy != null)
                        line += $", mesh {proxy.triangles.Length / 3:N0} tris";
                    if (model != null && model.TryGetComponent(out GRRPAssembly assembly))
                    {
                        long unique = assembly.parts.Sum(p => (long)p.mesh.triangles.Length / 3);
                        long placed = assembly.parts.Sum(p => (long)p.mesh.triangles.Length / 3 * p.placementCount);
                        line += $", assembly {assembly.parts.Length} parts, {assembly.placements.Length} placements, {unique:N0} unique / {placed:N0} placed tris, switch error {assembly.switchError * 100f:0.0} cm";
                    }
                    report.AppendLine(line);
                    File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
                    model = null;
                    EditorUtility.UnloadUnusedAssetsImmediate();
                    GC.Collect();
                }

                GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
                foreach (string path in paths)
                {
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (model == null || !model.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null || !model.TryGetComponent(out MeshRenderer meshRenderer))
                        continue;
                    var items = new List<(Mesh, Material[])> { (filter.sharedMesh, meshRenderer.sharedMaterials) };
                    if (model.TryGetComponent(out GRRPAssembly assembly))
                        foreach (var part in assembly.parts)
                            items.Add((part.mesh, part.materials));
                    long bytes = 0;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    foreach (var item in items)
                    {
                        GeometryBaker.ResetFailures();
                        GeometryBaker.BakeImmediately(new[] { item });
                        if (catalog.TryGet(item.Item1, out GeometryCatalog.Entry entry) && File.Exists(catalog.GetPath(entry)))
                            bytes += new FileInfo(catalog.GetPath(entry)).Length;
                        else
                            report.AppendLine($"  bake FAILED: {item.Item1.name}");
                    }
                    report.AppendLine($"{Path.GetFileNameWithoutExtension(path)}: baked {items.Count} meshes, {bytes / (1024.0 * 1024.0):0.0} MB in {watch.Elapsed.TotalSeconds:0.0} s");
                    File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
                    model = null;
                    EditorUtility.UnloadUnusedAssetsImmediate();
                    GC.Collect();
                }
                int pruned = GeometryBaker.PruneCache();
                long cache = Directory.GetFiles(GeometryCatalog.CacheFolder, "*.grrpgeo").Sum(f => new FileInfo(f).Length);
                report.AppendLine($"pruned {pruned} stale cache files, cache now {cache / (1024.0 * 1024.0):0.0} MB");
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void BakeFolder()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_bake"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            string folder = Argument("-grrpFolder", "Assets/Models/Trees/MegaPlants/Black_Alder");
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
                foreach (string guid in AssetDatabase.FindAssets("t:GameObject", new[] { folder }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!path.EndsWith(".usd", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (model == null || !model.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null || !model.TryGetComponent(out MeshRenderer meshRenderer))
                    {
                        report.AppendLine($"{path}: no mesh");
                        continue;
                    }
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GeometryBaker.ResetFailures();
                    GeometryBaker.BakeImmediately(new[] { (filter.sharedMesh, meshRenderer.sharedMaterials) });
                    bool baked = catalog.TryGet(filter.sharedMesh, out GeometryCatalog.Entry entry);
                    report.AppendLine($"{path}: {(baked ? "baked " + entry.file : "FAILED")} in {watch.Elapsed.TotalSeconds:0.0} s");
                    model = null;
                    filter = null;
                    meshRenderer = null;
                    EditorUtility.UnloadUnusedAssetsImmediate();
                    GC.Collect();
                }
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void AlderTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_alder"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            const string folder = "Assets/Models/Trees/MegaPlants/Black_Alder";
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var light = new GameObject("Sun").AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 3f;
                light.transform.rotation = Quaternion.Euler(40f, -30f, 0f);
                var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.transform.localScale = Vector3.one * 10f;
                var camera = new GameObject("Camera").AddComponent<Camera>();
                camera.farClipPlane = 1000f;

                float x = -12f;
                foreach (string letter in new[] { "A", "B", "C", "D" })
                {
                    string path = $"{folder}/Tree_Black_Alder_01_{letter}.usd";
                    if (Environment.GetCommandLineArgs().Contains("-grrpReimport"))
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                        report.AppendLine($"{letter}: reimported in {watch.Elapsed.TotalSeconds:0.0} s");
                    }
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    Mesh mesh = model != null && model.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
                    Material[] materials = model != null && model.TryGetComponent(out MeshRenderer meshRenderer) ? meshRenderer.sharedMaterials : null;
                    report.AppendLine($"{letter}: mesh={(mesh != null ? $"{mesh.triangles.Length / 3} tris, {mesh.vertexCount} verts, height {mesh.bounds.size.y:0.0} m" : "MISSING")} materials={(materials != null ? string.Join(",", materials.Select(m => m != null ? m.name : "null")) : "none")}");
                    if (model == null || mesh == null)
                        continue;
                    var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                    tree.transform.position = new Vector3(x, 0f, 0f);
                    x += 8f;
                }
                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1600, 900, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                foreach (float distance in new[] { 18f, 45f, 120f })
                {
                    camera.transform.position = new Vector3(0f, 4f, -distance);
                    camera.transform.rotation = Quaternion.Euler(6f, 0f, 0f);
                    RenderFrames(camera, 90, distance == 18f ? report : null);
                    Save(rt, Path.Combine(output, $"alder_{distance:0}m.png"));
                }
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void HazelTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_hazel"));
            Directory.CreateDirectory(output);
            GRRPProjectSetup.EnsureSetup(true);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var light = new GameObject("Sun").AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 3f;
            light.transform.rotation = Quaternion.Euler(40f, -30f, 0f);
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.transform.localScale = Vector3.one * 10f;
            var camera = new GameObject("Camera").AddComponent<Camera>();
            camera.farClipPlane = 1000f;
            float x = -3f;
            foreach (string letter in new[] { "B", "C", "D" })
            {
                var model = AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/Models/Trees/MegaPlants/Common_Hazel/Tree_Common_Hazel_01_{letter}.usd");
                var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                tree.transform.position = new Vector3(x, 0f, 0f);
                x += 4f;
            }
            GeometryBaker.BakeScene();
            var rt = new RenderTexture(1280, 720, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
            rt.Create();
            camera.targetTexture = rt;
            foreach (float distance in new[] { 6f, 15f, 40f })
            {
                camera.transform.position = new Vector3(1f, 1.8f, -distance);
                camera.transform.rotation = Quaternion.Euler(4f, 0f, 0f);
                RenderFrames(camera, 90, null);
                Save(rt, Path.Combine(output, $"hazel_{distance:0}m.png"));
            }
            camera.targetTexture = null;
            rt.Release();
        }

        public static void ReimportTest()
        {
            var report = new StringBuilder();
            const string path = "Assets/Models/Trees/MegaPlants/Common_Hazel/Tree_Common_Hazel_01_D.usd";
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var mesh = model.GetComponent<MeshFilter>().sharedMesh;
            var materials = model.GetComponent<MeshRenderer>().sharedMaterials;
            GeometryBaker.BakeImmediately(new[] { (mesh, materials) });
            var catalog = GRRPProjectSetup.EnsureCatalog();
            report.AppendLine("Before reimport: cataloged=" + catalog.TryGet(mesh, out _));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            report.AppendLine("After reimport: cataloged=" + catalog.TryGet(mesh, out _));
            File.WriteAllText(Path.Combine(Argument("-grrpOutput", "Logs"), "reimport.txt"), report.ToString());
        }

        public static void StreamingTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_streaming"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                EnsureFolder(TestFolder);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var light = new GameObject("Sun").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(42f, -35f, 0f);
                var camera = new GameObject("Camera").AddComponent<Camera>();
                camera.farClipPlane = 1000f;
                var model = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/Trees/MegaPlants/European_Aspen/Tree_European_Aspen_01_A.usd");
                var tree = (GameObject)PrefabUtility.InstantiatePrefab(model);
                GeometryBaker.BakeScene();

                var mesh = tree.GetComponent<MeshFilter>().sharedMesh;
                var catalog = GRRPProjectSetup.EnsureCatalog();
                catalog.TryGet(mesh, out GeometryCatalog.Entry entry);
                string file = Path.Combine(GeometryCatalog.CacheFolder, entry.file);
                GeometryFileHeader header;
                using (var stream = File.OpenRead(file))
                {
                    var bytes = new byte[GeometryFormat.HeaderSize];
                    stream.Read(bytes, 0, bytes.Length);
                    header = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<byte, GeometryFileHeader>(ref bytes[0]);
                }
                long fileSize = new FileInfo(file).Length;
                report.AppendLine($"Mesh: {mesh.vertexCount} vertices, readable={mesh.isReadable}");
                report.AppendLine($"Cooked file: {fileSize / (1024f * 1024f):0.0} MB, pages={header.pageCount} roots={header.rootPageCount} metadata={header.dataOffset / (1024f * 1024f):0.0} MB");

                var rt = new RenderTexture(1920, 1080, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                float pixelError = asset.geometry.pixelError;
                foreach (float error in new[] { 1f, 8f })
                {
                    asset.geometry.pixelError = error;
                    RenderFrames(camera, 1, null);
                    GRRPPipeline.Current.World.Geometry.EvictAll();
                    foreach (float distance in new[] { 300f, 150f, 80f, 40f, 20f, 10f, 5f })
                    {
                        camera.transform.position = new Vector3(0f, 6f, -distance);
                        camera.transform.rotation = Quaternion.identity;
                        RenderFrames(camera, 120, null);
                        var pipeline = GRRPPipeline.Current;
                        var request = AsyncGPUReadback.Request(pipeline.GetCameraRenderer(camera).VisibilityTarget, 0);
                        request.WaitForCompletion();
                        int covered = 0;
                        foreach (uint value in request.GetData<uint>())
                            if (value != 0)
                                covered++;
                        report.AppendLine($"pixelError={error} {distance:0}m: resident pages={pipeline.ResidentPages} ({pipeline.ResidentPages * GeometryFormat.PageSize / (1024f * 1024f):0.0} MB) pending={pipeline.PendingPageLoads} coverage*d^2={covered * distance * distance / 10000f:0}");
                        Save(rt, Path.Combine(output, $"e{error:0}_{distance:0}m.png"));
                    }
                }
                asset.geometry.pixelError = pixelError;
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
        }

        public static void MegaPlantTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_megaplants"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                GameObject cameraObject = BuildScene("1");
                var camera = cameraObject.GetComponent<Camera>();
                UnityEngine.Object.DestroyImmediate(GameObject.Find("Ground"));
                UnityEngine.Object.DestroyImmediate(GameObject.Find("Trees"));
                UnityEngine.Object.DestroyImmediate(GameObject.Find("Spheres"));

                const string aspenFolder = "Assets/Models/Trees/MegaPlants/European_Aspen";
                var aspens = new List<GameObject>();
                foreach (string letter in new[] { "A", "B", "C", "D" })
                {
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>($"{aspenFolder}/Tree_European_Aspen_01_{letter}.usd");
                    var filter = model != null ? model.GetComponent<MeshFilter>() : null;
                    var renderer = model != null ? model.GetComponent<MeshRenderer>() : null;
                    report.AppendLine($"Aspen {letter}: " + (filter != null && filter.sharedMesh != null
                        ? $"{filter.sharedMesh.vertexCount} vertices, {filter.sharedMesh.subMeshCount} submeshes, materials {string.Join(", ", System.Linq.Enumerable.Select(renderer.sharedMaterials, m => m != null ? m.name + "/" + m.shader.name : "null"))}, bounds {filter.sharedMesh.bounds.size}"
                        : "missing"));
                    if (model != null)
                        aspens.Add(model);
                }

                var terrainData = new TerrainData { heightmapResolution = 257, size = new Vector3(200f, 30f, 200f) };
                var heights = new float[257, 257];
                for (int z = 0; z < 257; z++)
                    for (int x = 0; x < 257; x++)
                        heights[z, x] = 0.04f + 0.03f * Mathf.Sin(x * 0.05f) * Mathf.Cos(z * 0.04f);
                terrainData.SetHeights(0, 0, heights);
                AssetDatabase.CreateAsset(terrainData, $"{TestFolder}/TestTerrain.asset");

                var testTree = new GameObject("Test Tree Prototype");
                testTree.AddComponent<MeshFilter>().sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>($"{TestFolder}/TestTree.asset");
                testTree.AddComponent<MeshRenderer>().sharedMaterials = new[] { AssetDatabase.LoadAssetAtPath<Material>($"{TestFolder}/Leaves.mat"), AssetDatabase.LoadAssetAtPath<Material>($"{TestFolder}/Bark.mat") };
                var testPrefab = PrefabUtility.SaveAsPrefabAsset(testTree, $"{TestFolder}/TestTreePrototype.prefab");
                UnityEngine.Object.DestroyImmediate(testTree);

                var prototypes = new List<TreePrototype> { new TreePrototype { prefab = testPrefab } };
                foreach (var aspen in aspens)
                    prototypes.Add(new TreePrototype { prefab = aspen });
                terrainData.treePrototypes = prototypes.ToArray();
                var trees = new List<TreeInstance>();
                var random = new System.Random(7);
                for (int i = 0; i < 160; i++)
                {
                    float x = 0.1f + 0.8f * (float)random.NextDouble();
                    float z = 0.12f + 0.8f * (float)random.NextDouble();
                    trees.Add(new TreeInstance
                    {
                        position = new Vector3(x, 0f, z),
                        prototypeIndex = i % prototypes.Count,
                        widthScale = 1f,
                        heightScale = 1f,
                        rotation = (float)random.NextDouble() * Mathf.PI * 2f,
                        color = Color.white,
                        lightmapColor = Color.white
                    });
                }
                terrainData.SetTreeInstances(trees.ToArray(), true);
                var terrainObject = Terrain.CreateTerrainGameObject(terrainData);
                terrainObject.transform.position = new Vector3(-100f, 0f, -20f);
                var terrain = terrainObject.GetComponent<Terrain>();

                if (aspens.Count > 0)
                {
                    var close = (GameObject)PrefabUtility.InstantiatePrefab(aspens[aspens.Count - 1]);
                    close.transform.position = new Vector3(2f, terrain.SampleHeight(new Vector3(2f, 0f, 6f)) + terrainObject.transform.position.y, 6f);
                }

                GeometryBaker.BakeScene();
                var rt = new RenderTexture(1280, 720, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;
                camera.transform.position = new Vector3(0f, 3.5f, -6f);
                camera.transform.rotation = Quaternion.Euler(8f, 0f, 0f);
                RenderFrames(camera, 60, report);
                report.AppendLine($"Terrain drawHeightmap={terrain.drawHeightmap} drawTrees={terrain.drawTreesAndFoliage}");
                Save(rt, Path.Combine(output, "aspen_close.png"));

                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                asset.debugView = GRRPDebugView.Instances;
                RenderFrames(camera, 3, null);
                Save(rt, Path.Combine(output, "aspen_instances.png"));
                asset.debugView = GRRPDebugView.None;

                camera.transform.position = new Vector3(2f, 3f, 1.5f);
                camera.transform.rotation = Quaternion.Euler(-10f, 0f, 0f);
                RenderFrames(camera, 30, null);
                Save(rt, Path.Combine(output, "aspen_canopy.png"));
                asset.debugView = GRRPDebugView.LodLevels;
                RenderFrames(camera, 3, null);
                Save(rt, Path.Combine(output, "aspen_canopy_lod.png"));
                asset.debugView = GRRPDebugView.Albedo;
                RenderFrames(camera, 3, null);
                Save(rt, Path.Combine(output, "aspen_canopy_albedo.png"));
                asset.debugView = GRRPDebugView.None;

                camera.transform.position = new Vector3(2f, 1.0f, 4.7f);
                camera.transform.rotation = Quaternion.Euler(-55f, 0f, 0f);
                RenderFrames(camera, 30, null);
                Save(rt, Path.Combine(output, "aspen_trunk.png"));

                var tree = GameObject.Find("Tree_European_Aspen_01_D");
                if (tree != null)
                {
                    Vector3 basePoint = tree.transform.position;
                    var lone = (GameObject)PrefabUtility.InstantiatePrefab(aspens[aspens.Count - 1]);
                    lone.transform.position = new Vector3(0f, 0f, -300f);
                    asset.shadows.enabled = false;
                    string Measure(string name)
                    {
                        RenderFrames(camera, 120, null);
                        var request = AsyncGPUReadback.Request(GRRPPipeline.Current.GetCameraRenderer(camera).VisibilityTarget, 0);
                        request.WaitForCompletion();
                        int covered = 0;
                        foreach (uint value in request.GetData<uint>())
                            if (value != 0)
                                covered++;
                        var counters = new uint[32];
                        GRRPPipeline.Current.World.Clusters.Counters.GetData(counters);
                        Save(rt, Path.Combine(output, name + ".png"));
                        return $"cov={covered} clusters o{counters[8]}/m{counters[9]}/v{counters[10]}";
                    }
                    foreach (bool voxels in new[] { false, true })
                    {
                        asset.foliage.voxelFoliage = voxels;
                        foreach (float distance in new[] { 10f, 20f, 40f, 80f, 160f })
                        {
                            camera.transform.position = new Vector3(0f, 2.5f, -300f + distance);
                            camera.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
                            report.AppendLine($"Lone voxels={voxels} {distance:0}m: " + Measure($"lone_{(voxels ? "vox" : "tri")}_{distance:0}m"));
                        }
                    }
                    asset.foliage.voxelFoliage = false;
                    camera.transform.position = new Vector3(0f, 2.5f, -280f);
                    foreach (float pixelError in new[] { 1f, 2f, 4f, 8f })
                    {
                        asset.geometry.pixelError = pixelError;
                        report.AppendLine($"Lone 20m pixelError={pixelError}: " + Measure($"lone_error{pixelError:0}"));
                    }
                    asset.geometry.pixelError = 1f;
                    asset.foliage.voxelFoliage = true;
                    asset.shadows.enabled = true;
                    UnityEngine.Object.DestroyImmediate(lone);

                    foreach (float distance in new[] { 10f, 25f, 45f, 70f })
                    {
                        camera.transform.position = basePoint + new Vector3(0f, 2.5f, -distance);
                        camera.transform.rotation = Quaternion.Euler(0f, 0f, 0f);
                        RenderFrames(camera, 30, null);
                        Save(rt, Path.Combine(output, $"aspen_{distance:0}m.png"));
                        asset.debugView = GRRPDebugView.Representation;
                        RenderFrames(camera, 3, null);
                        Save(rt, Path.Combine(output, $"aspen_{distance:0}m_representation.png"));
                        asset.debugView = GRRPDebugView.None;
                    }
                }

                camera.transform.position = new Vector3(0f, 18f, -40f);
                camera.transform.rotation = Quaternion.Euler(16f, 0f, 0f);
                RenderFrames(camera, 40, report);
                Save(rt, Path.Combine(output, "terrain_trees.png"));
                foreach (var view in new[] { GRRPDebugView.Representation, GRRPDebugView.LodLevels, GRRPDebugView.Albedo })
                {
                    asset.debugView = view;
                    RenderFrames(camera, 3, null);
                    Save(rt, Path.Combine(output, "terrain_trees_" + view.ToString().ToLowerInvariant() + ".png"));
                }
                asset.debugView = GRRPDebugView.None;
                camera.transform.position = new Vector3(0f, 60f, -140f);
                camera.transform.rotation = Quaternion.Euler(20f, 0f, 0f);
                RenderFrames(camera, 40, null);
                Save(rt, Path.Combine(output, "terrain_far.png"));

                Selection.activeGameObject = terrainObject;
                GRRPPipeline.Current.SetSelection(new List<GameObject> { terrainObject });
                var world = GRRPPipeline.Current.World;
                world.GetSelection(out int selectionCount);
                report.AppendLine($"Terrain selection codes: {selectionCount}");
                report.AppendLine($"Tree instances active: {GRRPPipeline.Current.InstanceCount}");
                AppendStatus(report);
                camera.targetTexture = null;
                rt.Release();
                terrain.drawHeightmap = true;
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
            Debug.Log("GRRP megaplant report:\n" + report);
        }

        public static void RenderTest()
        {
            string output = Argument("-grrpOutput", Path.Combine(Application.dataPath, "..", "Logs", "grrp_test"));
            Directory.CreateDirectory(output);
            var report = new StringBuilder();
            try
            {
                GRRPProjectSetup.EnsureSetup(true);
                report.AppendLine("Graphics: " + SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName);

                GameObject cameraObject = BuildScene(Argument("-grrpInstances", "12"));
                var camera = cameraObject.GetComponent<Camera>();
                GeometryBaker.BakeScene();

                var catalog = GRRPProjectSetup.EnsureCatalog();
                report.AppendLine("Catalog entries: " + catalog.Entries.Count);

                var rt = new RenderTexture(1280, 720, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);
                rt.Create();
                camera.targetTexture = rt;

                var asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
                if (asset == null)
                    throw new Exception("GRRP asset is not active");
                foreach (var view in new[] { GRRPDebugView.Clusters, GRRPDebugView.Triangles, GRRPDebugView.LodLevels })
                {
                    asset.debugView = view;
                    RenderFrames(camera, 2, null);
                    Color32[] a = Capture(rt);
                    RenderFrames(camera, 1, null);
                    Color32[] b = Capture(rt);
                    int changed = 0;
                    for (int i = 0; i < a.Length; i++)
                        if (Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b) > 6)
                            changed++;
                    report.AppendLine($"Stability {view}: {changed} of {a.Length} pixels changed between identical frames");
                    var sums = new StringBuilder($"Sequence {view}: ");
                    for (int f = 0; f < 6; f++)
                    {
                        RenderFrames(camera, 1, null);
                        long sum = 0;
                        foreach (var px in Capture(rt))
                            sum += px.r + px.g + px.b;
                        sums.Append(sum / 1000).Append(' ');
                    }
                    report.AppendLine(sums.ToString());
                }
                asset.debugView = GRRPDebugView.None;

                RenderFrames(camera, 90, report);
                Save(rt, Path.Combine(output, "lit.png"));
                DumpIntermediates(camera, output, report);
                asset.shadows.enabled = false;
                RenderFrames(camera, 2, null);
                Save(rt, Path.Combine(output, "lit_noshadow.png"));
                asset.shadows.enabled = true;
                RenderFrames(camera, 2, null);
                CameraRenderer shadowCamera = GRRPPipeline.Current.GetCameraRenderer(camera);
                if (shadowCamera.Shadows.VirtualActive)
                    report.AppendLine($"Virtual shadow maps active: levels={shadowCamera.Shadows.Virtual.LevelCount} pool={shadowCamera.Shadows.Virtual.PoolPages}");
                else
                    SaveDepth(shadowCamera.ShadowAtlas, Path.Combine(output, "shadow_atlas.png"), report);

                foreach (var view in new[] { GRRPDebugView.Clusters, GRRPDebugView.LodLevels, GRRPDebugView.Instances, GRRPDebugView.TriangleDensity, GRRPDebugView.Shadows, GRRPDebugView.Normals })
                {
                    asset.debugView = view;
                    RenderFrames(camera, 3, null);
                    Save(rt, Path.Combine(output, view.ToString().ToLowerInvariant() + ".png"));
                }
                asset.debugView = GRRPDebugView.None;

                camera.transform.position = new Vector3(0f, 25f, -60f);
                camera.transform.rotation = Quaternion.Euler(15f, 0f, 0f);
                RenderFrames(camera, 30, null);
                Save(rt, Path.Combine(output, "far.png"));
                asset.debugView = GRRPDebugView.Representation;
                RenderFrames(camera, 3, null);
                Save(rt, Path.Combine(output, "far_representation.png"));
                asset.debugView = GRRPDebugView.None;

                foreach (bool occlusion in new[] { true, false })
                {
                    asset.geometry.occlusionCulling = occlusion;
                    var line = new StringBuilder(occlusion ? "Coverage HiZ: " : "Coverage off: ");
                    for (int f = 0; f < 24; f++)
                    {
                        float t = f / 23f;
                        camera.transform.position = new Vector3(0.5f, 1.9f, -0.6f);
                        for (int sub = 0; sub < 4; sub++)
                        {
                            float ts = (f * 4 + sub) / 95f;
                            camera.transform.rotation = Quaternion.Euler(8f + 3f * Mathf.Sin(ts * 9f), -12f + 24f * ts, 0f);
                            camera.Render();
                        }
                        var renderer = GRRPPipeline.Current.GetCameraRenderer(camera);
                        var request = AsyncGPUReadback.Request(renderer.VisibilityTarget, 0);
                        request.WaitForCompletion();
                        var data = request.GetData<uint>();
                        int covered = 0;
                        for (int i = 0; i < data.Length; i++)
                            if (data[i] != 0)
                                covered++;
                        line.Append(covered).Append(' ');
                    }
                    report.AppendLine(line.ToString());
                }
                asset.geometry.occlusionCulling = true;

                camera.transform.position = new Vector3(-6f, 0.8f, -3f);
                camera.transform.rotation = Quaternion.Euler(6f, 25f, 0f);
                RenderFrames(camera, 20, null);
                Save(rt, Path.Combine(output, "low.png"));
                asset.debugView = GRRPDebugView.Shadows;
                RenderFrames(camera, 3, null);
                Save(rt, Path.Combine(output, "low_shadows.png"));

                asset.debugView = GRRPDebugView.None;

                AppendStatus(report);
                CheckShaders(report);
                camera.targetTexture = null;
                rt.Release();
            }
            catch (Exception e)
            {
                report.AppendLine("EXCEPTION: " + e);
            }
            File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
            Debug.Log("GRRP validation report:\n" + report);
        }

        static void RenderFrames(Camera camera, int frames, StringBuilder report)
        {
            for (int i = 0; i < frames; i++)
            {
                GRRPPipeline.AdvanceFrame();
                camera.Render();
                AsyncGPUReadback.WaitAllRequests();
                System.Threading.Thread.Sleep(15);
                if (report != null && (i == 0 || i == frames - 1))
                    AppendStatus(report);
            }
        }

        static void AppendStatus(StringBuilder report)
        {
            var pipeline = GRRPPipeline.Current;
            if (pipeline == null)
            {
                report.AppendLine("Pipeline: not created");
                return;
            }
            NativeRaster.GetCounters(out uint recorded, out uint skipped, out uint errors);
            report.AppendLine($"Native: {pipeline.NativeState} '{pipeline.NativeMessage}' meshShaders={pipeline.UsingMeshShaders} recorded={recorded} skipped={skipped} errors={errors}");
            report.AppendLine($"Instances active={pipeline.InstanceCount} pending={pipeline.PendingInstanceCount} resources={pipeline.GeometryResourceCount} pages={pipeline.ResidentPages}/{pipeline.PageCapacity} loads={pipeline.PendingPageLoads} materials={pipeline.ActiveMaterialCount}");
        }

        static void CheckShaders(StringBuilder report)
        {
            foreach (string guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets/GRRP" }))
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
                foreach (var message in ShaderUtil.GetShaderMessages(shader))
                    report.AppendLine($"Shader {shader.name}: {message.severity} {message.message} ({message.file}:{message.line})");
            }
            foreach (string guid in AssetDatabase.FindAssets("t:ComputeShader", new[] { "Assets/GRRP" }))
            {
                var cs = AssetDatabase.LoadAssetAtPath<ComputeShader>(AssetDatabase.GUIDToAssetPath(guid));
                int count = ShaderUtil.GetComputeShaderMessageCount(cs);
                var messages = ShaderUtil.GetComputeShaderMessages(cs);
                foreach (var message in messages)
                    report.AppendLine($"Compute {cs.name}: {message.severity} {message.message} ({message.file}:{message.line})");
                if (count > messages.Length)
                    report.AppendLine($"Compute {cs.name}: {count} messages");
            }
        }

        static void DumpIntermediates(Camera camera, string output, StringBuilder report)
        {
            var renderer = GRRPPipeline.Current?.GetCameraRenderer(camera);
            if (renderer == null)
            {
                report.AppendLine("No camera renderer");
                return;
            }
            Save(renderer.GBuffer0, Path.Combine(output, "gbuffer0.png"));
            Save(renderer.GBuffer1, Path.Combine(output, "gbuffer1.png"));
            var vis = AsyncGPUReadback.Request(renderer.VisibilityTarget, 0);
            vis.WaitForCompletion();
            if (!vis.hasError)
            {
                var data = vis.GetData<uint>();
                int covered = 0;
                for (int i = 0; i < data.Length; i++)
                    if (data[i] != 0)
                        covered++;
                report.AppendLine($"Visibility coverage: {covered}/{data.Length}");
            }
            else
                report.AppendLine("Visibility readback failed");
            var world = GRRPPipeline.Current.World;
            var counters = new uint[32];
            world.Clusters.Counters.GetData(counters);
            report.AppendLine("Counters: " + string.Join(",", counters));
            var meshes = new uint[20];
            world.Geometry.Meshes.GetData(meshes);
            report.AppendLine("Mesh0: " + string.Join(",", meshes));
            var instance = new float[32];
            world.Scene.Instances.GetData(instance);
            report.AppendLine("Instance0: " + string.Join(",", instance));
            var pageTable = new uint[Math.Min(16, world.Geometry.PageTable.count)];
            world.Geometry.PageTable.GetData(pageTable);
            report.AppendLine("PageTable: " + string.Join(",", pageTable));
            var g0 = AsyncGPUReadback.Request(renderer.GBuffer0, 0);
            g0.WaitForCompletion();
            if (!g0.hasError)
            {
                var data = g0.GetData<uint>();
                long sum = 0;
                for (int i = 0; i < data.Length; i++)
                    sum += data[i] & 0xFF;
                report.AppendLine($"GBuffer0 average red: {(double)sum / data.Length:F2}");
            }
            SaveHdr(renderer.ColorTarget, Path.Combine(output, "color.png"), report);
            var exposure = new float[2];
            renderer.Post.ExposureBuffer.GetData(exposure);
            report.AppendLine($"Exposure: {exposure[0]} ev={exposure[1]}");
            var sh = new Vector4[7];
            GRRPPipeline.Current.World.Sky.AmbientSH.GetData(sh);
            report.AppendLine("SH: " + string.Join(" ", sh));
            report.AppendLine("Sky procedural: " + GRRPPipeline.Current.World.Sky.Procedural);
            var skyRead = AsyncGPUReadback.Request(GRRPPipeline.Current.World.Sky.SkyRadiance, 0, 0, 64, 0, 64, 2, 1, UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat);
            skyRead.WaitForCompletion();
            if (!skyRead.hasError)
            {
                var texels = skyRead.GetData<ushort>();
                report.AppendLine($"Sky +Y center: {Mathf.HalfToFloat(texels[(32 * 64 + 32) * 4])} {Mathf.HalfToFloat(texels[(32 * 64 + 32) * 4 + 1])} {Mathf.HalfToFloat(texels[(32 * 64 + 32) * 4 + 2])}");
            }
            else
                report.AppendLine("Sky readback failed");
            report.AppendLine("Main light: " + GRRPPipeline.Current.World.Lighting.MainLight + " dir " + GRRPPipeline.Current.World.Lighting.MainLightDirection);
            if (renderer.Post.OutputTarget != null)
                SaveHdr(renderer.Post.OutputTarget, Path.Combine(output, "composite.png"), report);
            if (renderer.Post.HistoryTarget != null)
                SaveHdr(renderer.Post.HistoryTarget, Path.Combine(output, "history.png"), report);
        }

        static void SaveDepth(RenderTexture rt, string path, StringBuilder report)
        {
            if (rt == null)
            {
                report.AppendLine("No shadow atlas");
                return;
            }
            var request = AsyncGPUReadback.Request(rt, 0);
            request.WaitForCompletion();
            if (request.hasError)
            {
                report.AppendLine("Shadow atlas readback failed");
                return;
            }
            var data = request.GetData<float>();
            int size = rt.width;
            int step = Math.Max(1, size / 512);
            int outSize = size / step;
            var texture = new Texture2D(outSize, outSize, TextureFormat.RGBA32, false);
            int nonZero = 0;
            float max = 0f;
            for (int y = 0; y < outSize; y++)
            {
                for (int x = 0; x < outSize; x++)
                {
                    float d = data[(y * step) * size + x * step];
                    if (d > 0f)
                        nonZero++;
                    max = Mathf.Max(max, d);
                    texture.SetPixel(x, y, new Color(d, d, d, 1f));
                }
            }
            texture.Apply();
            File.WriteAllBytes(path, texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
            report.AppendLine($"Shadow atlas: {nonZero}/{outSize * outSize} written, max depth {max}");
        }

        static void SaveHdr(RenderTexture rt, string path, StringBuilder report)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = rt;
            var texture = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
            texture.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            Color[] pixels = texture.GetPixels();
            double sum = 0;
            float max = 0;
            int nan = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                float l = pixels[i].r * 0.2126f + pixels[i].g * 0.7152f + pixels[i].b * 0.0722f;
                if (float.IsNaN(l) || float.IsInfinity(l))
                {
                    nan++;
                    pixels[i] = Color.magenta;
                    continue;
                }
                sum += l;
                max = Mathf.Max(max, l);
                pixels[i] = new Color(pixels[i].r / (1f + pixels[i].r), pixels[i].g / (1f + pixels[i].g), pixels[i].b / (1f + pixels[i].b), 1f);
            }
            report.AppendLine($"HDR color: average={sum / pixels.Length:F4} max={max:F2} invalid={nan}");
            texture.SetPixels(pixels);
            texture.Apply();
            File.WriteAllBytes(path, texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
        }

        static Color32[] Capture(RenderTexture rt)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = rt;
            var texture = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            Color32[] pixels = texture.GetPixels32();
            UnityEngine.Object.DestroyImmediate(texture);
            return pixels;
        }

        static void Save(RenderTexture rt, string path)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = rt;
            var texture = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            texture.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(path, texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}
