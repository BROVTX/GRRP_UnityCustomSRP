using System;
using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class MeshDistanceField : IDisposable
    {
        const int kLegacySize = 24;
        internal const int AtlasSize = 1024;
        internal const TextureFormat MaterialIdFormat = TextureFormat.R16;
        const int kPadding = 4;
        const float kCoarseDetailDistance = 1f;
        // The scene origin only keeps relative coordinates precise. Every field inside this range
        // stays in the tree, so camera motion never rebuilds it.
        const float kOriginRange = 768f;

        static readonly int s_Nodes = Shader.PropertyToID("_SdfNodes");
        static readonly int s_Surfaces = Shader.PropertyToID("_SdfSurfaces");
        static readonly int s_Fields = Shader.PropertyToID("_SdfFields");
        static readonly int s_MaterialIds = Shader.PropertyToID("_SdfMaterialIds");
        static readonly int s_NodeCount = Shader.PropertyToID("_SdfNodeCount");
        static readonly int s_SceneOrigin = Shader.PropertyToID("_SdfSceneOrigin");
        static readonly int s_Traversal = Shader.PropertyToID("_SdfTraversal");

        public static Vector3Int Layout(Bounds bounds, out float cell)
        {
            Vector3 size = bounds.size;
            float longest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (longest <= 1e-8f)
            {
                cell = 0f;
                return default;
            }
            int resolution = Mathf.Clamp(Mathf.CeilToInt(longest / 0.18f), kLegacySize - kPadding, 64 - kPadding);
            cell = longest / resolution;
            Vector3Int voxels = Vector3Int.CeilToInt(size / cell - Vector3.one * 1e-4f);
            return Vector3Int.Max(Vector3Int.one, voxels) + Vector3Int.one * kPadding;
        }

        public static int SliceColumns(Vector3Int size) => Mathf.Min(size.z, AtlasSize / size.x);

        struct Candidate
        {
            public Bounds bounds;
            public Matrix4x4 grid;
            public Vector3Int size;
            public Texture2D texture;
            public Material fallback;
            public Material[] materials;
            public Texture2D slots;
            public int surface, owner, lod, materialCount;
            public SdfMaterialTable.Binding binding;
            public LODGroup lodGroup;
            public bool twoSided;
            public EntityId id;
            public Vector3 localCenter;
            public float cell;
        }

        internal struct Node
        {
            public Vector4 min, max;
        }

        internal struct Surface
        {
            public Vector4 row0, row1, row2;
            public Vector4 size, atlas;
            public int owner;
            public uint fallbackMaterial, materialOffset, materialCount;
            public uint materialAtlasX, materialAtlasY, materialAtlasSlice, geometryTwoSided;
        }

        struct LodLevel
        {
            public int requested, available;
        }

        struct LodSelection
        {
            public int level;
            public bool complete;
        }

        readonly List<Candidate> m_Candidates = new List<Candidate>();
        readonly List<Texture2D> m_Textures = new List<Texture2D>();
        readonly HashSet<Texture2D> m_Unique = new HashSet<Texture2D>();
        readonly SdfMaterialTable m_MaterialTable = new();
        ulong[] m_Order = Array.Empty<ulong>();
        int[] m_Parents = Array.Empty<int>();
        readonly Dictionary<(LODGroup group, int level), LodLevel> m_LodLevels = new Dictionary<(LODGroup, int), LodLevel>();
        readonly Dictionary<LODGroup, LodSelection> m_SelectedLods = new Dictionary<LODGroup, LodSelection>();
        readonly SdfTextureAtlas m_DistanceAtlas = new("GRRP Distance Fields", TextureFormat.R8, FilterMode.Bilinear);
        readonly SdfTextureAtlas m_MaterialAtlas = new("GRRP SDF Material IDs", MaterialIdFormat, FilterMode.Point);
        readonly bool m_SupportsMaterialIds = SystemInfo.SupportsTextureFormat(MaterialIdFormat);
        readonly List<Material> m_ChangedMaterials = new();
        readonly List<Candidate> m_Patches = new();
        readonly HashSet<int> m_DirtyNodeSet = new();
        readonly List<int> m_DirtyNodeList = new();
        readonly DirtyRanges m_DirtyNodeRanges = new();
        readonly DirtyRanges m_DirtySurfaceRanges = new();
        readonly Dictionary<EntityId, int> m_SurfaceOf = new Dictionary<EntityId, int>();
        readonly List<EntityId> m_ChangedFields = new List<EntityId>();
        readonly HashSet<EntityId> m_UniqueFieldChanges = new HashSet<EntityId>();
        readonly List<Bounds> m_DirtyRegions = new List<Bounds>();
        int[] m_SurfaceNode = Array.Empty<int>();
        ulong[] m_SurfaceKeys = Array.Empty<ulong>();
        long m_FieldChangeVersion, m_FieldMaterialVersion;
        internal int TreeVersion { get; private set; }
        int m_LastBuildFrame = -1, m_InvalidationVersion = -1;
        readonly Dictionary<(Mesh mesh, Material[] materials, Material fallback), Candidate> m_SourceCandidates = new();
        Node[] m_Nodes = Array.Empty<Node>();
        Surface[] m_Surfaces = Array.Empty<Surface>();
        GraphicsBuffer m_Tree, m_SurfaceData;
        bool m_MaterialAtlasFailureLogged;
        int m_NodeCount, m_SurfaceCount, m_Version = -1, m_CatalogVersion = -1, m_Mask;
        Vector3 m_Origin;
        float m_Radius;
        Bounds m_Region;
        GeometryCatalog m_Catalog;

        public int NodeCount => m_NodeCount;
        // Regions changed by the last Prepare in scene-relative coordinates, or null after a full rebuild.
        public IReadOnlyList<Bounds> DirtyRegions { get; private set; }
        public int SurfaceCount => m_SurfaceCount;
        internal static readonly double[] PhaseMilliseconds = new double[4];

        static double Elapsed(ref long mark)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double ms = (now - mark) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            mark = now;
            return ms;
        }
        public Vector3 Origin => m_Origin;

        static ulong PlacementKey(in Candidate candidate)
        {
            ulong key = ((ulong)(uint)candidate.texture.GetInstanceID() << 32) | candidate.texture.updateCount;
            key ^= (uint)candidate.grid.GetHashCode() * 0x9e3779b97f4a7c15ul;
            return candidate.twoSided ? ~key : key;
        }

        static Bounds PlacementBounds(in Matrix4x4 matrix, Vector3 localCenter, Vector3 localExtents)
        {
            Vector3 extents = Vector3.zero;
            for (int i = 0; i < 3; i++)
            {
                Vector3 axis = matrix.GetColumn(i);
                extents += new Vector3(Mathf.Abs(axis.x), Mathf.Abs(axis.y), Mathf.Abs(axis.z)) * localExtents[i];
            }
            return new Bounds(matrix.MultiplyPoint3x4(localCenter), 2f * extents);
        }

        bool InRegion(Bounds worldBounds)
        {
            worldBounds.center -= m_Origin;
            return m_Region.Intersects(worldBounds);
        }

        bool Place(Matrix4x4 localToWorld, Vector3 localCenter, Vector3Int size, float cell, out Bounds bounds, out Matrix4x4 grid, bool cull = true)
        {
            // Subtract the scene origin before transforming the local center to preserve precision.
            localToWorld.SetColumn(3, localToWorld.GetColumn(3) - (Vector4)m_Origin);
            bounds = PlacementBounds(localToWorld, localCenter, ((Vector3)size - Vector3.one) * (0.5f * cell));
            grid = default;
            if ((cull && !m_Region.Intersects(bounds)) || Mathf.Abs(localToWorld.determinant) < 1e-12f)
                return false;

            grid = Matrix4x4.Scale(Vector3.one / cell) * Matrix4x4.Translate(-localCenter) * localToWorld.inverse;
            return true;
        }

        bool CanAdd(Mesh mesh, Material material, int layer) =>
            (m_Mask & (1 << layer)) != 0 && m_Catalog != null && mesh != null && material != null &&
            material.renderQueue <= (int)RenderQueue.GeometryLast;

        internal void Add(EntityId id, Mesh mesh, Material mat, Material[] materials, Matrix4x4 localToWorld, int layer, int owner, LODGroup group = null, int lod = -1)
        {
            if (!CanAdd(mesh, mat, layer))
                return;

            var lodKey = (group, lod);
            LodLevel level = default;
            if (group != null)
            {
                m_LodLevels.TryGetValue(lodKey, out level);
                level.requested++;
                m_LodLevels[lodKey] = level;
            }

            if (!TryGetSharedCandidate(mesh, mat, materials, out Candidate candidate) || !AddPlacement(candidate, localToWorld, owner, id, group, lod))
                return;

            if (group != null)
            {
                level.available++;
                m_LodLevels[lodKey] = level;
            }
        }

        bool TryGetSharedCandidate(Mesh mesh, Material fallback, Material[] materials, out Candidate candidate)
        {
            var key = (mesh, materials, fallback);
            if (!m_SourceCandidates.TryGetValue(key, out candidate))
            {
                TryGetCandidate(mesh, fallback, materials, out candidate);
                m_SourceCandidates.Add(key, candidate);
            }
            return candidate.texture != null;
        }

        bool TryGetCandidate(Mesh mesh, Material mat, Material[] materials, out Candidate candidate)
        {
            candidate = default;
            if (!m_Catalog.TryGetDistanceField(mesh, out var entry))
                return false;

            Bounds local = mesh.bounds;
            Vector3Int size = entry.distanceFieldSize;
            if (size.x < 5 || size.y < 5 || size.z < 5)
                size = Vector3Int.one * kLegacySize;
            int maxSize = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (maxSize > 64)
                return false;
            int columns = SliceColumns(size);
            if (entry.distanceField.width != size.x * columns || entry.distanceField.height != size.y * ((size.z + columns - 1) / columns))
                return false;

            float longest = Mathf.Max(local.size.x, Mathf.Max(local.size.y, local.size.z));
            float cell = longest / (maxSize - kPadding);
            if (cell <= 1e-8f)
                return false;

            int materialCount = Math.Min(mesh.subMeshCount, materials.Length);
            Texture2D slots = entry.distanceFieldSlots;
            bool useSlots = m_SupportsMaterialIds && slots != null &&
                slots.format == MaterialIdFormat && slots.width == entry.distanceField.width && slots.height == entry.distanceField.height;
            bool twoSided = SceneSystem.FoliageMaterial(mat);
            candidate = new Candidate
            {
                size = size, texture = entry.distanceField, fallback = mat, materials = materials,
                slots = useSlots ? slots : null, materialCount = useSlots && materialCount > 1 ? materialCount : 0,
                twoSided = twoSided,
                localCenter = local.center, cell = cell
            };
            return true;
        }

        bool AddPlacement(Candidate candidate, Matrix4x4 matrix, int owner, EntityId id = default, LODGroup group = null, int lod = -1)
        {
            if (!Place(matrix, candidate.localCenter, candidate.size, candidate.cell, out candidate.bounds, out candidate.grid))
                return false;
            candidate.owner = owner;
            candidate.id = id;
            candidate.lodGroup = group;
            candidate.lod = lod;
            m_Candidates.Add(candidate);
            return true;
        }

        const int kPlacementsPerFieldChunk = 128;

        internal void AddBatch(InstanceSet set, Material material)
        {
            Mesh mesh = set.prototype.mesh;
            if (!CanAdd(mesh, material, set.layer) || !TryGetSharedCandidate(mesh, material, set.prototype.materials, out Candidate candidate))
                return;

            Vector3 extents = ((Vector3)candidate.size - Vector3.one) * (0.5f * candidate.cell);
            var localBounds = new Bounds(candidate.localCenter, extents * 2f);
            int count = set.Count;
            int chunks = (count + kPlacementsPerFieldChunk - 1) / kPlacementsPerFieldChunk;
            Bounds[] bounds = set.sdfChunks;
            if (bounds == null || !set.sdfLocalBounds.Equals(localBounds))
            {
                bounds = new Bounds[chunks];
                for (int i = 0; i < chunks; i++)
                {
                    int first = i * kPlacementsPerFieldChunk;
                    int last = Mathf.Min(first + kPlacementsPerFieldChunk, count);
                    Bounds chunk = PlacementBounds(set.matrices[first], candidate.localCenter, extents);
                    for (int j = first + 1; j < last; j++)
                        chunk.Encapsulate(PlacementBounds(set.matrices[j], candidate.localCenter, extents));
                    bounds[i] = chunk;
                }
                set.sdfLocalBounds = localBounds;
                set.sdfChunks = bounds;
            }

            for (int i = 0; i < chunks; i++)
            {
                if (!InRegion(bounds[i]))
                    continue;
                int first = i * kPlacementsPerFieldChunk;
                int last = Mathf.Min(first + kPlacementsPerFieldChunk, count);
                for (int j = first; j < last; j++)
                    AddPlacement(candidate, set.matrices[j], set.active ? set.gpuStart + j : -1);
            }
        }

        // Validate changes before recording any GPU copies: an untracked field entering the region
        // or a singular transform changes membership and requires a complete rebuild.
        bool TryPatch(CommandBuffer cmd, SceneSystem scene, out bool geometryChanged)
        {
            geometryChanged = false;
            m_DirtyRegions.Clear();
            m_UniqueFieldChanges.Clear();
            m_Patches.Clear();
            foreach (EntityId id in m_ChangedFields)
            {
                if (!m_UniqueFieldChanges.Add(id) || !scene.TryGetField(id, out var field, out int owner))
                    continue;
                if (!m_SurfaceOf.TryGetValue(id, out int surface))
                {
                    // LODs deliberately left out by SelectLods should not force a rebuild.
                    if (field.groupEnabled && m_SelectedLods.TryGetValue(field.lodGroup, out var lod) && lod.level != field.lod)
                        continue;
                    if (CanAdd(field.mesh, field.material, field.layer) &&
                        TryGetCandidate(field.mesh, field.material, field.materials, out Candidate missing) &&
                        Place(field.localToWorld, missing.localCenter, missing.size, missing.cell, out _, out _))
                        return false;
                    continue;
                }

                Candidate candidate = m_Candidates[surface];
                if (!Place(field.localToWorld, candidate.localCenter, candidate.size, candidate.cell, out Bounds bounds, out Matrix4x4 grid, cull: false))
                    return false;

                candidate.bounds = bounds;
                candidate.grid = grid;
                candidate.owner = owner;
                candidate.materials = field.materials;
                candidate.fallback = field.material;
                candidate.twoSided = SceneSystem.FoliageMaterial(field.material);
                candidate.materialCount = candidate.slots != null ? Math.Min(field.mesh.subMeshCount, field.materials.Length) : 0;
                if (candidate.materialCount <= 1)
                    candidate.materialCount = 0;
                m_Patches.Add(candidate);
            }

            m_DirtyNodeSet.Clear();
            m_DirtyNodeList.Clear();
            foreach (Candidate patch in m_Patches)
            {
                Candidate candidate = patch;
                Candidate previous = m_Candidates[candidate.surface];
                if (!ReferenceEquals(candidate.materials, previous.materials) || candidate.fallback != previous.fallback ||
                    candidate.materialCount != previous.materialCount)
                {
                    candidate.binding = m_MaterialTable.Acquire(candidate.materials, candidate.materialCount, candidate.fallback);
                    m_MaterialTable.Release(previous.binding);
                }
                m_Candidates[candidate.surface] = candidate;
                WriteSurface(candidate);
                m_DirtySurfaceRanges.Add(candidate.surface, 1);

                bool moved = !candidate.bounds.Equals(previous.bounds);
                if (!moved && candidate.grid.Equals(previous.grid) && candidate.twoSided == previous.twoSided)
                    continue;
                geometryChanged = true;
                m_SurfaceKeys[candidate.surface] = PlacementKey(candidate);
                m_DirtyRegions.Add(previous.bounds);
                m_DirtyRegions.Add(candidate.bounds);
                if (!moved)
                    continue;
                int node = m_SurfaceNode[candidate.surface];
                SetNodeBounds(node, candidate.bounds.min, candidate.bounds.max);
                for (int parent = m_Parents[node]; parent >= 0 && m_DirtyNodeSet.Add(parent); parent = m_Parents[parent])
                    m_DirtyNodeList.Add(parent);
            }

            // Preorder assigns each parent a smaller index than either child.
            m_DirtyNodeList.Sort((a, b) => b.CompareTo(a));
            foreach (int node in m_DirtyNodeList)
            {
                Node left = m_Nodes[node + 1];
                Node right = m_Nodes[(int)left.min.w];
                SetNodeBounds(node, Vector3.Min(left.min, right.min), Vector3.Max(left.max, right.max));
            }
            UploadRanges(cmd, m_Tree, m_Nodes, m_DirtyNodeRanges);
            UploadRanges(cmd, m_SurfaceData, m_Surfaces, m_DirtySurfaceRanges);
            DirtyRegions = m_DirtyRegions;
            return true;
        }

        void SetNodeBounds(int node, Vector3 min, Vector3 max)
        {
            m_Nodes[node].min = new Vector4(min.x, min.y, min.z, m_Nodes[node].min.w);
            m_Nodes[node].max = new Vector4(max.x, max.y, max.z, m_Nodes[node].max.w);
            m_DirtyNodeRanges.Add(node, 1);
        }

        static void UploadRanges<T>(CommandBuffer cmd, GraphicsBuffer buffer, T[] data, DirtyRanges ranges) where T : struct
        {
            ranges.Merge();
            for (int i = 0; i < ranges.Count; i++)
            {
                var (start, end) = ranges[i];
                cmd.SetBufferData(buffer, data, start, start, end - start);
            }
            ranges.Clear();
        }

        void SelectLods()
        {
            m_SelectedLods.Clear();
            foreach (var pair in m_LodLevels)
            {
                LodLevel fields = pair.Value;
                if (fields.available == 0)
                    continue;
                var (group, level) = pair.Key;
                bool complete = fields.available == fields.requested;
                if (!m_SelectedLods.TryGetValue(group, out var selected) ||
                    (complete && !selected.complete) || (complete == selected.complete && level < selected.level))
                    m_SelectedLods[group] = new LodSelection { level = level, complete = complete };
            }

            m_Candidates.RemoveAll(c => c.lodGroup != null && m_SelectedLods[c.lodGroup].level != c.lod);
        }

        public bool Prepare(CommandBuffer cmd, SceneSystem scene, Camera camera, float radius, float anchorStep, SdfTextureColors colors, int frame, bool bulkLoading, int bulkUpdateInterval)
        {
            Vector3 position = camera.transform.position;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            int revision = catalog != null ? catalog.Revision : 0;
            Vector3 delta = position - m_Origin;
            float anchorRange = Mathf.Min(kOriginRange, Mathf.Max(anchorStep, radius * 0.5f));
            bool move = Mathf.Abs(delta.x) > anchorRange || Mathf.Abs(delta.y) > anchorRange || Mathf.Abs(delta.z) > anchorRange;
            bool deferAdditions = bulkLoading && m_SurfaceCount > 0 && m_InvalidationVersion == scene.DistanceFieldInvalidationVersion &&
                frame - m_LastBuildFrame < Mathf.Max(1, bulkUpdateInterval);
            if (!move && m_Catalog == catalog && (m_Version == scene.DistanceFieldVersion || deferAdditions) && revision == m_CatalogVersion &&
                m_Mask == camera.cullingMask && radius == m_Radius && m_Version >= 0)
            {
                m_ChangedFields.Clear();
                if (scene.TryGetFieldChanges(m_FieldChangeVersion, m_ChangedFields))
                {
                    bool geometryChanged = false;
                    if (m_ChangedFields.Count == 0 || TryPatch(cmd, scene, out geometryChanged))
                    {
                        m_FieldChangeVersion = scene.DistanceFieldChangeVersion;
                        UpdateMaterialTable(cmd, scene, colors);
                        return geometryChanged;
                    }
                }
            }

            int previousCount = m_SurfaceCount;
            bool stablePrefix = previousCount > 0 && !move && m_Catalog == catalog &&
                m_Mask == camera.cullingMask && radius == m_Radius;
            if (move || m_Version < 0 || radius != m_Radius)
                m_Origin = new Vector3(Mathf.Round(position.x / anchorStep), Mathf.Round(position.y / anchorStep),
                    Mathf.Round(position.z / anchorStep)) * anchorStep;
            m_Version = scene.DistanceFieldVersion;
            m_InvalidationVersion = scene.DistanceFieldInvalidationVersion;
            m_LastBuildFrame = frame;
            m_FieldChangeVersion = scene.DistanceFieldChangeVersion;
            TreeVersion++;
            DirtyRegions = null;
            m_Catalog = catalog;
            m_CatalogVersion = revision;
            m_Mask = camera.cullingMask;
            m_Radius = radius;
            m_Region = new Bounds(Vector3.zero, Vector3.one * (2f * (anchorRange + radius + anchorStep)));
            m_Candidates.Clear();
            m_LodLevels.Clear();
            m_MaterialTable.Clear();
            long mark = System.Diagnostics.Stopwatch.GetTimestamp();
            m_SourceCandidates.Clear();
            scene.CollectDistanceFields(this);
            m_SourceCandidates.Clear();
            PhaseMilliseconds[0] = Elapsed(ref mark);
            SelectLods();
            m_Textures.Clear();
            m_Unique.Clear();
            foreach (var candidate in m_Candidates)
                if (m_Unique.Add(candidate.texture))
                    m_Textures.Add(candidate.texture);
            m_DistanceAtlas.Assign(cmd, m_Textures);
            m_Candidates.RemoveAll(c => !m_DistanceAtlas.TryGet(c.texture, out _));

            m_Textures.Clear();
            m_Unique.Clear();
            foreach (var candidate in m_Candidates)
                if (candidate.slots != null && m_Unique.Add(candidate.slots))
                    m_Textures.Add(candidate.slots);
            try
            {
                m_MaterialAtlas.Assign(cmd, m_Textures);
            }
            catch (Exception e)
            {
                m_MaterialAtlas.Dispose();
                if (!m_MaterialAtlasFailureLogged)
                {
                    m_MaterialAtlasFailureLogged = true;
                    Debug.LogWarning($"GRRP: SDF material atlas is unavailable for this camera: {e.Message}");
                }
            }
            PhaseMilliseconds[1] = Elapsed(ref mark);

            m_NodeCount = 0;
            m_SurfaceCount = m_Candidates.Count;
            m_SurfaceOf.Clear();
            if (m_SurfaceCount == 0)
                return true;
            if (m_SurfaceKeys.Length < m_SurfaceCount)
                Array.Resize(ref m_SurfaceKeys, Mathf.NextPowerOfTwo(m_SurfaceCount));
            stablePrefix &= m_SurfaceCount >= previousCount;
            for (int i = 0; i < m_SurfaceCount; i++)
            {
                Candidate candidate = m_Candidates[i];
                candidate.surface = i;
                ulong key = PlacementKey(candidate);
                if (i < previousCount && m_SurfaceKeys[i] != key)
                    stablePrefix = false;
                m_SurfaceKeys[i] = key;
                if (candidate.slots != null && !m_MaterialAtlas.TryGet(candidate.slots, out _))
                {
                    candidate.slots = null;
                    candidate.materialCount = 0;
                }
                candidate.binding = m_MaterialTable.Acquire(candidate.materials, candidate.materialCount, candidate.fallback);
                m_Candidates[i] = candidate;
                if (candidate.id != default)
                    m_SurfaceOf[candidate.id] = i;
            }
            if (stablePrefix)
            {
                m_DirtyRegions.Clear();
                if (m_SurfaceCount > previousCount)
                {
                    Bounds expanded = m_Candidates[previousCount].bounds;
                    for (int i = previousCount + 1; i < m_SurfaceCount; i++)
                        expanded.Encapsulate(m_Candidates[i].bounds);
                    m_DirtyRegions.Add(expanded);
                }
                DirtyRegions = m_DirtyRegions;
            }
            if (m_SurfaceNode.Length < m_SurfaceCount)
                Array.Resize(ref m_SurfaceNode, Mathf.NextPowerOfTwo(m_SurfaceCount));
            EnsureBuffer(ref m_Tree, ref m_Nodes, 2 * m_Candidates.Count);
            EnsureBuffer(ref m_SurfaceData, ref m_Surfaces, m_SurfaceCount);
            PrepareBuild(m_Candidates.Count);
            UpdateMaterialTable(cmd, scene, colors);
            Build(0, m_Candidates.Count, -1);
            PhaseMilliseconds[2] = Elapsed(ref mark);
            cmd.SetBufferData(m_Tree, m_Nodes, 0, 0, m_NodeCount);
            cmd.SetBufferData(m_SurfaceData, m_Surfaces, 0, 0, m_SurfaceCount);
            return true;
        }

        static void EnsureBuffer<T>(ref GraphicsBuffer buffer, ref T[] data, int count) where T : struct
        {
            if (buffer != null && data.Length >= count)
                return;
            int capacity = Mathf.NextPowerOfTwo(count);
            if (data.Length < capacity)
                Array.Resize(ref data, capacity);
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, data.Length, UnsafeUtility.SizeOf<T>());
        }

        static float WorldCell(Matrix4x4 grid)
        {
            Vector3 x = grid.GetColumn(0), y = grid.GetColumn(1), z = grid.GetColumn(2);
            float xy = Mathf.Abs(Vector3.Dot(x, y)), xz = Mathf.Abs(Vector3.Dot(x, z)), yz = Mathf.Abs(Vector3.Dot(y, z));
            return 1f / Mathf.Sqrt(Mathf.Max(x.sqrMagnitude + xy + xz, Mathf.Max(y.sqrMagnitude + xy + yz, z.sqrMagnitude + xz + yz)));
        }

        void PrepareBuild(int count)
        {
            if (m_Order.Length < count)
                Array.Resize(ref m_Order, Mathf.NextPowerOfTwo(count));
            if (m_Parents.Length < m_Nodes.Length)
                Array.Resize(ref m_Parents, m_Nodes.Length);

            Vector3 min = m_Candidates[0].bounds.center;
            Vector3 max = min;
            for (int i = 1; i < count; i++)
            {
                Vector3 center = m_Candidates[i].bounds.center;
                min = Vector3.Min(min, center);
                max = Vector3.Max(max, center);
            }
            float scale = SpatialOrder.QuantizationScale(max - min);
            for (int i = 0; i < count; i++)
                m_Order[i] = (SpatialOrder.Key((m_Candidates[i].bounds.center - min) * scale) << 32) | (uint)i;
            Array.Sort(m_Order, 0, count);
        }

        void UpdateMaterialTable(CommandBuffer cmd, SceneSystem scene, SdfTextureColors colors)
        {
            m_ChangedMaterials.Clear();
            bool refreshAll = !scene.TryGetFieldMaterialChanges(m_FieldMaterialVersion, m_ChangedMaterials);
            m_FieldMaterialVersion = scene.DistanceFieldMaterialVersion;
            m_MaterialTable.Update(cmd, colors, m_ChangedMaterials, refreshAll);
        }

        void WriteSurface(in Candidate c)
        {
            m_DistanceAtlas.TryGet(c.texture, out var placement);
            SdfTextureAtlas.Placement indices = default;
            bool hasMaterialIds = c.slots != null && m_MaterialAtlas.TryGet(c.slots, out indices);
            m_Surfaces[c.surface] = new Surface
            {
                row0 = c.grid.GetRow(0), row1 = c.grid.GetRow(1), row2 = c.grid.GetRow(2),
                size = new Vector4(c.size.x, c.size.y, c.size.z, WorldCell(c.grid)),
                atlas = new Vector4(placement.x, placement.y, placement.slice, SliceColumns(c.size)),
                owner = c.owner, fallbackMaterial = (uint)c.binding.fallback,
                materialOffset = (uint)c.binding.offset, materialCount = (uint)c.materialCount,
                materialAtlasX = (uint)indices.x, materialAtlasY = (uint)indices.y,
                materialAtlasSlice = hasMaterialIds ? (uint)indices.slice + 1u : 0u,
                geometryTwoSided = c.twoSided ? 1u : 0u
            };
        }

        int Build(int first, int count, int parent)
        {
            int node = m_NodeCount++;
            m_Parents[node] = parent;
            int surface = -1;
            Vector3 min, max;
            if (count == 1)
            {
                Candidate candidate = m_Candidates[(int)(uint)m_Order[first]];
                surface = candidate.surface;
                WriteSurface(candidate);
                m_SurfaceNode[surface] = node;
                min = candidate.bounds.min;
                max = candidate.bounds.max;
            }
            else
            {
                int half = count / 2;
                Node left = m_Nodes[Build(first, half, node)];
                Node right = m_Nodes[Build(first + half, count - half, node)];
                min = Vector3.Min(left.min, right.min);
                max = Vector3.Max(left.max, right.max);
            }
            m_Nodes[node] = new Node { min = new Vector4(min.x, min.y, min.z, m_NodeCount), max = new Vector4(max.x, max.y, max.z, surface) };
            return node;
        }

        // Continues from this page's BVH cursor, appending at most the frame's remaining work.
        public bool GatherPage(Bounds bounds, List<uint> leaves, ref int index, ref int nodeVisits, int leafLimit)
        {
            Vector3 min = bounds.min;
            Vector3 max = bounds.max;
            while (index < m_NodeCount && nodeVisits > 0 && leaves.Count < leafLimit)
            {
                nodeVisits--;
                Node node = m_Nodes[index];
                if (node.max.x < min.x || node.max.y < min.y || node.max.z < min.z ||
                    node.min.x > max.x || node.min.y > max.y || node.min.z > max.z)
                {
                    index = (int)node.min.w;
                    continue;
                }
                if (node.max.w >= 0f)
                    leaves.Add((uint)index);
                index++;
            }
            return index >= m_NodeCount;
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel, float detailDistance, bool enabled = true, bool bindMaterials = false)
        {
            EnsureBuffer(ref m_Tree, ref m_Nodes, 1);
            EnsureBuffer(ref m_SurfaceData, ref m_Surfaces, 1);
            Texture distanceAtlas = m_DistanceAtlas.GetTexture();
            if (bindMaterials)
            {
                Texture materialAtlas = m_MaterialAtlas.AtlasTexture;
                if (materialAtlas == null)
                    materialAtlas = distanceAtlas;
                cmd.SetComputeTextureParam(shader, kernel, s_MaterialIds, materialAtlas);
                m_MaterialTable.Bind(cmd, shader, kernel);
            }
            cmd.SetComputeBufferParam(shader, kernel, s_Nodes, m_Tree);
            cmd.SetComputeBufferParam(shader, kernel, s_Surfaces, m_SurfaceData);
            cmd.SetComputeTextureParam(shader, kernel, s_Fields, distanceAtlas);
            cmd.SetComputeIntParam(shader, s_NodeCount, enabled ? m_NodeCount : 0);
            cmd.SetComputeVectorParam(shader, s_SceneOrigin, m_Origin);
            cmd.SetComputeVectorParam(shader, s_Traversal, new Vector4(detailDistance, 1f / distanceAtlas.width, Mathf.Min(detailDistance, kCoarseDetailDistance), 0f));
        }

        public void ReleaseRuntimeResources()
        {
            if (m_DistanceAtlas.AtlasTexture == null && m_MaterialAtlas.AtlasTexture == null &&
                (m_Tree == null || m_Tree.count <= 1) && (m_SurfaceData == null || m_SurfaceData.count <= 1) &&
                m_NodeCount == 0 && m_SurfaceCount == 0)
                return;
            m_Tree?.Dispose();
            m_Tree = null;
            m_Nodes = Array.Empty<Node>();
            m_SurfaceData?.Dispose();
            m_SurfaceData = null;
            m_Surfaces = Array.Empty<Surface>();
            m_MaterialTable.ReleaseRuntimeResources();
            m_DistanceAtlas.Dispose();
            m_MaterialAtlas.Dispose();
            m_NodeCount = 0;
            m_SurfaceCount = 0;
            m_Version = -1;
            m_CatalogVersion = -1;
            m_LastBuildFrame = -1;
            m_InvalidationVersion = -1;
            m_SurfaceOf.Clear();
            TreeVersion++;
            DirtyRegions = null;
        }

        public void Dispose()
        {
            m_Tree?.Dispose();
            m_Tree = null;
            m_SurfaceData?.Dispose();
            m_SurfaceData = null;
            m_MaterialTable.Dispose();
            m_DistanceAtlas.Dispose();
            m_MaterialAtlas.Dispose();
        }
    }
}
