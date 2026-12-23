using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace GRRP.Editor
{
    [InitializeOnLoad]
    public static class GeometryBaker
    {
        const uint kInputMagic = 0x494D5247u;
        const uint kInputVersion = 1;
        const uint kBuilderVersion = 16;
        const uint kVoxelBakeVersion = 2;
        const int kMaskSize = 256;
        const uint kInputVoxels = 1u;
        const uint kInputAlphaTransforms = 2u;
        const uint kSubmeshImpostor = 1u;
        const uint kSubmeshAlphaTest = 2u;
        const uint kTriangleCacheVersion = 2u;
        const uint kImpostorBakeVersion = 1u;
        const string kTriangleCacheExtension = ".grrptri";
        const string kImpostorCacheExtension = ".grrpimp";
        const string kVoxelCacheExtension = ".grrpvox";

        internal enum BakeStage
        {
            All,
            Voxels,
            Impostors
        }

        struct BakeSurface
        {
            public Material impostorMaterial;
            public Texture texture;
            public Vector4 alphaTransform;
            public float cutoff;
            public bool twoSided;
            public uint flags;
        }

        static BakeSurface SurfaceOf(Material material, Material impostorMaterial)
        {
            var surface = new BakeSurface { cutoff = 0.5f, alphaTransform = new Vector4(1f, 1f, 0f, 0f) };
            if (material == null)
                return surface;
            bool foliage = material.HasFloat("_Foliage") && material.GetFloat("_Foliage") > 0.5f;
            surface.twoSided = foliage || (material.HasFloat("_Cull") && Mathf.Approximately(material.GetFloat("_Cull"), 0f));
            if (impostorMaterial != null)
            {
                surface.flags |= kSubmeshImpostor;
                surface.impostorMaterial = impostorMaterial;
            }
            bool masked = material.IsKeywordEnabled("_ALPHATEST_ON") || material.HasFloat("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f;
            if (!masked)
                return surface;
            surface.flags |= kSubmeshAlphaTest;
            surface.cutoff = material.HasFloat("_Cutoff") ? material.GetFloat("_Cutoff") :
                material.HasFloat("_AlphaClipThreshold") ? material.GetFloat("_AlphaClipThreshold") : 0.5f;
            string property = material.HasTexture("_BaseMap") ? "_BaseMap" : material.HasTexture("_MainTex") ? "_MainTex" : null;
            if (property != null)
            {
                surface.texture = material.GetTexture(property);
                Vector2 scale = material.GetTextureScale(property), offset = material.GetTextureOffset(property);
                surface.alphaTransform = new Vector4(scale.x, scale.y, offset.x, offset.y);
            }
            return surface;
        }

        sealed class Job
        {
            public Mesh mesh;
            public BakeSurface[] surfaces;
            public string triangleCache;
            public string impostorCache;
            public string voxelCache;
            public string file;
            public string inputPath;
            public string outputPath;
            public int voxelResolution;
            public int positionPrecision;
            public uint sourceHash;
            public Process process;
            public string error;
            public bool invalidated;
        }

        static readonly Dictionary<Mesh, Job> s_Active = new Dictionary<Mesh, Job>();
        static readonly Queue<Job> s_Pending = new Queue<Job>();
        static readonly List<Job> s_Running = new List<Job>();
        static readonly HashSet<Mesh> s_Failed = new HashSet<Mesh>();
        static bool s_CatalogDirty;
        static int s_ProgressId = -1;

        public static bool AutoBake = true;
        public static int ActiveJobs => s_Running.Count + s_Pending.Count;

        static GeometryBaker()
        {
            SceneSystem.GeometryMissing += OnGeometryMissing;
            EditorApplication.update += Update;
            EditorApplication.delayCall += DropIncompatibleGeometry;
        }

        public static int PruneCache()
        {
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null || !Directory.Exists(GeometryCatalog.CacheFolder))
                return 0;
            if (catalog.RemoveMissing())
            {
                EditorUtility.SetDirty(catalog);
                AssetDatabase.SaveAssetIfDirty(catalog);
            }
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in catalog.Entries)
                if (!string.IsNullOrEmpty(entry.file))
                    referenced.Add(entry.file);
            int removed = 0;
            foreach (string file in Directory.GetFiles(GeometryCatalog.CacheFolder, "*.grrpgeo"))
            {
                if (referenced.Contains(Path.GetFileName(file)))
                    continue;
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            if (Directory.Exists(TempFolder) && s_Running.Count == 0)
            {
                foreach (string file in Directory.GetFiles(TempFolder))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            return removed;
        }

        static void DropIncompatibleGeometry()
        {
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null)
                return;
            if (catalog.BuilderVersion != kBuilderVersion)
            {
                catalog.BuilderVersion = kBuilderVersion;
                EditorUtility.SetDirty(catalog);
                ClearCache();
                return;
            }
            var stale = new List<Mesh>();
            var header = new byte[12];
            foreach (var entry in catalog.Entries)
            {
                if (entry.mesh == null || string.IsNullOrEmpty(entry.file))
                    continue;
                string path = catalog.GetPath(entry);
                bool compatible = false;
                try
                {
                    using var stream = File.OpenRead(path);
                    compatible = stream.Read(header, 0, header.Length) == header.Length
                        && BitConverter.ToUInt32(header, 0) == GeometryFormat.Magic
                        && BitConverter.ToUInt32(header, 4) == GeometryFormat.FileVersion
                        && BitConverter.ToUInt32(header, 8) == GeometryFormat.LayoutVersion;
                }
                catch (IOException)
                {
                }
                if (!compatible)
                    stale.Add(entry.mesh);
            }
            if (stale.Count == 0)
                return;
            foreach (var mesh in stale)
                Invalidate(mesh);
            GRRPPipeline.Current?.RescanScene();
        }

        static string BuilderPath => Path.GetFullPath(Path.Combine(Application.dataPath, "GRRP", "Tools~", "GRRPBuilder.exe"));
        internal static string BuilderExecutable => BuilderPath;

        internal static void WriteBuilderInput(string path, Vector3[] positions, Vector3[] normals, Vector2[] uvs, Color32[] colors, IReadOnlyList<int[]> submeshes, IReadOnlyList<bool> twoSided)
        {
            int indexCount = 0;
            foreach (var indices in submeshes)
                indexCount += indices.Length - indices.Length % 3;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            using var writer = new BinaryWriter(stream);
            writer.Write(kInputMagic);
            writer.Write(kInputVersion);
            writer.Write((uint)positions.Length);
            writer.Write((uint)indexCount);
            writer.Write((uint)submeshes.Count);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(16u);
            writer.Flush();
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(positions.AsSpan()));
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(normals.AsSpan()));
            var tangents = new Vector4[positions.Length];
            for (int i = 0; i < tangents.Length; i++)
                tangents[i] = new Vector4(1f, 0f, 0f, 1f);
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(tangents.AsSpan()));
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(uvs.AsSpan()));
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(colors.AsSpan()));
            uint start = 0;
            for (int s = 0; s < submeshes.Count; s++)
            {
                uint count = (uint)(submeshes[s].Length - submeshes[s].Length % 3);
                writer.Write(start);
                writer.Write(count);
                writer.Write(0u);
                writer.Write(0u);
                writer.Write(0.5f);
                writer.Write(twoSided[s] ? 1u : 0u);
                writer.Write(0u);
                writer.Write(0u);
                start += count;
            }
            writer.Flush();
            foreach (var indices in submeshes)
                stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices.AsSpan(0, indices.Length - indices.Length % 3)));
        }
        static string TempFolder => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "GRRP", "Temp"));

        static void OnGeometryMissing(Mesh mesh, Material[] materials)
        {
            if (!AutoBake || mesh == null || s_Active.ContainsKey(mesh) || s_Failed.Contains(mesh))
                return;
            Enqueue(mesh, materials);
        }

        public static void Enqueue(Mesh mesh, Material[] materials)
        {
            if (mesh == null || s_Active.ContainsKey(mesh))
                return;
            Job job = CreateJob(mesh, materials);
            if (job == null)
            {
                s_Failed.Add(mesh);
                return;
            }
            s_Active.Add(mesh, job);
            s_Pending.Enqueue(job);
        }

        static int PositionPrecision => GraphicsSettings.defaultRenderPipeline is GRRPAsset asset ? Mathf.Clamp(asset.geometry.positionPrecision, 10, 16) : 14;

        static string StableKey(UnityEngine.Object asset)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId))
                return asset.name;
            string path = AssetDatabase.GetAssetPath(asset);
            return guid + ":" + localId + ":" + (string.IsNullOrEmpty(path) ? "" : AssetDatabase.GetAssetDependencyHash(path).ToString());
        }

        static Job CreateJob(Mesh mesh, Material[] materials, BakeStage stage = BakeStage.All, GeometryCatalog.Entry previous = default)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId))
                return null;
            string path = AssetDatabase.GetAssetPath(mesh);
            Hash128 dependency = string.IsNullOrEmpty(path) || path.StartsWith("Library/", StringComparison.Ordinal) ? default : AssetDatabase.GetAssetDependencyHash(path);

            int voxelResolution = stage == BakeStage.Impostors ? previous.voxelResolution : VoxelBakeSettings.ResolutionForMesh(mesh, materials);

            var surfaces = new BakeSurface[mesh.subMeshCount];
            bool impostors = false;
            var source = new Hash128();
            source.Append(guid);
            source.Append(localId);
            source.Append(mesh.vertexCount);
            source.Append(mesh.subMeshCount);
            var triangles = source;
            int positionPrecision = PositionPrecision;
            triangles.Append(kBuilderVersion);
            triangles.Append(kTriangleCacheVersion);
            triangles.Append(positionPrecision);
            var impostor = source;
            impostor.Append(kImpostorBakeVersion);
            var voxels = source;
            voxels.Append(kVoxelBakeVersion);
            voxels.Append(voxelResolution);
            for (int i = 0; i < surfaces.Length; i++)
            {
                Material material = materials != null && materials.Length != 0 ? materials[Math.Min(i, materials.Length - 1)] : null;
                Material impostorMaterial = MaterialRegistry.UsesImpostor(material) ? material : null;
                if (stage == BakeStage.Voxels)
                {
                    var baked = previous.impostorMaterials;
                    impostorMaterial = baked != null && i < baked.Length ? baked[i] : null;
                }
                BakeSurface surface = surfaces[i] = SurfaceOf(material, impostorMaterial);
                bool useImpostor = (surface.flags & kSubmeshImpostor) != 0;
                impostors |= useImpostor;
                triangles.Append(surface.twoSided ? 1u : 0u);
                triangles.Append(surface.flags & kSubmeshAlphaTest);
                impostor.Append(surface.flags);
                if (useImpostor)
                    AppendSurface(ref impostor, surface);
                if (voxelResolution != 0)
                    AppendSurface(ref voxels, surface);
            }
            var hash = triangles;
            hash.Append(dependency.ToString());
            hash.Append(voxels.ToString());
            if (impostors)
                hash.Append(impostor.ToString());
            string file = hash + ".grrpgeo";
            return new Job
            {
                mesh = mesh,
                surfaces = surfaces,
                triangleCache = Path.Combine(GeometryCatalog.CacheFolder, triangles + kTriangleCacheExtension),
                impostorCache = impostors ? Path.Combine(GeometryCatalog.CacheFolder, impostor + kImpostorCacheExtension) : null,
                voxelCache = voxelResolution > 0 ? Path.Combine(GeometryCatalog.CacheFolder, voxels + kVoxelCacheExtension) : null,
                file = file,
                outputPath = Path.Combine(GeometryCatalog.CacheFolder, file),
                inputPath = Path.Combine(TempFolder, hash + ".grrpin"),
                voxelResolution = voxelResolution,
                positionPrecision = positionPrecision,
                sourceHash = (uint)hash.GetHashCode()
            };
        }

        static bool SameImpostorMaterials(Material[] previous, BakeSurface[] surfaces)
        {
            for (int i = 0; i < surfaces.Length; i++)
                if ((previous != null && i < previous.Length ? previous[i] : null) != surfaces[i].impostorMaterial)
                    return false;
            return true;
        }

        static void AppendSurface(ref Hash128 hash, in BakeSurface surface)
        {
            hash.Append(surface.twoSided ? 1u : 0u);
            hash.Append(surface.cutoff);
            hash.Append(surface.alphaTransform.x);
            hash.Append(surface.alphaTransform.y);
            hash.Append(surface.alphaTransform.z);
            hash.Append(surface.alphaTransform.w);
            hash.Append(surface.texture != null ? StableKey(surface.texture) : "none");
        }

        static void Update()
        {
            if (s_Pending.Count == 0 && s_Running.Count == 0)
            {
                FlushCatalog();
                if (s_ProgressId >= 0)
                {
                    Progress.Remove(s_ProgressId);
                    s_ProgressId = -1;
                }
                return;
            }

            int limit = Mathf.Clamp(SystemInfo.processorCount / 2, 1, 4);
            while (s_Running.Count < limit && s_Pending.Count > 0)
            {
                Job job = s_Pending.Dequeue();
                if (!Start(job))
                    Finish(job, false);
                else if (job.process == null)
                    Finish(job, true);
            }

            for (int i = s_Running.Count - 1; i >= 0; i--)
            {
                Job job = s_Running[i];
                if (!job.process.HasExited)
                    continue;
                s_Running.RemoveAt(i);
                bool ok = job.process.ExitCode == 0 && File.Exists(job.outputPath);
                if (!ok)
                    job.error = BuilderError(job.process.StandardError.ReadToEnd(), job.process.ExitCode);
                job.process.Dispose();
                Finish(job, ok);
            }

            if (s_ProgressId < 0)
                s_ProgressId = Progress.Start("GRRP Geometry", "Building cluster LOD", Progress.Options.Indefinite);
            Progress.SetDescription(s_ProgressId, $"{s_Running.Count} building, {s_Pending.Count} queued");
        }

        static string BuilderError(string stderr, int exitCode)
        {
            stderr = stderr?.Trim();
            string code = $"exit code 0x{exitCode:X8}";
            return string.IsNullOrEmpty(stderr) ? code : $"{stderr} ({code})";
        }

        static bool Start(Job job)
        {
            if (job.invalidated)
                return false;
            if (File.Exists(job.outputPath))
                return true;
            if (!File.Exists(BuilderPath))
            {
                job.error = "GRRPBuilder.exe is missing; run Assets/GRRP/Native~/Build.ps1";
                return false;
            }
            try
            {
                Directory.CreateDirectory(TempFolder);
                Directory.CreateDirectory(GeometryCatalog.CacheFolder);
                if (!Export(job))
                    return false;
                string args = $"\"{job.inputPath}\" \"{job.outputPath}\" --triangle-cache \"{job.triangleCache}\"";
                if (job.impostorCache != null)
                    args += $" --impostor-cache \"{job.impostorCache}\"";
                if (job.voxelCache != null)
                    args += $" --voxel-cache \"{job.voxelCache}\"";
                var info = new ProcessStartInfo(BuilderPath, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = false
                };
                job.process = Process.Start(info);
                if (job.process == null)
                    return false;
                try
                {
                    job.process.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
                catch (Exception)
                {
                }
                s_Running.Add(job);
                return true;
            }
            catch (Exception e)
            {
                job.error = e.Message;
                return false;
            }
        }

        static void Finish(Job job, bool ok)
        {
            try
            {
                if (File.Exists(job.inputPath) && (ok || Environment.GetEnvironmentVariable("GRRP_KEEP_BAKE_INPUT") != "1"))
                    File.Delete(job.inputPath);
            }
            catch (IOException)
            {
            }

            if (job.invalidated)
            {
                s_Active.Remove(job.mesh);
                GRRPPipeline.Current?.ReevaluateMesh(job.mesh);
                return;
            }
            if (!ok)
            {
                s_Active.Remove(job.mesh);
                s_Failed.Add(job.mesh);
                Debug.LogWarning($"GRRP: cluster build failed for '{(job.mesh != null ? job.mesh.name : "?")}': {job.error}");
                return;
            }

            try
            {
                GeometryPageCompressor.Compress(job.outputPath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP: pages of '{job.mesh.name}' stay uncompressed: {e.Message}");
            }

            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            catalog.TryGetEntry(job.mesh, out var entry);
            string previousFieldStamp = entry.distanceField != null ? entry.distanceField.name : null;
            Texture2D distanceField = MeshDistanceFieldBaker.Ensure(job.mesh, out Vector3Int fieldSize, out Texture2D fieldSlots);
            entry.mesh = job.mesh;
            entry.file = job.file;
            entry.voxelResolution = job.voxelResolution;
            entry.sourceHash = job.sourceHash;
            entry.impostorMaterials = job.impostorCache != null
                ? Array.ConvertAll(job.surfaces, surface => surface.impostorMaterial) : null;
            if (distanceField != null)
            {
                if (entry.distanceField != distanceField || previousFieldStamp != distanceField.name || !entry.distanceFieldGeometryHash.isValid)
                    DistanceFieldMeshSignature.TryCompute(job.mesh, out entry.distanceFieldGeometryHash);
                entry.distanceField = distanceField;
                entry.distanceFieldSlots = fieldSlots;
                entry.distanceFieldSize = fieldSize;
            }
            catalog.Set(entry);
            EditorUtility.SetDirty(catalog);
            s_CatalogDirty = true;
            s_Active.Remove(job.mesh);
            GRRPPipeline.Current?.ReevaluateMesh(job.mesh);
        }

        static void FlushCatalog()
        {
            if (!s_CatalogDirty)
                return;
            s_CatalogDirty = false;
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            AssetDatabase.SaveAssetIfDirty(catalog);
        }

        public static void BakeImmediately(IEnumerable<(Mesh mesh, Material[] materials)> items)
        {
            var jobs = new List<Job>();
            foreach (var (mesh, materials) in items)
            {
                if (mesh == null || s_Active.ContainsKey(mesh))
                    continue;
                Job job = CreateJob(mesh, materials);
                if (job != null)
                    jobs.Add(job);
            }
            BakeJobs(jobs);
        }

        static void BakeJobs(List<Job> jobs)
        {
            try
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    Job job = jobs[i];
                    if (s_Active.ContainsKey(job.mesh))
                        continue;
                    s_Active.Add(job.mesh, job);
                    EditorUtility.DisplayProgressBar("GRRP", "Building cluster LOD for " + job.mesh.name, (float)i / Math.Max(1, jobs.Count));
                    if (!Start(job))
                    {
                        Finish(job, false);
                        continue;
                    }
                    if (job.process != null)
                    {
                        string error = job.process.StandardError.ReadToEnd();
                        job.process.WaitForExit();
                        s_Running.Remove(job);
                        bool ok = job.process.ExitCode == 0 && File.Exists(job.outputPath);
                        job.error = BuilderError(error, job.process.ExitCode);
                        job.process.Dispose();
                        Finish(job, ok);
                    }
                    else
                    {
                        Finish(job, File.Exists(job.outputPath));
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                FlushCatalog();
            }
        }

        internal static void Invalidate(Mesh mesh)
        {
            if (s_Active.TryGetValue(mesh, out Job job))
                job.invalidated = true;
            s_Failed.Remove(mesh);
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            if (catalog.RemoveRaster(mesh))
                s_CatalogDirty = true;
        }

        public static void ResetFailures()
        {
            s_Failed.Clear();
        }

        static unsafe void WriteSpan<T>(FileStream stream, NativeArray<T> data) where T : struct
        {
            if (data.Length == 0)
                return;
            var span = new ReadOnlySpan<byte>(data.GetUnsafeReadOnlyPtr(), data.Length * UnsafeUtility.SizeOf<T>());
            stream.Write(span);
        }

        static void WriteUInt(BinaryWriter writer, uint value) => writer.Write(value);

        static bool Export(Job job)
        {
            Mesh mesh = job.mesh;
            Mesh.MeshDataArray dataArray;
            try
            {
                dataArray = MeshUtility.AcquireReadOnlyMeshData(mesh);
            }
            catch (Exception e)
            {
                job.error = "mesh data is not accessible (" + e.Message + ")";
                return false;
            }

            var temporaries = new List<IDisposable>();
            try
            {
                Mesh.MeshData data = dataArray[0];
                int vertexCount = data.vertexCount;
                int submeshCount = data.subMeshCount;
                if (vertexCount == 0 || submeshCount == 0)
                {
                    job.error = "mesh is empty";
                    return false;
                }

                var positions = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
                temporaries.Add(positions);
                var normals = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
                temporaries.Add(normals);
                var tangents = new NativeArray<Vector4>(vertexCount, Allocator.Temp);
                temporaries.Add(tangents);
                var uvs = new NativeArray<Vector2>(vertexCount, Allocator.Temp);
                temporaries.Add(uvs);
                var colors = new NativeArray<Color32>(vertexCount, Allocator.Temp);
                temporaries.Add(colors);
                data.GetVertices(positions);
                if (data.HasVertexAttribute(VertexAttribute.Normal))
                    data.GetNormals(normals);
                else
                    for (int i = 0; i < vertexCount; i++)
                        normals[i] = Vector3.up;
                if (data.HasVertexAttribute(VertexAttribute.Tangent))
                    data.GetTangents(tangents);
                else
                    for (int i = 0; i < vertexCount; i++)
                        tangents[i] = new Vector4(1, 0, 0, 1);
                if (data.HasVertexAttribute(VertexAttribute.TexCoord0))
                    data.GetUVs(0, uvs);
                if (data.HasVertexAttribute(VertexAttribute.Color))
                    data.GetColors(colors);
                else
                    for (int i = 0; i < vertexCount; i++)
                        colors[i] = new Color32(255, 255, 255, 255);

                var submeshes = new (uint start, uint count)[submeshCount];
                int totalIndices = 0;
                for (int s = 0; s < submeshCount; s++)
                {
                    SubMeshDescriptor desc = data.GetSubMesh(s);
                    int count = desc.topology == MeshTopology.Triangles ? desc.indexCount - desc.indexCount % 3 : 0;
                    submeshes[s] = ((uint)totalIndices, (uint)count);
                    totalIndices += count;
                }
                using var indices = new NativeArray<int>(Math.Max(1, totalIndices), Allocator.Temp);
                for (int s = 0; s < submeshCount; s++)
                {
                    if (submeshes[s].count == 0)
                        continue;
                    using var sub = new NativeArray<int>(data.GetSubMesh(s).indexCount, Allocator.Temp);
                    data.GetIndices(sub, s, true);
                    NativeArray<int>.Copy(sub, 0, indices, (int)submeshes[s].start, (int)submeshes[s].count);
                }

                var masks = new byte[submeshCount][];
                var captured = new Dictionary<Texture, byte[]>();
                bool bakeImpostor = job.impostorCache != null;
                for (int s = 0; s < submeshCount; s++)
                {
                    BakeSurface surface = job.surfaces[s];
                    if (surface.texture == null || (job.voxelResolution == 0 &&
                        (!bakeImpostor || (surface.flags & kSubmeshImpostor) == 0)))
                        continue;
                    if (!captured.TryGetValue(surface.texture, out byte[] mask))
                        captured.Add(surface.texture, mask = CaptureAlpha(surface.texture));
                    masks[s] = mask;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(job.inputPath));
                using var stream = new FileStream(job.inputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                using var writer = new BinaryWriter(stream);
                WriteUInt(writer, kInputMagic);
                WriteUInt(writer, kInputVersion);
                WriteUInt(writer, (uint)vertexCount);
                WriteUInt(writer, (uint)totalIndices);
                WriteUInt(writer, (uint)submeshCount);
                WriteUInt(writer, kInputAlphaTransforms | (job.voxelResolution > 0 ? kInputVoxels : 0u));
                WriteUInt(writer, (uint)job.voxelResolution);
                WriteUInt(writer, (uint)job.positionPrecision);
                writer.Flush();
                WriteSpan(stream, positions);
                WriteSpan(stream, normals);
                WriteSpan(stream, tangents);
                WriteSpan(stream, uvs);
                WriteSpan(stream, colors);
                for (int s = 0; s < submeshCount; s++)
                {
                    int size = masks[s] != null ? kMaskSize : 0;
                    WriteUInt(writer, submeshes[s].start);
                    WriteUInt(writer, submeshes[s].count);
                    WriteUInt(writer, (uint)size);
                    WriteUInt(writer, (uint)size);
                    writer.Write(job.surfaces[s].cutoff);
                    WriteUInt(writer, job.surfaces[s].twoSided ? 1u : 0u);
                    WriteUInt(writer, job.surfaces[s].flags);
                    WriteUInt(writer, 0);
                }
                writer.Flush();
                if (totalIndices > 0)
                    WriteSpan(stream, indices.GetSubArray(0, totalIndices));
                for (int s = 0; s < submeshCount; s++)
                    if (masks[s] != null)
                        stream.Write(masks[s], 0, masks[s].Length);
                foreach (var surface in job.surfaces)
                {
                    writer.Write(surface.alphaTransform.x);
                    writer.Write(surface.alphaTransform.y);
                    writer.Write(surface.alphaTransform.z);
                    writer.Write(surface.alphaTransform.w);
                }
                return true;
            }
            finally
            {
                foreach (var temporary in temporaries)
                    temporary.Dispose();
                dataArray.Dispose();
            }
        }

        static byte[] CaptureAlpha(Texture source)
        {
            if (source == null)
                return null;
            Shader shader = Shader.Find("Hidden/GRRP/Utility");
            if (shader == null)
                return null;
            var blit = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            var rt = RenderTexture.GetTemporary(kMaskSize, kMaskSize, 0, GraphicsFormat.R8G8B8A8_UNorm);
            var previous = RenderTexture.active;
            try
            {
                blit.SetTexture("_SourceTexture", source);
                Graphics.Blit(source, rt, blit, 0);
                RenderTexture.active = rt;
                var readback = new Texture2D(kMaskSize, kMaskSize, TextureFormat.RGBA32, false, true);
                readback.ReadPixels(new Rect(0, 0, kMaskSize, kMaskSize), 0, 0);
                readback.Apply(false);
                Color32[] pixels = readback.GetPixels32();
                UnityEngine.Object.DestroyImmediate(readback);
                var mask = new byte[kMaskSize * kMaskSize];
                bool flip = SystemInfo.graphicsUVStartsAtTop;
                for (int y = 0; y < kMaskSize; y++)
                {
                    int row = (flip ? kMaskSize - 1 - y : y) * kMaskSize;
                    for (int x = 0; x < kMaskSize; x++)
                        mask[y * kMaskSize + x] = pixels[row + x].r;
                }
                return mask;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(blit);
            }
        }

        [MenuItem("Tools/GRRP/Bake Scene Geometry", priority = 20)]
        public static void BakeScene() => BakeScene(null);

        internal static void BakeScene(ISet<Material> selectedMaterials, BakeStage stage = BakeStage.All)
        {
            ResetFailures();
            var sources = new Dictionary<Mesh, (Material[] materials, int resolution, int impostors)>();
            var selectedMeshes = selectedMaterials != null ? new HashSet<Mesh>() : null;
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();

            void CollectMesh(Mesh mesh, Material[] materials)
            {
                if (mesh == null || materials == null || materials.Length == 0)
                    return;
                foreach (var material in materials)
                    if (!MaterialRegistry.IsCompatible(material))
                        return;

                int impostors = 0;
                for (int i = 0; i < Math.Min(mesh.subMeshCount, materials.Length); i++)
                {
                    if (selectedMeshes != null && selectedMaterials.Contains(materials[i]))
                        selectedMeshes.Add(mesh);
                    if (MaterialRegistry.UsesImpostor(materials[i]))
                        impostors++;
                }
                int resolution = VoxelBakeSettings.ResolutionForMesh(mesh, materials);
                if (!sources.TryGetValue(mesh, out var previous) || resolution > previous.resolution ||
                    (resolution == previous.resolution && impostors > previous.impostors))
                    sources[mesh] = (materials, resolution, impostors);
            }

            void CollectRenderer(MeshRenderer renderer)
            {
                if (renderer != null && renderer.TryGetComponent(out MeshFilter filter))
                    CollectMesh(filter.sharedMesh, renderer.sharedMaterials);
            }

            void CollectAssembly(GRRPAssembly assembly)
            {
                if (assembly == null || !assembly.IsValid)
                    return;
                foreach (var part in assembly.parts)
                    CollectMesh(part.mesh, part.materials);
            }

            foreach (var renderer in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                CollectRenderer(renderer);
                if (renderer != null && renderer.TryGetComponent(out GRRPAssembly assembly))
                    CollectAssembly(assembly);
            }
            foreach (var terrain in UnityEngine.Object.FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (terrain.terrainData == null)
                    continue;
                foreach (var prototype in terrain.terrainData.treePrototypes)
                    if (prototype.prefab != null)
                        foreach (var renderer in prototype.prefab.GetComponentsInChildren<MeshRenderer>(true))
                        {
                            CollectRenderer(renderer);
                            if (renderer.TryGetComponent(out GRRPAssembly assembly))
                                CollectAssembly(assembly);
                        }
                terrain.TryGetComponent(out GRRPTerrainDetailPrefabs detailOverrides);
                DetailPrototype[] details = terrain.terrainData.detailPrototypes;
                for (int i = 0; i < details.Length; i++)
                {
                    GameObject prefab = detailOverrides != null ? detailOverrides.PrefabFor(i) : null;
                    if (prefab == null && details[i].usePrototypeMesh)
                        prefab = details[i].prototype;
                    if (prefab != null)
                        foreach (var renderer in prefab.GetComponentsInChildren<MeshRenderer>(true))
                        {
                            CollectRenderer(renderer);
                            if (renderer.TryGetComponent(out GRRPAssembly assembly))
                                CollectAssembly(assembly);
                        }
                }
            }
            var jobs = new List<Job>();
            foreach (var pair in sources)
            {
                Mesh mesh = pair.Key;
                if (selectedMeshes != null && !selectedMeshes.Contains(mesh))
                    continue;
                bool cooked = catalog.TryGet(mesh, out GeometryCatalog.Entry entry);
                Job job = CreateJob(mesh, pair.Value.materials, stage, cooked ? entry : default);
                if (job == null)
                    continue;
                if (!cooked || entry.file != job.file ||
                    !SameImpostorMaterials(entry.impostorMaterials, job.surfaces))
                    jobs.Add(job);
            }
            if (selectedMeshes != null && selectedMeshes.Count == 0)
                Debug.LogWarning("GRRP: open a scene that uses the selected materials to rebake their meshes.");
            BakeJobs(jobs);
            GRRPPipeline.Current?.RescanScene();
        }

        [MenuItem("Tools/GRRP/Rebake All Geometry", priority = 21)]
        public static void RebakeAll()
        {
            ClearCache();
            BakeScene();
        }

        [MenuItem("Tools/GRRP/Clear Geometry Cache", priority = 40)]
        public static void ClearCache()
        {
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            foreach (var entry in new List<GeometryCatalog.Entry>(catalog.Entries))
                catalog.RemoveRaster(entry.mesh);
            catalog.RemoveMissing();
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);
            ResetFailures();
            try
            {
                if (Directory.Exists(GeometryCatalog.CacheFolder))
                    foreach (var file in Directory.EnumerateFiles(GeometryCatalog.CacheFolder))
                    {
                        string extension = Path.GetExtension(file);
                        if (extension == ".grrpgeo" || extension == kTriangleCacheExtension || extension == kImpostorCacheExtension || extension == kVoxelCacheExtension)
                            File.Delete(file);
                    }
            }
            catch (IOException e)
            {
                Debug.LogWarning("GRRP: some cached files are in use and were not deleted: " + e.Message);
            }
            GRRPPipeline.Current?.RescanScene();
        }
    }
}
