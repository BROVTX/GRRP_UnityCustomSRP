using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using GRRP.Editor.Import;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace GRRP.Editor
{
    // Bakes the hardware ray tracing representation of meshes into assets: hit attributes are
    // packed once, and meshes above the triangle budget get a proxy cut from their cluster DAG.
    // Missing geometry is requested by the ray tracing scene and baked in the background.
    [InitializeOnLoad]
    static class RayTracingGeometryBaker
    {
        const string kFolder = "Assets/GRRPGenerated/RayTracing";
        const double kFrameBudget = 0.008;
        const int kFormatVersion = 2;

        sealed class Job
        {
            public Mesh mesh;
            public Material[] materials;
            public int targetBudget;
            public Process process;
            public string input, output;
        }

        static readonly Queue<Job> s_Queue = new Queue<Job>();
        static readonly HashSet<Mesh> s_Requested = new HashSet<Mesh>();
        static readonly HashSet<Mesh> s_Failed = new HashSet<Mesh>();
        static Job s_Running;
        static int s_ValidationIndex;
        static bool s_Unsaved;

        static RayTracingGeometryBaker()
        {
            SceneSystem.RayTracingMissing += Request;
            EditorApplication.delayCall += () =>
            {
                s_ValidationIndex = 0;
                Schedule();
            };
        }

        static readonly RayTracingSettings s_DefaultSettings = new RayTracingSettings();
        static GRRPAsset Asset => GraphicsSettings.defaultRenderPipeline as GRRPAsset;
        static RayTracingSettings Settings => Asset != null && Asset.rayTracing != null ? Asset.rayTracing : s_DefaultSettings;
        public static bool Busy => s_Queue.Count > 0 || s_Running != null;

        static bool ShouldBakeProxy(Mesh mesh, out int targetBudget)
        {
            return Settings.NeedsProxy(RayTracingGeometry.CountTriangles(mesh), out targetBudget);
        }

        public static void RevalidateCatalog()
        {
            s_Failed.Clear();
            s_ValidationIndex = 0;
            Schedule();
        }

        static void Schedule()
        {
            EditorApplication.update -= Update;
            EditorApplication.update += Update;
        }

        static void Request(Mesh mesh, Material[] materials)
        {
            GRRPAsset asset = Asset;
            if (asset == null || !asset.RayTracing.UsesProxies || !asset.RayTracing.autoBake || mesh == null || !EditorUtility.IsPersistent(mesh) ||
                s_Failed.Contains(mesh) || !s_Requested.Add(mesh))
                return;
            s_Queue.Enqueue(new Job { mesh = mesh, materials = materials });
            Schedule();
        }

        static void Update()
        {
            double deadline = EditorApplication.timeSinceStartup + kFrameBudget;
            bool dirty = PollRunning();
            while (s_Running == null && s_Queue.Count > 0 && EditorApplication.timeSinceStartup < deadline)
            {
                Job job = s_Queue.Dequeue();
                if (job.mesh == null)
                    continue;
                if (!ShouldBakeProxy(job.mesh, out int targetBudget))
                    dirty |= Store(job.mesh, BakeDirect(job.mesh), targetBudget);
                else
                {
                    job.targetBudget = targetBudget;
                    if (!Start(job))
                        Fail(job.mesh, "could not start GRRPBuilder");
                }
            }
            dirty |= ValidateCatalog(deadline);
            // The ray tracing scene picks new proxies up from the catalog revision; the scene
            // itself did not change, so no rescan. Assets are saved once the queue drains.
            s_Unsaved |= dirty;
            if (s_Unsaved && !Busy)
            {
                AssetDatabase.SaveAssets();
                s_Unsaved = false;
            }
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (!Busy && (catalog == null || s_ValidationIndex >= catalog.Entries.Count))
                EditorApplication.update -= Update;
        }

        // Rebakes geometry whose source mesh or budget changed since it was baked.
        static bool ValidateCatalog(double deadline)
        {
            if (!Settings.UsesProxies)
                return false;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null)
                return false;
            while (s_ValidationIndex < catalog.Entries.Count && EditorApplication.timeSinceStartup < deadline)
            {
                var entry = catalog.Entries[s_ValidationIndex++];
                if (entry.rayTracing == null || entry.mesh == null || s_Requested.Contains(entry.mesh))
                    continue;
                if (entry.rayTracing.sourceHash != SourceHash(entry.mesh) || !entry.rayTracing.IsValid)
                {
                    s_Requested.Add(entry.mesh);
                    s_Queue.Enqueue(new Job { mesh = entry.mesh });
                }
            }
            return false;
        }

        // Bakes synchronously. Used by builds and tests.
        public static bool BakeNow(Mesh mesh, Material[] materials)
        {
            if (mesh == null || !EditorUtility.IsPersistent(mesh))
                return false;
            if (!ShouldBakeProxy(mesh, out int targetBudget))
                return Store(mesh, BakeDirect(mesh), targetBudget);
            var job = new Job { mesh = mesh, materials = materials, targetBudget = targetBudget };
            if (!Start(job))
                return false;
            job.process.WaitForExit();
            return Finish(job);
        }

        public static void BakeMissing(IEnumerable<(Mesh mesh, Material[] materials)> sources)
        {
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            var seen = new HashSet<Mesh>();
            var pending = new List<(Mesh, Material[])>();
            foreach (var (mesh, materials) in sources)
                if (mesh != null && seen.Add(mesh) && (!catalog.TryGetRayTracing(mesh, out var geometry) || geometry.sourceHash != SourceHash(mesh)))
                    pending.Add((mesh, materials));
            try
            {
                for (int i = 0; i < pending.Count; i++)
                {
                    var (mesh, materials) = pending[i];
                    if (EditorUtility.DisplayCancelableProgressBar("GRRP Ray Tracing", $"Baking {mesh.name} ({i + 1}/{pending.Count})", (float)i / pending.Count))
                        break;
                    BakeNow(mesh, materials);
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                AssetDatabase.SaveAssets();
            }
        }

        static Hash128 SourceHash(Mesh mesh)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            Hash128 hash = string.IsNullOrEmpty(path) ? default : AssetDatabase.GetAssetDependencyHash(path);
            bool proxy = ShouldBakeProxy(mesh, out int targetBudget);
            hash.Append(proxy ? targetBudget : 0);
            hash.Append(kFormatVersion);
            hash.Append(mesh.name);
            return hash;
        }

        struct MeshArrays
        {
            public Vector3[] positions, normals;
            public Vector2[] uvs;
            public Color32[] colors;
            public List<int[]> submeshes;
        }

        static bool TryRead(Mesh mesh, out MeshArrays arrays)
        {
            arrays = default;
            Mesh.MeshDataArray dataArray;
            try
            {
                dataArray = MeshUtility.AcquireReadOnlyMeshData(mesh);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP: '{mesh.name}' cannot be read for ray tracing ({e.Message}).");
                return false;
            }
            using (dataArray)
            {
                Mesh.MeshData data = dataArray[0];
                int vertexCount = data.vertexCount;
                if (vertexCount == 0)
                    return false;
                using var positions = new Unity.Collections.NativeArray<Vector3>(vertexCount, Unity.Collections.Allocator.Temp);
                using var normals = new Unity.Collections.NativeArray<Vector3>(vertexCount, Unity.Collections.Allocator.Temp);
                using var uvs = new Unity.Collections.NativeArray<Vector2>(vertexCount, Unity.Collections.Allocator.Temp);
                data.GetVertices(positions);
                if (data.HasVertexAttribute(VertexAttribute.Normal))
                    data.GetNormals(normals);
                if (data.HasVertexAttribute(VertexAttribute.TexCoord0))
                    data.GetUVs(0, uvs);
                arrays.positions = positions.ToArray();
                arrays.normals = normals.ToArray();
                arrays.uvs = uvs.ToArray();
                arrays.colors = new Color32[vertexCount];
                arrays.submeshes = new List<int[]>(data.subMeshCount);
                for (int s = 0; s < data.subMeshCount; s++)
                {
                    SubMeshDescriptor desc = data.GetSubMesh(s);
                    if (desc.topology != MeshTopology.Triangles)
                    {
                        arrays.submeshes.Add(Array.Empty<int>());
                        continue;
                    }
                    using var indices = new Unity.Collections.NativeArray<int>(desc.indexCount, Unity.Collections.Allocator.Temp);
                    data.GetIndices(indices, s, true);
                    arrays.submeshes.Add(indices.ToArray());
                }
                return true;
            }
        }

        // Meshes within the budget (or in SourceMeshes mode) are traced as they are; only their
        // hit attributes are packed using the shared runtime RayTracingGeometry packer.
        static RayTracingGeometry BakeDirect(Mesh mesh) => RayTracingGeometry.CreateFromMesh(mesh, runtime: false);

        static bool Start(Job job)
        {
            string builder = GeometryBaker.BuilderExecutable;
            if (!File.Exists(builder) || !TryRead(job.mesh, out MeshArrays arrays))
                return false;
            var twoSided = new List<bool>(arrays.submeshes.Count);
            for (int s = 0; s < arrays.submeshes.Count; s++)
            {
                Material material = job.materials != null && job.materials.Length > 0 ? job.materials[Math.Min(s, job.materials.Length - 1)] : null;
                bool foliage = material != null && material.HasFloat(ShaderIDs.MatFoliage) && material.GetFloat(ShaderIDs.MatFoliage) > 0.5f;
                twoSided.Add(foliage || material != null && material.HasFloat(ShaderIDs.MatCull) && Mathf.Approximately(material.GetFloat(ShaderIDs.MatCull), (float)CullMode.Off));
            }
            string folder = Path.Combine(Path.GetTempPath(), "GRRPRayTracing");
            Directory.CreateDirectory(folder);
            string id = Guid.NewGuid().ToString("N");
            job.input = Path.Combine(folder, id + ".grrpin");
            job.output = Path.Combine(folder, id + ".cut");
            GeometryBaker.WriteBuilderInput(job.input, arrays.positions, arrays.normals, arrays.uvs, arrays.colors, arrays.submeshes, twoSided);
            var info = new ProcessStartInfo(builder, $"lodcut \"{job.input}\" \"{job.output}\" {job.targetBudget}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = false,
                RedirectStandardOutput = false
            };
            job.process = Process.Start(info);
            s_Running = job;
            return job.process != null;
        }

        static bool PollRunning()
        {
            if (s_Running == null || !s_Running.process.HasExited)
                return false;
            Job job = s_Running;
            s_Running = null;
            return Finish(job);
        }

        static bool Finish(Job job)
        {
            try
            {
                if (job.process.ExitCode != 0 || !File.Exists(job.output))
                {
                    Fail(job.mesh, $"GRRPBuilder exit code 0x{job.process.ExitCode:X8}");
                    return false;
                }
                PartMesh cut = BuilderCut.Read(job.output, out _);
                if (cut == null)
                {
                    Fail(job.mesh, "invalid proxy output");
                    return false;
                }
                var proxy = new Mesh
                {
                    name = job.mesh.name + " (Ray Tracing)",
                    indexFormat = cut.vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
                };
                proxy.SetVertices(cut.vertices);
                proxy.SetNormals(cut.normals);
                proxy.SetUVs(0, cut.uv0);
                proxy.subMeshCount = cut.submeshes.Count;
                for (int s = 0; s < cut.submeshes.Count; s++)
                    proxy.SetTriangles(cut.submeshes[s], s, false);
                proxy.RecalculateBounds();
                return Store(job.mesh, RayTracingGeometry.Pack(proxy, cut.normals, cut.uv0, cut.submeshes, runtime: false), job.targetBudget, proxy);
            }
            finally
            {
                job.process.Dispose();
                File.Delete(job.input);
                File.Delete(job.output);
            }
        }

        static void Fail(Mesh mesh, string message)
        {
            s_Failed.Add(mesh);
            Debug.LogWarning($"GRRP: ray tracing geometry for '{(mesh != null ? mesh.name : "?")}' failed: {message}");
        }

        static bool Store(Mesh source, RayTracingGeometry geometry, int targetBudget, Mesh proxy = null)
        {
            if (geometry == null)
            {
                Fail(source, "mesh data is not accessible");
                return false;
            }
            geometry.sourceHash = SourceHash(source);
            geometry.triangleBudget = targetBudget;
            geometry.name = source.name;
            if (!AssetDatabase.IsValidFolder(kFolder))
            {
                if (!AssetDatabase.IsValidFolder("Assets/GRRPGenerated"))
                    AssetDatabase.CreateFolder("Assets", "GRRPGenerated");
                AssetDatabase.CreateFolder("Assets/GRRPGenerated", "RayTracing");
            }
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long localId);
            string path = $"{kFolder}/{SafeName(source.name)}_{guid}_{localId}.asset";
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            catalog.TryGetEntry(source, out var entry);
            if (entry.rayTracing != null && AssetDatabase.GetAssetPath(entry.rayTracing) == path)
                AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(geometry, path);
            if (proxy != null)
            {
                AssetDatabase.AddObjectToAsset(proxy, geometry);
                var serialized = new SerializedObject(proxy);
                serialized.FindProperty("m_IsReadable").boolValue = false;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            entry.mesh = source;
            entry.rayTracing = geometry;
            catalog.Set(entry);
            EditorUtility.SetDirty(catalog);
            s_Requested.Remove(source);
            return true;
        }

        static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Length > 48 ? name.Substring(0, 48) : name;
        }

        [MenuItem("Tools/GRRP/Bake Ray Tracing Geometry", priority = 21)]
        public static void BakeOpenScenes()
        {
            var sources = new List<(Mesh, Material[])>();
            foreach (var renderer in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                if (renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null)
                    sources.Add((filter.sharedMesh, renderer.sharedMaterials));
            foreach (var terrain in Terrain.activeTerrains)
                foreach (var prototype in terrain.terrainData.treePrototypes)
                    if (prototype.prefab != null)
                        foreach (var renderer in prototype.prefab.GetComponentsInChildren<MeshRenderer>())
                            if (renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null)
                                sources.Add((filter.sharedMesh, renderer.sharedMaterials));
            BakeMissing(sources);
            RevalidateCatalog();
            GRRPPipeline.Current?.RescanScene();
        }
    }
}
