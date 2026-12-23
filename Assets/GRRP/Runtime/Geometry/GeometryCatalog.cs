using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace GRRP
{
    public sealed class GeometryCatalog : ScriptableObject
    {
        [Serializable]
        public struct Entry
        {
            public Mesh mesh;
            public string file;
            public Texture2D distanceField;
            public Texture2D distanceFieldSlots;
            public Vector3Int distanceFieldSize;
            public Hash128 distanceFieldGeometryHash;
            public int voxelResolution;
            public uint sourceHash;
            public Material[] impostorMaterials;
            public RayTracingGeometry rayTracing;
        }

        public const string ResourcePath = "GRRPProject/GeometryCatalog";
        const string kLegacyResourcePath = "GRRP/GeometryCatalog";
        public const string StreamingFolder = "GRRP";

        [SerializeField] uint m_BuilderVersion;
        [SerializeField] List<Entry> m_Entries = new List<Entry>();

        readonly Dictionary<Mesh, int> m_Lookup = new Dictionary<Mesh, int>();
        readonly Dictionary<EntityId, int> m_DistanceFieldAliases = new Dictionary<EntityId, int>();
        readonly Dictionary<(int vertices, int submeshes, Bounds bounds), List<int>> m_DistanceFieldSources =
            new Dictionary<(int, int, Bounds), List<int>>();
        readonly Dictionary<Mesh, Hash128> m_FieldHashes = new Dictionary<Mesh, Hash128>();
        int m_AliasRevision = -1;
        bool m_LookupValid;
        internal int Revision { get; private set; }

        static GeometryCatalog s_Instance;

        public static GeometryCatalog Instance
        {
            get
            {
                if (s_Instance == null)
                {
                    s_Instance = Resources.Load<GeometryCatalog>(ResourcePath);
                    if (s_Instance == null)
                        s_Instance = Resources.Load<GeometryCatalog>(kLegacyResourcePath);
                }
                return s_Instance;
            }
        }

        public static string CacheFolder
        {
            get
            {
#if UNITY_EDITOR
                return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "GRRP", "Geometry"));
#else
                return Path.Combine(Application.streamingAssetsPath, StreamingFolder);
#endif
            }
        }

        public uint BuilderVersion { get => m_BuilderVersion; set => m_BuilderVersion = value; }
        public IReadOnlyList<Entry> Entries => m_Entries;

        public bool TryGet(Mesh mesh, out Entry entry) =>
            TryGetEntry(mesh, out entry) && !string.IsNullOrEmpty(entry.file);

        internal bool TryGetRayTracing(Mesh mesh, out RayTracingGeometry geometry)
        {
            geometry = TryGetEntry(mesh, out Entry entry) ? entry.rayTracing : null;
            return geometry != null && geometry.IsValid;
        }

        internal bool TryGetDistanceField(Mesh mesh, out Entry entry)
        {
            if (TryGetEntry(mesh, out entry) && entry.distanceField != null)
                return true;
            if (mesh == null || !Application.isPlaying)
                return false;
            if (m_AliasRevision != Revision)
            {
                m_DistanceFieldAliases.Clear();
                m_DistanceFieldSources.Clear();
                m_FieldHashes.Clear();
                for (int i = 0; i < m_Entries.Count; i++)
                {
                    Entry source = m_Entries[i];
                    if (source.mesh == null || source.distanceField == null)
                        continue;
                    var key = DistanceFieldShape(source.mesh);
                    if (!m_DistanceFieldSources.TryGetValue(key, out var indices))
                        m_DistanceFieldSources.Add(key, indices = new List<int>());
                    indices.Add(i);
                }
                m_AliasRevision = Revision;
            }

            EntityId id = mesh.GetInstanceID();
            if (!m_DistanceFieldAliases.TryGetValue(id, out int index))
                m_DistanceFieldAliases.Add(id, index = FindDistanceFieldSource(mesh));
            if (index < 0)
                return false;
            entry = m_Entries[index];
            return entry.distanceField != null;
        }

        static (int vertices, int submeshes, Bounds bounds) DistanceFieldShape(Mesh mesh) =>
            (mesh.vertexCount, mesh.subMeshCount, mesh.bounds);

        int FindDistanceFieldSource(Mesh mesh)
        {
            if (!m_DistanceFieldSources.TryGetValue(DistanceFieldShape(mesh), out var indices))
                return -1;

            Hash128 signature = default;
            foreach (int index in indices)
            {
                Entry source = m_Entries[index];
                if (source.mesh == null || source.mesh.vertexCount != mesh.vertexCount ||
                    source.mesh.subMeshCount != mesh.subMeshCount || source.mesh.bounds != mesh.bounds)
                    continue;
                if (!signature.isValid && !DistanceFieldMeshSignature.TryCompute(mesh, out signature))
                    return -1;
                Hash128 expected = source.distanceFieldGeometryHash;
                if (!expected.isValid && !m_FieldHashes.TryGetValue(source.mesh, out expected))
                {
                    DistanceFieldMeshSignature.TryCompute(source.mesh, out expected);
                    m_FieldHashes.Add(source.mesh, expected);
                }
                if (expected.isValid && signature == expected)
                    return index;
            }
            return -1;
        }

        internal bool InvalidateDistanceFieldAlias(EntityId mesh)
        {
            bool removed = m_DistanceFieldAliases.Remove(mesh);
            if (Resources.EntityIdToObject(mesh) is Mesh source && TryGetEntry(source, out var entry) && entry.distanceField != null)
            {
                m_AliasRevision = -1;
                return true;
            }
            return removed;
        }

        internal bool TryGetEntry(Mesh mesh, out Entry entry)
        {
            entry = default;
            if (mesh == null)
                return false;
            if (!m_LookupValid)
                RebuildLookup();
            if (!m_Lookup.TryGetValue(mesh, out int index))
                return false;
            entry = m_Entries[index];
            return true;
        }

        public string GetPath(in Entry entry) => Path.Combine(CacheFolder, entry.file);

        public void Set(Entry entry)
        {
            Revision++;
            if (!m_LookupValid)
                RebuildLookup();
            if (m_Lookup.TryGetValue(entry.mesh, out int index))
                m_Entries[index] = entry;
            else
            {
                m_Lookup[entry.mesh] = m_Entries.Count;
                m_Entries.Add(entry);
            }
        }

        public bool Remove(Mesh mesh)
        {
            int removed = m_Entries.RemoveAll(e => e.mesh == mesh || e.mesh == null);
            m_LookupValid = false;
            if (removed > 0)
                Revision++;
            return removed > 0;
        }

        internal bool RemoveRaster(Mesh mesh)
        {
            if (!TryGet(mesh, out var entry))
                return false;
            if (entry.distanceField == null && entry.rayTracing == null)
                return Remove(mesh);
            entry.file = null;
            entry.voxelResolution = 0;
            entry.impostorMaterials = null;
            entry.sourceHash = 0;
            Set(entry);
            return true;
        }

        public bool RemoveMissing()
        {
            int removed = m_Entries.RemoveAll(e => e.mesh == null || (string.IsNullOrEmpty(e.file) && e.distanceField == null && e.rayTracing == null));
            m_LookupValid = false;
            if (removed > 0)
                Revision++;
            return removed > 0;
        }

        void RebuildLookup()
        {
            m_Lookup.Clear();
            for (int i = 0; i < m_Entries.Count; i++)
                if (m_Entries[i].mesh != null)
                    m_Lookup[m_Entries[i].mesh] = i;
            m_LookupValid = true;
        }

        void OnEnable()
        {
            m_LookupValid = false;
            m_AliasRevision = -1;
        }

        public static void SetInstance(GeometryCatalog catalog) => s_Instance = catalog;
    }
}
