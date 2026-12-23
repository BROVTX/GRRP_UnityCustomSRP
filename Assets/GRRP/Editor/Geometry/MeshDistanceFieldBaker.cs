using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    // Store Z slices in rows so rectangular fields can share an atlas layer.
    sealed class MeshDistanceFieldBaker : AssetPostprocessor
    {
        static string Version(Mesh mesh) => mesh.subMeshCount > 1 ? "SDF5_" : "SDF3_";
        const string kFolder = "Assets/GRRPGenerated/DistanceFields";
        static readonly HashSet<string> s_Imports = new HashSet<string>();
        static readonly Queue<Mesh> s_Pending = new Queue<Mesh>();
        static readonly HashSet<Mesh> s_Requested = new HashSet<Mesh>();
        static int s_MigrationIndex;

        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] from)
        {
            foreach (string path in imported)
                if (AssetImporter.GetAtPath(path) is ModelImporter or Import.MegaPlantImporter || AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(Mesh))
                    s_Imports.Add(path);
            if (s_Imports.Count > 0)
            {
                EditorApplication.delayCall -= BakeImports;
                EditorApplication.delayCall += BakeImports;
            }
        }

        static void BakeImports()
        {
            var paths = new List<string>(s_Imports);
            s_Imports.Clear();
            var catalog = GRRPProjectSetup.EnsureCatalog();
            bool dirty = false;
            foreach (string path in paths)
                foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (obj is Mesh mesh)
                    {
                        s_Requested.Remove(mesh);
                        dirty |= BakeToCatalog(catalog, mesh);
                    }
            if (dirty)
                AssetDatabase.SaveAssetIfDirty(catalog);
        }

        [InitializeOnLoadMethod]
        static void Initialize()
        {
            SceneSystem.DistanceFieldMissing += QueueMissing;
            EditorApplication.delayCall += () =>
            {
                GRRPProjectSetup.EnsureCatalog();
                s_MigrationIndex = 0;
                EditorApplication.update -= UpdateFields;
                EditorApplication.update += UpdateFields;
            };
        }

        static void QueueMissing(Mesh mesh)
        {
            if (mesh == null || !EditorUtility.IsPersistent(mesh) || !s_Requested.Add(mesh))
                return;
            s_Pending.Enqueue(mesh);
            EditorApplication.update -= UpdateFields;
            EditorApplication.update += UpdateFields;
        }

        static void UpdateFields()
        {
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null)
                catalog = GRRPProjectSetup.EnsureCatalog();
            double deadline = EditorApplication.timeSinceStartup + 0.008;
            bool dirty = false;
            while (s_Pending.Count > 0 && EditorApplication.timeSinceStartup < deadline)
            {
                Mesh mesh = s_Pending.Dequeue();
                if (mesh == null || catalog.TryGetDistanceField(mesh, out _))
                    continue;
                dirty |= BakeToCatalog(catalog, mesh);
            }
            while (s_MigrationIndex < catalog.Entries.Count && EditorApplication.timeSinceStartup < deadline)
            {
                var entry = catalog.Entries[s_MigrationIndex++];
                if (entry.mesh == null || (entry.distanceField != null && entry.distanceField.name.StartsWith(Version(entry.mesh), StringComparison.Ordinal) &&
                    (entry.mesh.subMeshCount <= 1 || (entry.distanceFieldSlots != null && entry.distanceFieldSlots.format == MeshDistanceField.MaterialIdFormat)) &&
                    entry.distanceFieldSize.x > 0 && entry.distanceFieldGeometryHash.isValid))
                    continue;
                dirty |= BakeToCatalog(catalog, entry.mesh);
            }
            if (dirty)
                AssetDatabase.SaveAssetIfDirty(catalog);
            if (s_Pending.Count == 0 && s_MigrationIndex >= catalog.Entries.Count)
                EditorApplication.update -= UpdateFields;
        }

        static bool BakeToCatalog(GeometryCatalog catalog, Mesh mesh)
        {
            Texture2D texture = Ensure(mesh, out Vector3Int size, out Texture2D slots);
            if (texture == null)
                return false;
            catalog.TryGetEntry(mesh, out var entry);
            entry.mesh = mesh;
            entry.distanceField = texture;
            entry.distanceFieldSlots = slots;
            entry.distanceFieldSize = size;
            DistanceFieldMeshSignature.TryCompute(mesh, out entry.distanceFieldGeometryHash);
            catalog.Set(entry);
            EditorUtility.SetDirty(catalog);
            return true;
        }

        internal static Texture2D Ensure(Mesh mesh, out Vector3Int size, out Texture2D slots)
        {
            slots = null;
            size = default;
            if (mesh == null || mesh.vertexCount == 0 || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long id))
                return null;
            string path = $"{kFolder}/{guid}_{id}.asset";
            string source = AssetDatabase.GetAssetPath(mesh);
            size = MeshDistanceField.Layout(mesh.bounds, out float cell);
            if (cell <= 1e-8f)
                return null;
            string stamp = Version(mesh) + AssetDatabase.GetAssetDependencyHash(source);
            int columns = MeshDistanceField.SliceColumns(size);
            int width = size.x * columns;
            int height = size.y * ((size.z + columns - 1) / columns);
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            string slotPath = $"{kFolder}/{guid}_{id}_slots.asset";
            if (mesh.subMeshCount > 1)
                slots = AssetDatabase.LoadAssetAtPath<Texture2D>(slotPath);
            if ((mesh.subMeshCount <= 1 || (slots != null && slots.format == MeshDistanceField.MaterialIdFormat && slots.name == stamp && slots.width == width && slots.height == height)) &&
                texture != null && texture.name == stamp && texture.width == width && texture.height == height)
                return texture;
            try
            {
                byte[] field = Bake(mesh, size, cell, columns, width, height, out ushort[] slotIds);
                if (field == null)
                    return null;
                if (!AssetDatabase.IsValidFolder("Assets/GRRPGenerated"))
                    AssetDatabase.CreateFolder("Assets", "GRRPGenerated");
                if (!AssetDatabase.IsValidFolder(kFolder))
                    AssetDatabase.CreateFolder("Assets/GRRPGenerated", "DistanceFields");
                bool create = texture == null;
                if (create)
                    texture = new Texture2D(width, height, TextureFormat.R8, false, true);
                else if ((texture.width != width || texture.height != height) && !texture.Reinitialize(width, height, TextureFormat.R8, false))
                    return null;
                texture.name = stamp;
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.filterMode = FilterMode.Bilinear;
                texture.SetPixelData(field, 0);
                texture.Apply(false, false);
                if (create)
                    AssetDatabase.CreateAsset(texture, path);
                EditorUtility.SetDirty(texture);
                AssetDatabase.SaveAssetIfDirty(texture);
                slots = slotIds != null ? SaveMaterialIds(slots, slotIds, slotPath, stamp, width, height, mesh) : null;
                return texture;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP: distance field for '{mesh.name}' could not be baked: {e.Message}", mesh);
                return null;
            }
        }

        static Texture2D SaveMaterialIds(Texture2D texture, ushort[] ids, string path, string stamp, int width, int height, Mesh mesh)
        {
            try
            {
                TextureFormat format = MeshDistanceField.MaterialIdFormat;
                bool create = texture == null;
                if (create)
                    texture = new Texture2D(width, height, format, false, true);
                else if ((texture.width != width || texture.height != height || texture.format != format) &&
                    !texture.Reinitialize(width, height, format, false))
                    return null;
                texture.name = stamp;
                texture.SetPixelData(ids, 0);
                texture.Apply(false, false);
                if (create)
                    AssetDatabase.CreateAsset(texture, path);
                EditorUtility.SetDirty(texture);
                AssetDatabase.SaveAssetIfDirty(texture);
                return texture;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP: SDF material IDs for '{mesh.name}' could not be saved: {e.Message}", mesh);
                return null;
            }
        }

        static byte[] Bake(Mesh mesh, Vector3Int size, float cell, int columns, int width, int height, out ushort[] slotIds)
        {
            using var meshes = MeshUtility.AcquireReadOnlyMeshData(mesh);
            var data = meshes[0];
            using var vertices = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
            data.GetVertices(vertices);
            Vector3 origin = mesh.bounds.center - ((Vector3)size - Vector3.one) * (0.5f * cell);
            var points = new Vector3[vertices.Length];
            for (int i = 0; i < points.Length; i++)
                points[i] = (vertices[i] - origin) / cell;

            slotIds = null;
            var distance = new float[size.x * size.y * size.z];
            var labels = data.subMeshCount > 1 ? new ushort[distance.Length] : null;
            Array.Fill(distance, 1e8f);
            var crossings = new int[3 * distance.Length];
            bool any = false;
            for (int s = 0; s < data.subMeshCount; s++)
            {
                var sub = data.GetSubMesh(s);
                if (sub.topology != MeshTopology.Triangles)
                    continue;
                using var indices = new NativeArray<int>(sub.indexCount, Allocator.Temp);
                data.GetIndices(indices, s, true);
                ushort slot = s <= ushort.MaxValue ? (ushort)s : (ushort)0;
                for (int i = 2; i < indices.Length; i += 3)
                {
                    Vector3 a = points[indices[i - 2]], b = points[indices[i - 1]], c = points[indices[i]];
                    if (Vector3.Cross(b - a, c - a).sqrMagnitude < 1e-14f)
                        continue;
                    any = true;
                    Seed((a + b + c) / 3f, size, distance, labels, slot);
                    SeedEdge(a, b, size, distance, labels, slot);
                    SeedEdge(b, c, size, distance, labels, slot);
                    SeedEdge(c, a, size, distance, labels, slot);
                    for (int axis = 0; axis < 3; axis++)
                        Rasterize(a, b, c, axis, size, distance, crossings, labels, slot);
                }
            }
            if (!any)
                return null;

            var votes = new byte[distance.Length];
            int longest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            var f = new float[longest];
            var envelope = new int[longest];
            var lineLabels = labels == null ? null : new ushort[longest];
            var siteLabels = labels == null ? null : new ushort[longest];
            var boundary = new float[2 * longest + 1];
            for (int axis = 0; axis < 3; axis++)
                for (int u = 0; u < size[(axis + 1) % 3]; u++)
                    for (int v = 0; v < size[(axis + 2) % 3]; v++)
                    {
                        int parity = 0;
                        for (int t = 0; t < size[axis]; t++)
                        {
                            int index = Index(size, axis, t, u, v);
                            parity ^= crossings[axis * distance.Length + index] & 1;
                            f[t] = distance[index];
                            if (labels != null) lineLabels[t] = labels[index];
                        }
                        // An odd number of crossings indicates an open surface on this line.
                        bool closed = parity == 0;
                        parity = 0;
                        TransformLine(f, envelope, boundary, size[axis], lineLabels, siteLabels);
                        for (int t = 0; t < size[axis]; t++)
                        {
                            int index = Index(size, axis, t, u, v);
                            distance[index] = f[t];
                            if (labels != null) labels[index] = lineLabels[t];
                            parity ^= crossings[axis * distance.Length + index] & 1;
                            if (closed && parity != 0)
                                votes[index]++;
                        }
                    }
            var bytes = new byte[width * height];
            if (labels != null) slotIds = new ushort[bytes.Length];
            for (int z = 0; z < size.z; z++)
                for (int y = 0; y < size.y; y++)
                    for (int x = 0; x < size.x; x++)
                    {
                        int i = Index(size, 0, x, y, z);
                        float d = Mathf.Sqrt(distance[i]) * (votes[i] >= 2 ? -1f : 1f);
                        int offset = (y + z / columns * size.y) * width + z % columns * size.x + x;
                        if (labels != null) slotIds[offset] = labels[i];
                        bytes[offset] = (byte)Mathf.Clamp(Mathf.RoundToInt(128f + d * 8f), 0, 255);
                    }
            return bytes;
        }

        static int Index(Vector3Int size, int axis, int t, int u, int v)
        {
            if (axis == 0) return t + size.x * (u + size.y * v);
            if (axis == 1) return v + size.x * (t + size.y * u);
            return u + size.x * (v + size.y * t);
        }

        static void Seed(Vector3 p, Vector3Int size, float[] distance, ushort[] labels, ushort slot)
        {
            Vector3Int baseCell = Vector3Int.FloorToInt(p);
            for (int z = baseCell.z; z <= baseCell.z + 1; z++)
                for (int y = baseCell.y; y <= baseCell.y + 1; y++)
                    for (int x = baseCell.x; x <= baseCell.x + 1; x++)
                    {
                        if ((uint)x >= size.x || (uint)y >= size.y || (uint)z >= size.z)
                            continue;
                        int i = Index(size, 0, x, y, z);
                        float dx = p.x - x, dy = p.y - y, dz = p.z - z;
                        float squared = dx * dx + dy * dy + dz * dz;
                        if (squared < distance[i])
                        {
                            distance[i] = squared;
                            if (labels != null) labels[i] = slot;
                        }
                    }
        }

        static void SeedEdge(Vector3 a, Vector3 b, Vector3Int size, float[] distance, ushort[] labels, ushort slot)
        {
            float span = (b - a).magnitude;
            if (span < 0.75f)
                return;
            // An edge can run between all three sets of raster sample centers.
            // Add samples on the actual surface without changing the parity vote.
            int steps = Mathf.CeilToInt(span / 0.65f);
            for (int i = 0; i < steps; i++)
                Seed(Vector3.LerpUnclamped(a, b, i / (float)steps), size, distance, labels, slot);
        }

        static void Rasterize(Vector3 a, Vector3 b, Vector3 c, int axis, Vector3Int size, float[] distance, int[] crossings, ushort[] labels, ushort slot)
        {
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            Vector3 ab = b - a, ac = c - a;
            float det = ab[u] * ac[v] - ab[v] * ac[u];
            if (Mathf.Abs(det) < 1e-7f)
                return;
            int u0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(a[u], Mathf.Min(b[u], c[u])) - 0.00031f));
            int v0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(a[v], Mathf.Min(b[v], c[v])) - 0.00073f));
            int u1 = Mathf.Min(size[u] - 1, Mathf.FloorToInt(Mathf.Max(a[u], Mathf.Max(b[u], c[u]))));
            int v1 = Mathf.Min(size[v] - 1, Mathf.FloorToInt(Mathf.Max(a[v], Mathf.Max(b[v], c[v]))));
            for (int j = v0; j <= v1; j++)
                for (int i = u0; i <= u1; i++)
                {
                    float x = i + 0.00031f - a[u], y = j + 0.00073f - a[v];
                    float s = (x * ac[v] - y * ac[u]) / det;
                    float t = (ab[u] * y - ab[v] * x) / det;
                    if (s < 0f || t < 0f || s + t > 1f)
                        continue;
                    Vector3 p = a + s * ab + t * ac;
                    Seed(p, size, distance, labels, slot);
                    int k = Mathf.CeilToInt(p[axis]);
                    if ((uint)k < size[axis])
                        crossings[axis * distance.Length + Index(size, axis, k, i, j)]++;
                }
        }

        // Lower envelope of parabolas, one linear-time squared Euclidean transform per axis.
        static void TransformLine(float[] f, int[] sites, float[] edges, int size, ushort[] labels, ushort[] siteLabels)
        {
            int last = 0;
            sites[0] = 0;
            edges[0] = float.NegativeInfinity;
            edges[1] = float.PositiveInfinity;
            for (int q = 1; q < size; q++)
            {
                float split;
                while (true)
                {
                    int p = sites[last];
                    split = ((f[q] - f[p]) + (q - p) * (q + p)) / (2f * (q - p));
                    if (split > edges[last]) break;
                    last--;
                }
                sites[++last] = q;
                edges[last] = split;
                edges[last + 1] = float.PositiveInfinity;
            }
            // Save site heights before overwriting the input.
            for (int i = 0; i <= last; i++)
                edges[size + 1 + i] = f[sites[i]];
            // Preserve source labels before replacing the line with transformed values.
            if (labels != null)
                for (int i = 0; i <= last; i++)
                    siteLabels[i] = labels[sites[i]];
            int k = 0;
            for (int q = 0; q < size; q++)
            {
                while (edges[k + 1] < q) k++;
                if (labels != null) labels[q] = siteLabels[k];
                int delta = q - sites[k];
                f[q] = delta * delta + edges[size + 1 + k];
            }
        }
    }
}
