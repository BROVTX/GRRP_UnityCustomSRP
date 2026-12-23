using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed partial class TerrainSystem : IDisposable
    {
        const int kMaxLods = 16;
        const int kMaxLayers = 8;
        const int kNodeCapacity = 1 << 15;
        const int kTreePlacementsPerFrame = 4096;
        const int kDetailPlacementsPerFrame = 8192;
        const double kVegetationMilliseconds = 3;

        sealed class TreeLoad
        {
            public TreeInstance[] instances;
            public TreePart[][] parts;
            public List<Matrix4x4>[] placements;
            public int next;
        }

        sealed class Entry
        {
            public Terrain terrain;
            public Material material;
            public int slot;
            public int materialSlot = -1;
            public bool dirty = true;
            public bool heightValid;
            public int layer = -1;
            public int heightmapResolution;
            public bool unityHidden;
            public bool drewHeightmap;
            public bool drewTrees;
            public readonly List<InstanceSet> trees = new List<InstanceSet>();
            public bool treesDirty = true;
            public int treeCount = -1;
            public int treeEpoch = -1;
            public readonly HashSet<EntityId> treeSources = new();
            public TerrainData treeData;
            public Vector3 treeSize;
            public Matrix4x4 treeOrigin;
            public TreeLoad treeLoad;
            public readonly List<InstanceSet> details = new List<InstanceSet>();
            public bool detailsDirty = true;
            public int detailSignature = -1;
            public int detailEpoch = -1;
            public readonly HashSet<EntityId> detailSources = new();
            public Matrix4x4 detailOrigin;
            public float detailDensity = -1f;
            public DetailLoad detailLoad;
        }

        struct TreePart
        {
            public Mesh mesh;
            public Material[] materials;
            public Matrix4x4 local;
            public bool castShadows;
            public GRRPAssembly assembly;
        }

        public const uint TerrainPickBit = 0x80000000u;

        static readonly int s_TerrainCount = Shader.PropertyToID("_TerrainCount");
        static readonly int s_TerrainNodeCapacity = Shader.PropertyToID("_TerrainNodeCapacity");
        static readonly int s_TerrainNodes = Shader.PropertyToID("_TerrainNodes");
        static readonly int s_TerrainCounters = Shader.PropertyToID("_TerrainCounters");
        static readonly int s_TerrainArgs = Shader.PropertyToID("_TerrainArgs");
        static readonly int s_Control0 = Shader.PropertyToID("_Control0");
        static readonly int s_Control1 = Shader.PropertyToID("_Control1");
        static readonly int s_ControlSize0 = Shader.PropertyToID("_ControlSize0");
        static readonly int s_ControlSize1 = Shader.PropertyToID("_ControlSize1");
        static readonly int[] s_LayerColorMin = new int[kMaxLayers];
        static readonly int[] s_LayerColorRange = new int[kMaxLayers];
        static readonly int s_LayerCount = Shader.PropertyToID("_LayerCount");
        static readonly int[] s_Splat = new int[kMaxLayers];
        static readonly int[] s_Normal = new int[kMaxLayers];
        static readonly int[] s_LayerST = new int[kMaxLayers];
        static readonly int[] s_LayerParams = new int[kMaxLayers];

        readonly GRRPAsset m_Asset;
        readonly MaterialRegistry m_Materials;
        readonly SceneSystem m_Scene;
        readonly List<TreePart> m_PartScratch = new List<TreePart>();
        readonly Dictionary<GameObject, TreePart[]> m_VegetationParts = new Dictionary<GameObject, TreePart[]>();
        int m_VegetationCursor;
        readonly List<Entry> m_Entries = new List<Entry>();
        readonly Dictionary<Terrain, Entry> m_Lookup = new Dictionary<Terrain, Entry>();
        readonly List<Terrain> m_Seen = new List<Terrain>();
        readonly ComputeShader m_Compute;
        readonly int kRoots, kAdvance, kNodes;
        readonly GraphicsBuffer m_NodeBuffer;
        readonly GraphicsBuffer m_Counters;
        readonly GraphicsBuffer m_Args;
        GraphicsBuffer m_Terrains;
        GraphicsBuffer m_LodRanges;
        RenderTexture m_HeightAtlas;
        NativeArray<GpuTerrain> m_TerrainData;
        NativeArray<Vector4> m_LodData;
        readonly uint[] m_ZeroCounters = new uint[4];
        bool m_DataDirty = true;

        static TerrainSystem()
        {
            for (int i = 0; i < kMaxLayers; i++)
            {
                s_Splat[i] = Shader.PropertyToID("_Splat" + i);
                s_Normal[i] = Shader.PropertyToID("_Normal" + i);
                s_LayerST[i] = Shader.PropertyToID("_LayerST" + i);
                s_LayerParams[i] = Shader.PropertyToID("_LayerParams" + i);
                s_LayerColorMin[i] = Shader.PropertyToID("_LayerColorMin" + i);
                s_LayerColorRange[i] = Shader.PropertyToID("_LayerColorRange" + i);
            }
        }

        public TerrainSystem(GRRPAsset asset, MaterialRegistry materials, SceneSystem scene)
        {
            m_Asset = asset;
            m_Materials = materials;
            m_Scene = scene;
            m_Compute = GRRPResources.Terrain;
            kRoots = m_Compute.FindKernel("TerrainRoots");
            kAdvance = m_Compute.FindKernel("TerrainAdvance");
            kNodes = m_Compute.FindKernel("TerrainNodes");
            m_NodeBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kNodeCapacity, 16) { name = "GRRP Terrain Nodes" };
            m_Counters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 4, 4) { name = "GRRP Terrain Counters" };
            m_Args = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 4, 4) { name = "GRRP Terrain Args" };
            AllocateTerrainBuffers(4);
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            TerrainCallbacks.textureChanged += OnTextureChanged;
        }

        public int ActiveCount => m_Entries.Count;
        internal bool HasPendingVegetation
        {
            get
            {
                foreach (var entry in m_Entries)
                    if (entry.treesDirty || entry.detailsDirty || entry.treeLoad != null || entry.detailLoad != null)
                        return true;
                return false;
            }
        }
        public int Version { get; private set; }
        public int ContentVersion { get; private set; }
        public GraphicsBuffer Terrains => m_Terrains;
        public GraphicsBuffer LodRanges => m_LodRanges;
        public Texture HeightAtlas => m_HeightAtlas;

        void AllocateTerrainBuffers(int capacity)
        {
            m_Terrains?.Release();
            m_LodRanges?.Release();
            if (m_TerrainData.IsCreated)
                m_TerrainData.Dispose();
            if (m_LodData.IsCreated)
                m_LodData.Dispose();
            m_Terrains = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 48) { name = "GRRP Terrains" };
            m_LodRanges = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * kMaxLods, 16) { name = "GRRP Terrain Lods" };
            m_TerrainData = new NativeArray<GpuTerrain>(capacity, Allocator.Persistent);
            m_LodData = new NativeArray<Vector4>(capacity * kMaxLods, Allocator.Persistent);
            Version++;
            m_DataDirty = true;
        }

        public GameObject GetTerrainObject(int slot) => slot >= 0 && slot < m_Entries.Count && m_Entries[slot].terrain != null ? m_Entries[slot].terrain.gameObject : null;

        public void CollectSelection(List<GameObject> objects, List<uint> output)
        {
            foreach (var entry in m_Entries)
                if (objects.Contains(entry.terrain.gameObject))
                    output.Add(TerrainPickBit | (uint)entry.slot);
        }

        public void Invalidate()
        {
            foreach (var entry in m_Entries)
            {
                entry.dirty = true;
                entry.treesDirty = true;
                entry.detailsDirty = true;
            }
        }

        public void RestoreUnityRendering()
        {
            foreach (var entry in m_Entries)
                ShowUnityRendering(entry);
        }

        static void HideUnityRendering(Entry entry)
        {
            if (entry.unityHidden)
                return;
            Terrain terrain = entry.terrain;
            entry.drewHeightmap = terrain.drawHeightmap;
            entry.drewTrees = terrain.drawTreesAndFoliage;
            terrain.drawHeightmap = false;
            terrain.drawTreesAndFoliage = false;
            entry.unityHidden = true;
        }

        static void ShowUnityRendering(Entry entry)
        {
            if (!entry.unityHidden)
                return;
            entry.unityHidden = false;
            if (entry.terrain == null)
                return;
            entry.terrain.drawHeightmap = entry.drewHeightmap;
            entry.terrain.drawTreesAndFoliage = entry.drewTrees;
        }

        void ClearTrees(Entry entry)
        {
            foreach (var batch in entry.trees)
                m_Scene.RemoveBatch(batch);
            entry.trees.Clear();
            entry.treeLoad = null;
        }

        TreePart[] GetVegetationParts(GameObject prefab)
        {
            if (prefab == null)
                return Array.Empty<TreePart>();
            if (!m_VegetationParts.TryGetValue(prefab, out TreePart[] parts))
                m_VegetationParts.Add(prefab, parts = CollectTreeParts(prefab));
            return parts;
        }

        void SyncTrees(Entry entry, ref int budget, long deadline)
        {
            Terrain terrain = entry.terrain;
            TerrainData data = terrain.terrainData;
            Matrix4x4 origin = terrain.transform.localToWorldMatrix;
            if (entry.treesDirty || entry.treeData != data || entry.treeSize != data.size || entry.treeCount != data.treeInstanceCount ||
                m_Scene.BatchSourcesChanged(entry.treeSources, entry.treeEpoch) || entry.treeOrigin != origin)
            {
                if (budget <= 0 || Stopwatch.GetTimestamp() >= deadline)
                    return;
                ClearTrees(entry);
                entry.treeData = data;
                entry.treeSize = data.size;
                entry.treesDirty = false;
                entry.treeCount = data.treeInstanceCount;
                entry.treeEpoch = m_Scene.BatchSourceVersion;
                entry.treeSources.Clear();
                entry.treeOrigin = origin;
                if (entry.treeCount > 0)
                {
                    TreePrototype[] prototypes = data.treePrototypes;
                    var parts = new TreePart[prototypes.Length][];
                    for (int i = 0; i < parts.Length; i++)
                        parts[i] = GetVegetationParts(prototypes[i].prefab);
                    RecordVegetationSources(parts, entry.treeSources);
                    entry.treeLoad = new TreeLoad
                    {
                        instances = data.treeInstances,
                        parts = parts,
                        placements = new List<Matrix4x4>[parts.Length]
                    };
                }
            }
            entry.treeEpoch = m_Scene.BatchSourceVersion;
            TreeLoad load = entry.treeLoad;
            if (load == null || budget <= 0 || Stopwatch.GetTimestamp() >= deadline)
                return;

            Vector3 position = terrain.GetPosition();
            Vector3 size = data.size;
            while (load.next < load.instances.Length && budget > 0)
            {
                if ((load.next & 63) == 0 && Stopwatch.GetTimestamp() >= deadline)
                    break;
                TreeInstance tree = load.instances[load.next++];
                int prototype = tree.prototypeIndex;
                if ((uint)prototype >= (uint)load.parts.Length || load.parts[prototype].Length == 0)
                    continue;
                (load.placements[prototype] ??= new List<Matrix4x4>()).Add(Matrix4x4.TRS(position + Vector3.Scale(tree.position, size),
                    Quaternion.AngleAxis(tree.rotation * Mathf.Rad2Deg, Vector3.up), new Vector3(tree.widthScale, tree.heightScale, tree.widthScale)));
                budget -= load.parts[prototype].Length;
            }
            FlushPlacements(terrain.gameObject, load.parts, load.placements, entry.trees);
            if (load.next == load.instances.Length)
                entry.treeLoad = null;
        }

        static void RecordVegetationSources(TreePart[][] parts, HashSet<EntityId> sources)
        {
            foreach (var prototype in parts)
                foreach (var part in prototype)
                    if (part.mesh != null)
                        sources.Add(part.mesh.GetInstanceID());
        }

        void FlushPlacements(GameObject owner, TreePart[][] parts, List<Matrix4x4>[] placements, List<InstanceSet> output)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                var batch = placements[i];
                if (batch == null || batch.Count == 0)
                    continue;
                AddBatches(owner, parts[i], batch, output);
                batch.Clear();
            }
        }

        // Adds one batch per part of a prototype, holding the part at every placement.
        void AddBatches(GameObject owner, TreePart[] parts, List<Matrix4x4> placements, List<InstanceSet> output)
        {
            if (parts.Length == 0 || placements.Count == 0)
                return;
            var matrices = new NativeArray<Matrix4x4>(placements.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            foreach (var part in parts)
            {
                for (int i = 0; i < placements.Count; i++)
                    matrices[i] = placements[i] * part.local;
                InstanceSet batch = m_Scene.AddBatch(owner, part.mesh, part.materials, matrices, part.castShadows, part.assembly);
                if (batch != null)
                    output.Add(batch);
            }
            matrices.Dispose();
        }

        TreePart[] CollectTreeParts(GameObject prefab)
        {
            m_PartScratch.Clear();
            if (prefab == null)
                return Array.Empty<TreePart>();
            Renderer[] renderers = null;
            LODGroup group = prefab.GetComponentInChildren<LODGroup>();
            if (group != null)
            {
                LOD[] lods = group.GetLODs();
                if (lods.Length > 0)
                    renderers = lods[0].renderers;
            }
            renderers ??= prefab.GetComponentsInChildren<MeshRenderer>();
            Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
            foreach (var renderer in renderers)
            {
                if (!(renderer is MeshRenderer meshRenderer) || !meshRenderer.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null)
                    continue;
                m_PartScratch.Add(new TreePart
                {
                    mesh = filter.sharedMesh,
                    materials = meshRenderer.sharedMaterials,
                    local = toRoot * meshRenderer.transform.localToWorldMatrix,
                    castShadows = meshRenderer.shadowCastingMode != ShadowCastingMode.Off,
                    assembly = meshRenderer.GetComponent<GRRPAssembly>()
                });
            }
            return m_PartScratch.ToArray();
        }

        void OnHeightmapChanged(Terrain terrain, RectInt region, bool synched)
        {
            if (m_Lookup.TryGetValue(terrain, out Entry entry))
                entry.dirty = true;
        }

        void OnTextureChanged(Terrain terrain, string textureName, RectInt region, bool synched)
        {
            if (m_Lookup.TryGetValue(terrain, out Entry entry))
                entry.dirty = true;
        }

        static bool IsEligible(Terrain terrain, Material material)
        {
            if (terrain == null || !terrain.isActiveAndEnabled || terrain.terrainData == null || material == null)
                return false;
#if UNITY_EDITOR
            if (UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(terrain.gameObject.scene))
                return false;
#endif
            return material.FindPass(MaterialRegistry.ResolvePass) >= 0;
        }

        Material TemplateFor(Terrain terrain)
        {
            if (terrain.materialTemplate != null)
                return terrain.materialTemplate;
            return m_Asset.defaultTerrainMaterial;
        }

        public void Update(CommandBuffer cmd, int frame, Vector3 cameraPosition)
        {
            m_Seen.Clear();
            foreach (var terrain in Terrain.activeTerrains)
            {
                Material template = TemplateFor(terrain);
                if (!IsEligible(terrain, template))
                    continue;
                m_Seen.Add(terrain);
                if (!m_Lookup.TryGetValue(terrain, out Entry entry))
                {
                    entry = new Entry { terrain = terrain, slot = m_Entries.Count };
                    entry.material = new Material(template) { name = template.name + " (GRRP " + terrain.name + ")", hideFlags = HideFlags.HideAndDontSave };
                    m_Entries.Add(entry);
                    m_Lookup.Add(terrain, entry);
                    m_DataDirty = true;
                }
                else if (entry.material.shader != template.shader)
                {
                    entry.material.shader = template.shader;
                    entry.dirty = true;
                }
                if (entry.layer != terrain.gameObject.layer)
                {
                    entry.layer = terrain.gameObject.layer;
                    m_DataDirty = true;
                }
                if (entry.terrain.transform.hasChanged)
                {
                    entry.terrain.transform.hasChanged = false;
                    m_DataDirty = true;
                }
            }

            for (int i = m_Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = m_Entries[i];
                if (m_Seen.Contains(entry.terrain))
                    continue;
                Remove(entry);
            }

            if (m_Entries.Count == 0)
                return;
            foreach (var entry in m_Entries)
                HideUnityRendering(entry);

            m_VegetationParts.Clear();
            int start = m_VegetationCursor % m_Entries.Count;
            m_VegetationCursor = (start + 1) % m_Entries.Count;
            long ticks = (long)(Stopwatch.Frequency * (kVegetationMilliseconds / 1000));
            int treeBudget = kTreePlacementsPerFrame;
            long deadline = Stopwatch.GetTimestamp() + ticks;
            for (int i = 0; i < m_Entries.Count; i++)
                SyncTrees(m_Entries[(start + i) % m_Entries.Count], ref treeBudget, deadline);
            int detailBudget = kDetailPlacementsPerFrame;
            deadline = Stopwatch.GetTimestamp() + ticks;
            for (int i = 0; i < m_Entries.Count; i++)
                SyncDetails(m_Entries[(start + i) % m_Entries.Count], cameraPosition, ref detailBudget, deadline);
            if (m_Entries.Count > m_TerrainData.Length)
                AllocateTerrainBuffers(Mathf.NextPowerOfTwo(m_Entries.Count));
            EnsureAtlas();

            foreach (var entry in m_Entries)
            {
                if (!entry.dirty)
                    continue;
                entry.dirty = false;
                SyncMaterial(entry);
                SyncHeights(cmd, entry);
                m_DataDirty = true;
            }

            if (m_DataDirty)
            {
                m_DataDirty = false;
                ContentVersion++;
                for (int i = 0; i < m_Entries.Count; i++)
                    WriteTerrain(i, m_Entries[i]);
                cmd.SetBufferData(m_Terrains, m_TerrainData, 0, 0, m_Entries.Count);
                cmd.SetBufferData(m_LodRanges, m_LodData, 0, 0, m_Entries.Count * kMaxLods);
            }
        }

        void Remove(Entry entry)
        {
            ClearTrees(entry);
            ClearDetails(entry);
            ShowUnityRendering(entry);
            if (entry.materialSlot >= 0)
                m_Materials.Release(entry.material);
            if (entry.material != null)
                UnityEngine.Object.DestroyImmediate(entry.material);
            m_Lookup.Remove(entry.terrain);
            m_Entries.Remove(entry);
            for (int i = 0; i < m_Entries.Count; i++)
            {
                m_Entries[i].slot = i;
                m_Entries[i].dirty = true;
            }
            m_DataDirty = true;
            Version++;
        }

        void EnsureAtlas()
        {
            int resolution = 0;
            foreach (var entry in m_Entries)
                resolution = Math.Max(resolution, entry.terrain.terrainData.heightmapResolution);
            int slices = Mathf.NextPowerOfTwo(Math.Max(1, m_Entries.Count));
            if (m_HeightAtlas != null && m_HeightAtlas.width == resolution && m_HeightAtlas.volumeDepth >= m_Entries.Count)
                return;
            if (m_HeightAtlas != null)
            {
                m_HeightAtlas.Release();
                UnityEngine.Object.DestroyImmediate(m_HeightAtlas);
            }
            var desc = new RenderTextureDescriptor(resolution, resolution, GraphicsFormat.R16_UNorm, GraphicsFormat.None, 1)
            {
                dimension = TextureDimension.Tex2DArray,
                volumeDepth = slices,
                msaaSamples = 1
            };
            m_HeightAtlas = new RenderTexture(desc) { name = "GRRP Terrain Heights", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            m_HeightAtlas.Create();
            foreach (var entry in m_Entries)
                entry.dirty = true;
            Version++;
        }

        void SyncHeights(CommandBuffer cmd, Entry entry)
        {
            TerrainData data = entry.terrain.terrainData;
            RenderTexture heights = data.heightmapTexture;
            entry.heightmapResolution = data.heightmapResolution;
            entry.heightValid = heights != null && heights.width == m_HeightAtlas.width && heights.graphicsFormat == m_HeightAtlas.graphicsFormat;
            if (!entry.heightValid)
            {
                Debug.LogWarning($"GRRP: terrain '{entry.terrain.name}' uses a different heightmap resolution or format than the other terrains and is skipped.");
                return;
            }
            cmd.CopyTexture(heights, 0, 0, m_HeightAtlas, entry.slot, 0);
        }

        void SyncMaterial(Entry entry)
        {
            TerrainData data = entry.terrain.terrainData;
            Material material = entry.material;
            Texture2D[] controls = data.alphamapTextures;
            Texture2D control0 = controls.Length > 0 ? controls[0] : Texture2D.redTexture;
            Texture2D control1 = controls.Length > 1 ? controls[1] : Texture2D.blackTexture;
            material.SetTexture(s_Control0, control0);
            material.SetTexture(s_Control1, control1);
            material.SetVector(s_ControlSize0, new Vector4(1f / control0.width, 1f / control0.height, 0f, 0f));
            material.SetVector(s_ControlSize1, new Vector4(1f / control1.width, 1f / control1.height, 0f, 0f));
            TerrainLayer[] layers = data.terrainLayers;
            int count = Math.Min(layers.Length, kMaxLayers);
            material.SetFloat(s_LayerCount, count);
            Vector3 size = data.size;
            for (int i = 0; i < kMaxLayers; i++)
            {
                TerrainLayer layer = i < count ? layers[i] : null;
                material.SetVector(s_LayerColorMin[i], layer != null ? layer.diffuseRemapMin : Vector4.zero);
                material.SetVector(s_LayerColorRange[i], layer != null ? layer.diffuseRemapMax - layer.diffuseRemapMin : Vector4.one);
                if (layer == null)
                {
                    material.SetTexture(s_Splat[i], Texture2D.grayTexture);
                    material.SetTexture(s_Normal[i], Texture2D.normalTexture);
                    material.SetVector(s_LayerST[i], new Vector4(1, 1, 0, 0));
                    material.SetVector(s_LayerParams[i], new Vector4(0f, 0.2f, 1f, 0f));
                    continue;
                }
                Vector2 tile = new Vector2(Mathf.Max(0.01f, layer.tileSize.x), Mathf.Max(0.01f, layer.tileSize.y));
                material.SetTexture(s_Splat[i], layer.diffuseTexture != null ? layer.diffuseTexture : Texture2D.grayTexture);
                material.SetTexture(s_Normal[i], layer.normalMapTexture != null ? layer.normalMapTexture : Texture2D.normalTexture);
                material.SetVector(s_LayerST[i], new Vector4(size.x / tile.x, size.z / tile.y, layer.tileOffset.x / tile.x, layer.tileOffset.y / tile.y));
                material.SetVector(s_LayerParams[i], new Vector4(layer.metallic, layer.smoothness, layer.normalScale, layer.normalMapTexture != null ? 1f : 0f));
            }
            if (entry.materialSlot < 0)
                entry.materialSlot = m_Materials.Acquire(material);
            else
                m_Materials.Refresh(material);
        }

        void WriteTerrain(int index, Entry entry)
        {
            TerrainData data = entry.terrain.terrainData;
            int resolution = data.heightmapResolution;
            int quads = Math.Max(1, resolution - 1);
            int maxLod = 0;
            while ((8 << maxLod) < quads && maxLod < kMaxLods - 1)
                maxLod++;
            Vector3 size = data.size;
            m_TerrainData[index] = new GpuTerrain
            {
                origin = entry.terrain.GetPosition(),
                heightScale = size.y * 2f,
                size = size,
                heightSlice = (uint)index,
                resolution = (uint)resolution,
                materialIndex = (uint)Math.Max(0, entry.materialSlot),
                maxLod = (uint)maxLod,
                flags = (uint)(index * kMaxLods)
            };
            float texel = size.x / quads;
            float baseRange = 8f * texel * Mathf.Max(0.5f, m_Asset.geometry.terrainLodDistance);
            for (int lod = 0; lod < kMaxLods; lod++)
            {
                float range = baseRange * (1 << Math.Min(lod, 20));
                m_LodData[index * kMaxLods + lod] = new Vector4(range * 0.7f, 1f / (range * 0.3f), range, 0f);
            }
        }

        public void Cull(CommandBuffer cmd, int viewSlot, GraphicsBuffer viewConstants, GraphicsBuffer counters, GraphicsBuffer visible, GraphicsBuffer visiblePages, int listCapacity, in ClusterView view, GraphicsBuffer pageMask, GraphicsBuffer views)
        {
            if (m_Entries.Count == 0)
                return;
            var cs = m_Compute;
            cmd.SetComputeConstantBufferParam(cs, ShaderIDs.GRRPView, viewConstants, viewSlot * 512, 512);
            cmd.SetComputeIntParam(cs, s_TerrainCount, m_Entries.Count);
            cmd.SetComputeIntParam(cs, s_TerrainNodeCapacity, kNodeCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.ListCapacity, listCapacity);
            foreach (int kernel in new[] { kRoots, kAdvance, kNodes })
            {
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Terrains, m_Terrains);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.TerrainLods, m_LodRanges);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Counters, counters);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisibleOut, visible);
                cmd.SetComputeBufferParam(cs, kernel, s_TerrainNodes, m_NodeBuffer);
                cmd.SetComputeBufferParam(cs, kernel, s_TerrainCounters, m_Counters);
                cmd.SetComputeBufferParam(cs, kernel, s_TerrainArgs, m_Args);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VsmPageMask, pageMask);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VsmViews, views);
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisiblePagesOut, visiblePages);
            }
            cmd.SetBufferData(m_Counters, m_ZeroCounters);
            cmd.DispatchCompute(cs, kRoots, (m_Entries.Count + 63) / 64, 1, 1);
            int levels = 1;
            foreach (var entry in m_Entries)
            {
                int quads = Math.Max(1, entry.terrain.terrainData.heightmapResolution - 1);
                int lods = 1;
                while ((8 << (lods - 1)) < quads && lods < kMaxLods)
                    lods++;
                levels = Math.Max(levels, lods);
            }
            for (int level = 0; level < levels; level++)
            {
                cmd.DispatchCompute(cs, kAdvance, 1, 1, 1);
                cmd.DispatchCompute(cs, kNodes, m_Args, 0);
            }
        }

        public void BindGlobals(CommandBuffer cmd)
        {
            cmd.SetGlobalBuffer(ShaderIDs.Terrains, m_Terrains);
            cmd.SetGlobalBuffer(ShaderIDs.TerrainLods, m_LodRanges);
            if (m_HeightAtlas != null)
                cmd.SetGlobalTexture(ShaderIDs.HeightAtlas, m_HeightAtlas);
        }

        public void Dispose()
        {
            ReleaseTraceTargets();
            TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
            TerrainCallbacks.textureChanged -= OnTextureChanged;
            foreach (var entry in new List<Entry>(m_Entries))
                Remove(entry);
            m_NodeBuffer.Release();
            m_Counters.Release();
            m_Args.Release();
            m_Terrains?.Release();
            m_LodRanges?.Release();
            if (m_TerrainData.IsCreated)
                m_TerrainData.Dispose();
            if (m_LodData.IsCreated)
                m_LodData.Dispose();
            if (m_HeightAtlas != null)
            {
                m_HeightAtlas.Release();
                UnityEngine.Object.DestroyImmediate(m_HeightAtlas);
            }
        }
    }
}
