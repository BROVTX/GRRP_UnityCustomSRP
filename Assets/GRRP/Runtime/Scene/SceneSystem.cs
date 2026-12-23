using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering.GRRPBridge;

namespace GRRP
{
    // Instances rendered as clusters. Identical objects share an InstancePrototype (geometry,
    // materials, assembly); each source places them through an InstanceSet: one per MeshRenderer,
    // or one batch of any size per terrain prototype or GRRPInstanceBatch. A set owns a contiguous
    // range of the GPU instance buffer.
    sealed partial class SceneSystem : IDisposable
    {
        internal struct DistanceFieldRenderer
        {
            public Mesh mesh;
            public Material material;
            public Material[] materials;
            public Matrix4x4 localToWorld;
            public int layer, lod;
            public LODGroup lodGroup;
            public bool groupEnabled, castShadows;
        }

        internal struct RayTracingSource
        {
            public EntityId id;
            public Mesh mesh;
            public Material[] materials;
            public Material bounceFallback;
            public Matrix4x4 localToWorld;
            public int layer;
            public bool castShadows;
        }

        public const int TransientCapacity = 1 << 17;
        // Larger batches use one sphere per group of instance chunks for shadow invalidation.
        const int kPerInstanceInvalidation = 64;

        public static Action<Mesh, Material[]> GeometryMissing;
        internal static Action<Mesh> DistanceFieldMissing;
        static bool s_StaticBatchLogged;

        readonly GRRPAsset m_Asset;
        readonly GeometryRegistry m_Geometry;
        readonly MaterialRegistry m_Materials;
        readonly GRRPSceneTracker m_Tracker;
        readonly Dictionary<PrototypeKey, InstancePrototype> m_Prototypes = new Dictionary<PrototypeKey, InstancePrototype>();
        readonly Dictionary<EntityId, InstanceSet> m_Renderers = new Dictionary<EntityId, InstanceSet>();
        readonly HashSet<InstanceSet> m_Batches = new HashSet<InstanceSet>();
        readonly Dictionary<EntityId, DistanceFieldRenderer> m_DistanceFieldRenderers = new Dictionary<EntityId, DistanceFieldRenderer>();
        // Number of prototypes using each mesh, and the meshes of distance field renderers as of
        // m_DistanceFieldMeshesVersion. Mesh edits matter only for meshes in either.
        readonly Dictionary<EntityId, int> m_MeshUsers = new Dictionary<EntityId, int>();
        readonly HashSet<EntityId> m_DistanceFieldMeshes = new HashSet<EntityId>();
        int m_DistanceFieldMeshesVersion = -1;
        readonly List<InstanceSet> m_Moved = new List<InstanceSet>();
        readonly Dictionary<Mesh, AssemblyType> m_AssemblyTypes = new Dictionary<Mesh, AssemblyType>();
        readonly List<AssemblyType> m_TypesById = new List<AssemblyType>();
        readonly Stack<int> m_FreeTypeIds = new Stack<int>();
        readonly RangeAllocator m_PlacementRanges = new RangeAllocator();
        readonly RangeAllocator m_PartRanges = new RangeAllocator();
        GpuBuffer m_TypeBuffer;
        GpuBuffer m_PlacementBuffer;
        GpuBuffer m_PartBuffer;
        NativeList<GpuAssemblyType> m_TypeData;
        NativeList<GpuAssemblyPlacement> m_PlacementData;
        NativeList<GpuAssemblyPart> m_PartData;
        int2Range m_DirtyTypes;
        int2Range m_DirtyPlacements;
        int2Range m_DirtyParts;
        readonly Dictionary<int, GameObject> m_SingleOwners = new();
        readonly SortedList<int, InstanceSet> m_BatchOwners = new();
        readonly RangeAllocator m_GpuRanges = new RangeAllocator();
        readonly RangeAllocator m_MaterialRanges = new RangeAllocator();
        readonly GpuBuffer m_Gpu;
        readonly GpuBuffer m_GpuMaterials;
        readonly GpuBuffer m_GpuChunks;
        NativeList<GpuInstance> m_Data;
        NativeList<Vector4> m_Chunks;
        NativeList<uint> m_MaterialData;
        readonly DirtyRanges m_DirtyInstances = new();
        readonly DirtyRanges m_DirtyChunks = new();
        int2Range m_DirtyMaterials;
        int m_PendingInstances;
        int m_Frame;
        bool m_FullScanPending = true;
        readonly Queue<MeshRenderer> m_PendingRenderers = new Queue<MeshRenderer>();
        readonly Queue<InstancePrototype> m_ReadyPrototypes = new();
        readonly HashSet<MeshRenderer> m_PendingRendererSet = new HashSet<MeshRenderer>();
        readonly HashSet<Mesh> m_MeshesToReevaluate = new HashSet<Mesh>();
        readonly List<EntityId> m_RenderersToReevaluate = new List<EntityId>();
        bool m_VoxelFoliage;

        readonly List<MeshRenderer> m_ChangedRenderers = new List<MeshRenderer>();
        readonly HashSet<EntityId> m_ChangedRendererIds = new();
        readonly List<EntityId> m_Destroyed = new List<EntityId>();
        readonly List<EntityId> m_ChangedMaterials = new List<EntityId>();
        readonly List<EntityId> m_ChangedMeshes = new List<EntityId>();
        readonly List<EntityId> m_DestroyedMeshes = new List<EntityId>();
        readonly List<EntityId> m_Transformed = new List<EntityId>();
        readonly List<Matrix4x4> m_Matrices = new List<Matrix4x4>();
        readonly List<Material> m_SharedMaterials = new List<Material>();

        const int kShadowLogCapacity = 1 << 15;

        readonly ChangeJournal<Vector4> m_ShadowInvalidations = new(kShadowLogCapacity);

        public SceneSystem(GRRPAsset asset, GeometryRegistry geometry, MaterialRegistry materials)
        {
            m_Asset = asset;
            m_Geometry = geometry;
            m_Materials = materials;
            m_Tracker = new GRRPSceneTracker();
            m_Gpu = new GpuBuffer("GRRP Instances", GraphicsBuffer.Target.Structured, System.Runtime.InteropServices.Marshal.SizeOf<GpuInstance>(), 1024);
            m_GpuMaterials = new GpuBuffer("GRRP Instance Materials", GraphicsBuffer.Target.Structured, 4, 4096);
            m_GpuChunks = new GpuBuffer("GRRP Instance Chunks", GraphicsBuffer.Target.Structured, 16, 64);
            m_Chunks = new NativeList<Vector4>(64, Allocator.Persistent);
            m_Data = new NativeList<GpuInstance>(1024, Allocator.Persistent);
            m_MaterialData = new NativeList<uint>(4096, Allocator.Persistent);
            m_TypeBuffer = new GpuBuffer("GRRP Assembly Types", GraphicsBuffer.Target.Structured, System.Runtime.InteropServices.Marshal.SizeOf<GpuAssemblyType>(), 16);
            m_PlacementBuffer = new GpuBuffer("GRRP Assembly Placements", GraphicsBuffer.Target.Structured, System.Runtime.InteropServices.Marshal.SizeOf<GpuAssemblyPlacement>(), 1024);
            m_PartBuffer = new GpuBuffer("GRRP Assembly Parts", GraphicsBuffer.Target.Structured, System.Runtime.InteropServices.Marshal.SizeOf<GpuAssemblyPart>(), 64);
            m_TypeData = new NativeList<GpuAssemblyType>(16, Allocator.Persistent);
            m_PlacementData = new NativeList<GpuAssemblyPlacement>(1024, Allocator.Persistent);
            m_PartData = new NativeList<GpuAssemblyPart>(64, Allocator.Persistent);
            m_Geometry.ResourceReady += OnResourceReady;
            m_Geometry.ResourceFailed += OnResourceFailed;
            m_Geometry.PageResidencyChanged += OnPageResidencyChanged;
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        // ---------------------------------------------------------------------------------------
        // Shadow invalidation log

        public long ShadowInvalidationSequence => m_ShadowInvalidations.Version;

        public bool GetShadowInvalidations(long since, List<Vector4> output, int limit = int.MaxValue) =>
            m_ShadowInvalidations.Collect(since, output, limit);

        void InvalidateShadows(in GpuInstance data)
        {
            const uint required = GpuFlags.InstanceEnabled | GpuFlags.InstanceShadows;
            if ((data.flags & required) == required)
                m_ShadowInvalidations.Add(InstanceWriter.BoundsSphere(data));
        }

        void InvalidateShadows(InstanceSet set)
        {
            if (!set.active || !set.castShadows || !set.boundsWritten)
                return;
            if (set.Count > kPerInstanceInvalidation)
            {
                if (m_Asset.shadows.technique != ShadowTechnique.VirtualShadowMaps)
                {
                    InvalidateAllShadows();
                    return;
                }

                set.shadowChunks ??= BuildShadowChunks(set);
                foreach (Vector4 sphere in set.shadowChunks)
                    if (sphere.w >= 0f)
                        m_ShadowInvalidations.Add(sphere);
                return;
            }
            for (int i = 0; i < set.Count; i++)
                InvalidateShadows(m_Data[set.gpuStart + i]);
        }

        Vector4[] BuildShadowChunks(InstanceSet set)
        {
            const int placementsPerBounds = InstanceWriter.ChunkSize * 4;
            const uint required = GpuFlags.InstanceEnabled | GpuFlags.InstanceShadows;
            var bounds = new Vector4[(set.Count + placementsPerBounds - 1) / placementsPerBounds];
            var instances = m_Data.AsArray();
            int end = set.gpuStart + set.Count;
            for (int i = 0; i < bounds.Length; i++)
            {
                int start = set.gpuStart + i * placementsPerBounds;
                bounds[i] = InstanceWriter.ChunkSphere(instances, start, Math.Min(start + placementsPerBounds, end), required);
            }
            return bounds;
        }

        // Makes every consumer of the log miss entries, which makes it invalidate everything.
        void InvalidateAllShadows() => m_ShadowInvalidations.Invalidate();

        void OnPageResidencyChanged(GeometryRegistry.Resource resource)
        {
            foreach (var prototype in m_Prototypes.Values)
                if (prototype.geometry == resource)
                    foreach (var set in prototype.sets)
                        InvalidateShadows(set);
        }

        // ---------------------------------------------------------------------------------------
        // Public state

        public GraphicsBuffer Instances => m_Gpu;
        public GraphicsBuffer AssemblyTypes => m_TypeBuffer.Buffer;
        public GraphicsBuffer AssemblyPlacements => m_PlacementBuffer.Buffer;
        public GraphicsBuffer AssemblyParts => m_PartBuffer.Buffer;
        public int TransientBase => m_GpuRanges.Capacity;
        public GraphicsBuffer InstanceMaterials => m_GpuMaterials;
        public GpuBuffer InstanceBuffer => m_Gpu;
        public GpuBuffer InstanceMaterialBuffer => m_GpuMaterials;
        public int InstanceCount => m_GpuRanges.Capacity;
        // Bounding spheres of chunks of InstanceWriter.ChunkSize consecutive instances.
        public GraphicsBuffer InstanceChunks => m_GpuChunks;
        public int ChunkCount => (m_GpuRanges.Capacity + InstanceWriter.ChunkSize - 1) / InstanceWriter.ChunkSize;
        public int ActiveCount { get; private set; }
        internal int DistanceFieldVersion { get; private set; }
        internal int DistanceFieldInvalidationVersion { get; private set; }

        void InvalidateFieldTopology()
        {
            DistanceFieldVersion++;
            DistanceFieldInvalidationVersion++;
        }
        // Changes of the traced object set: additions, removals, meshes and materials. Streaming
        // activation does not change it.
        internal int RayTracingVersion { get; private set; }
        internal static Action<Mesh, Material[]> RayTracingMissing;
        public int TrackedCount => m_Renderers.Count;
        public int PendingCount => m_PendingInstances;
        // Changes when batches must be added again, after a full scan or a mesh edit removed them.
        internal int BatchSourceVersion { get; private set; }
        readonly Dictionary<EntityId, int> m_BatchSourceVersions = new();

        internal int BatchVersion(Mesh mesh) => mesh != null && m_BatchSourceVersions.TryGetValue(mesh.GetInstanceID(), out int version) ? version : 0;

        internal bool BatchSourcesChanged(HashSet<EntityId> sources, int since)
        {
            if (since == BatchSourceVersion)
                return false;
            foreach (EntityId mesh in sources)
                if (m_BatchSourceVersions.TryGetValue(mesh, out int version) && version > since)
                    return true;
            return false;
        }

        void InvalidateBatchSource(EntityId mesh) => m_BatchSourceVersions[mesh] = ++BatchSourceVersion;
        public bool IsDisposed { get; private set; }
        internal bool HasPendingRegistration => m_FullScanPending || m_PendingRenderers.Count > 0 ||
            m_ReadyPrototypes.Count > 0 || m_MeshesToReevaluate.Count > 0;

        // Renderers are reported with their id so transforms can be updated in place. Batch
        // instances (terrain trees, GRRPInstanceBatch) have no id and are grouped per mesh by the consumer.
        internal void CollectRayTracing(List<RayTracingSource> output)
        {
            foreach (var pair in m_DistanceFieldRenderers)
            {
                DistanceFieldRenderer entry = pair.Value;
                if (entry.lod > 0 || entry.materials == null)
                    continue;
                output.Add(new RayTracingSource
                {
                    id = pair.Key, mesh = entry.mesh, materials = entry.materials, localToWorld = entry.localToWorld,
                    bounceFallback = entry.material, layer = entry.layer, castShadows = entry.castShadows
                });
            }
            foreach (var set in m_Batches)
            {
                InstancePrototype prototype = set.prototype;
                Material bounceFallback = prototype.materials != null ? DistanceFieldMaterial(prototype.materials) : null;
                for (int i = 0; i < set.Count; i++)
                    output.Add(new RayTracingSource
                    {
                        mesh = prototype.mesh, materials = prototype.materials, localToWorld = set.matrices[i],
                        bounceFallback = bounceFallback, layer = set.layer, castShadows = set.castShadows
                    });
            }
        }

        // Mesh-field updates include placement, material binding and visibility owner. Ray tracing
        // still reads the transform-only stream independently.
        const int kFieldJournalCapacity = 8192;
        readonly ChangeJournal<EntityId> m_FieldMoves = new(kFieldJournalCapacity);
        readonly ChangeJournal<EntityId> m_FieldChanges = new(kFieldJournalCapacity);
        readonly ChangeJournal<Material> m_FieldMaterialChanges = new(kFieldJournalCapacity);
        internal long DistanceFieldTransformVersion => m_FieldMoves.Version;
        internal long DistanceFieldChangeVersion => m_FieldChanges.Version;
        internal long DistanceFieldMaterialVersion => m_FieldMaterialChanges.Version;

        internal bool TryGetFieldMoves(long since, List<EntityId> output) => m_FieldMoves.Collect(since, output);
        internal bool TryGetFieldChanges(long since, List<EntityId> output) => m_FieldChanges.Collect(since, output);
        internal bool TryGetFieldMaterialChanges(long since, List<Material> output) => m_FieldMaterialChanges.Collect(since, output);

        internal bool TryGetFieldTransform(EntityId id, out Matrix4x4 localToWorld)
        {
            bool found = m_DistanceFieldRenderers.TryGetValue(id, out var field);
            localToWorld = field.localToWorld;
            return found;
        }

        internal bool TryGetField(EntityId id, out DistanceFieldRenderer field, out int owner)
        {
            owner = m_Renderers.TryGetValue(id, out var set) && set.active ? set.gpuStart : -1;
            return m_DistanceFieldRenderers.TryGetValue(id, out field);
        }

        public GameObject GetGameObject(int gpuIndex)
        {
            if (gpuIndex < 0 || gpuIndex >= m_GpuRanges.Capacity)
                return null;
            if (m_SingleOwners.TryGetValue(gpuIndex, out GameObject owner))
                return owner;
            int first = 0;
            int last = m_BatchOwners.Count;
            while (first < last)
            {
                int middle = first + (last - first) / 2;
                if (m_BatchOwners.Keys[middle] <= gpuIndex)
                    first = middle + 1;
                else
                    last = middle;
            }
            if (first == 0)
                return null;
            InstanceSet batch = m_BatchOwners.Values[first - 1];
            return gpuIndex - batch.gpuStart < batch.Count ? batch.owner : null;
        }

        public void RequestFullScan() => m_FullScanPending = true;

        void OnSceneLoaded(Scene scene, LoadSceneMode mode) => RequestFullScan();
        void OnSceneUnloaded(Scene scene) => RequestFullScan();

        public void CollectGpuIndices(List<GameObject> objects, List<uint> output)
        {
            foreach (var go in objects)
            {
                foreach (var renderer in go.GetComponentsInChildren<MeshRenderer>())
                {
                    if (m_Renderers.TryGetValue(renderer.GetInstanceID(), out InstanceSet set) && set.active)
                        output.Add((uint)set.gpuStart);
                }
            }
            foreach (var set in m_Batches)
                if (set.active && objects.Contains(set.owner))
                    for (int i = 0; i < set.Count; i++)
                        output.Add((uint)(set.gpuStart + i));
        }

        // ---------------------------------------------------------------------------------------
        // Prototypes

        static bool UsesBakedImpostor(in GeometryCatalog.Entry entry, IReadOnlyList<Material> materials)
        {
            if (entry.impostorMaterials == null || materials.Count == 0)
                return false;
            bool found = false;
            for (int i = 0; i < entry.impostorMaterials.Length; ++i)
            {
                Material baked = entry.impostorMaterials[i];
                if (baked == null)
                    continue;
                if (materials[Math.Min(i, materials.Count - 1)] != baked)
                    return false;
                found = true;
            }
            return found;
        }

        InstancePrototype AcquirePrototype(in PrototypeKey key, Mesh mesh, IReadOnlyList<Material> materials, GRRPAssembly assembly,
            GeometryCatalog catalog, in GeometryCatalog.Entry entry)
        {
            if (m_Prototypes.TryGetValue(key, out InstancePrototype prototype))
                return prototype;
            var copy = new Material[materials.Count];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = materials[i];
            prototype = new InstancePrototype(new PrototypeKey(mesh, copy, AssemblyKey(assembly)), mesh, copy, AssemblyKey(assembly) != null ? assembly : null, UsesBakedImpostor(entry, materials));
            prototype.geometry = m_Geometry.Acquire(mesh, catalog.GetPath(entry));
            m_MeshUsers.TryGetValue(prototype.meshId, out int users);
            m_MeshUsers[prototype.meshId] = users + 1;
            m_Prototypes.Add(prototype.key, prototype);
            AddPrototypeMaterialUsers(prototype);
            prototype.assemblyType = AcquireAssembly(prototype.assembly);
            prototype.assemblyType?.owners.Add(prototype);
            if (prototype.geometry.IsRenderable)
                ActivatePrototype(prototype);
            return prototype;
        }

        void ActivatePrototype(InstancePrototype prototype)
        {
            int submeshes = Math.Max(1, prototype.geometry.SubmeshCount);
            var slots = new int[submeshes];
            for (int i = 0; i < submeshes; i++)
                slots[i] = m_Materials.Acquire(prototype.materials[Math.Min(i, prototype.materials.Length - 1)]);
            prototype.materialOffset = m_MaterialRanges.Allocate(submeshes);
            if (m_MaterialData.Length < prototype.materialOffset + submeshes)
                m_MaterialData.Resize(prototype.materialOffset + submeshes, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < submeshes; i++)
                m_MaterialData[prototype.materialOffset + i] = (uint)Math.Max(0, slots[i]);
            m_DirtyMaterials.Add(prototype.materialOffset, submeshes);
            prototype.materialSlots = slots;
            RefreshPrototypeMaterials(prototype);

            if (prototype.waiting != null && prototype.waiting.Count > 0)
                m_ReadyPrototypes.Enqueue(prototype);
        }

        // Re-reads the material properties copied into each placement after edits.
        void RefreshPrototypeMaterials(InstancePrototype prototype)
        {
            if (!prototype.Ready)
                return;
            bool foliage = prototype.voxelFoliage;
            bool hasWpo = prototype.hasWpo;
            float distance = prototype.voxelDistance;
            float displacementRadius = prototype.displacementRadius;
            prototype.displacementRadius = 0f;
            prototype.voxelFoliage = false;
            prototype.hasWpo = false;
            prototype.voxelDistance = 0f;
            for (int i = 0; i < prototype.materialSlots.Length; i++)
            {
                Material mat = prototype.materials[Math.Min(i, prototype.materials.Length - 1)];
                prototype.displacementRadius = Mathf.Max(prototype.displacementRadius, m_Materials.Tessellation.Radius(prototype.materialSlots[i]));
                if (m_Materials.HasWpo(mat, out float wpoRadius))
                {
                    prototype.hasWpo = true;
                    prototype.displacementRadius = Mathf.Max(prototype.displacementRadius, wpoRadius);
                }
                if (m_Materials.IsFoliage(mat, out float voxelDistance))
                {
                    prototype.voxelFoliage = true;
                    prototype.voxelDistance = Math.Max(prototype.voxelDistance, voxelDistance);
                }
            }
            if (foliage != prototype.voxelFoliage || hasWpo != prototype.hasWpo || distance != prototype.voxelDistance || displacementRadius != prototype.displacementRadius)
                foreach (var set in prototype.sets)
                    if (set.active)
                        WriteSet(set);
        }

        void ReleasePrototype(InstancePrototype prototype)
        {
            m_Prototypes.Remove(prototype.key);
            RemovePrototypeMaterialUsers(prototype);
            prototype.waiting = null;
            if (prototype.Ready)
            {
                foreach (int slot in prototype.materialSlots)
                    m_Materials.ReleaseSlot(slot);
                m_MaterialRanges.Free(prototype.materialOffset, prototype.materialSlots.Length);
                prototype.materialSlots = null;
                prototype.materialOffset = -1;
            }
            prototype.assemblyType?.owners.Remove(prototype);
            ReleaseAssembly(prototype.assemblyType);
            prototype.assemblyType = null;
            if (m_MeshUsers.TryGetValue(prototype.meshId, out int users))
            {
                if (users > 1)
                    m_MeshUsers[prototype.meshId] = users - 1;
                else
                    m_MeshUsers.Remove(prototype.meshId);
            }
            m_Geometry.Release(prototype.geometry);
            prototype.geometry = null;
        }

        // Removes every set of the prototypes matching predicate, so they are created again from
        // their source: renderers right away, affected batches on their next update.
        void RebuildPrototypes(Predicate<InstancePrototype> predicate)
        {
            var renderers = new List<MeshRenderer>();
            var sets = new List<InstanceSet>();
            bool batches = false;
            foreach (var prototype in m_Prototypes.Values)
                if (predicate(prototype))
                    sets.AddRange(prototype.sets);
            foreach (var set in sets)
            {
                if (set.IsBatch)
                {
                    batches = true;
                    InvalidateBatchSource(set.prototype.meshId);
                }
                else
                    renderers.Add(set.renderer);
                RemoveSet(set);
            }
            if (batches)
            {
                InvalidateFieldTopology();
                RayTracingVersion++;
            }
            foreach (var renderer in renderers)
                Evaluate(renderer, true);
        }

        void OnResourceFailed(GeometryRegistry.Resource resource)
        {
            foreach (var prototype in m_Prototypes.Values)
                if (prototype.geometry == resource)
                    foreach (var set in prototype.sets)
                        SetHidden(set, false);
        }

        void OnResourceReady(GeometryRegistry.Resource resource)
        {
            foreach (var prototype in m_Prototypes.Values)
                if (prototype.geometry == resource && !prototype.Ready)
                    ActivatePrototype(prototype);
            foreach (var type in m_TypesById)
                if (type != null && !type.ready)
                    TryCompleteAssembly(type);
        }

        // ---------------------------------------------------------------------------------------
        // Sets

        void AttachSet(InstanceSet set, InstancePrototype prototype)
        {
            set.prototype = prototype;
            prototype.sets.Add(set);
            m_PendingInstances += set.Count;
            if (prototype.Ready)
            {
                ActivateSet(set);
                return;
            }
            if (!prototype.geometry.IsFailed)
            {
                (prototype.waiting ??= new Queue<InstanceSet>()).Enqueue(set);
                if (!set.IsBatch)
                    SetHidden(set, true);
            }
        }

        void ActivateSet(InstanceSet set)
        {
            int count = set.Count;
            set.gpuStart = m_GpuRanges.Allocate(count);
            if (m_Data.Length < m_GpuRanges.Capacity)
                m_Data.Resize(m_GpuRanges.Capacity, NativeArrayOptions.ClearMemory);
            if (set.IsBatch)
                m_BatchOwners.Add(set.gpuStart, set);
            else
                m_SingleOwners.Add(set.gpuStart, set.owner);
            set.active = true;
            m_PendingInstances -= count;
            ActiveCount += count;
            if (set.IsBatch)
                DistanceFieldVersion++;
            else if (m_DistanceFieldRenderers.ContainsKey(set.id))
                m_FieldChanges.Add(set.id);
            WriteSet(set);
            SetHidden(set, true);
        }

        InstanceWriteParams WriteParams(InstanceSet set)
        {
            InstancePrototype prototype = set.prototype;
            GeometryFileHeader h = prototype.geometry.header;
            bool assembly = prototype.assemblyType != null;
            bool voxels = prototype.voxelFoliage && h.voxelLevelCount > 0 && m_Asset.foliage.voxelFoliage;
            var p = new InstanceWriteParams
            {
                boundsCenter = h.center,
                boundsRadius = h.radius,
                displacementRadius = prototype.displacementRadius,
                meshIndex = (uint)prototype.geometry.meshIndex,
                materialOffset = (uint)prototype.materialOffset,
                flags = GpuFlags.InstanceEnabled | GpuFlags.InstanceResident
                    | (assembly ? GpuFlags.InstanceAssembly : 0u)
                    | (set.castShadows ? GpuFlags.InstanceShadows : 0u)
                    | (set.shadowsOnly ? GpuFlags.InstanceShadowsOnly : 0u)
                    | (voxels ? GpuFlags.InstanceVoxels : 0u)
                    | (prototype.voxelFoliage ? GpuFlags.InstanceFoliage : 0u)
                    | (prototype.hasWpo ? GpuFlags.InstanceWpo : 0u)
                    | (prototype.impostor ? GpuFlags.InstanceImpostor : 0u)
                    | (set.isStatic ? GpuFlags.InstanceStatic : 0u)
                    | ((uint)(set.layer & 31) << GpuFlags.InstanceLayerShift),
                voxelDistance = voxels ? prototype.voxelDistance : 0f,
                assembly = assembly
            };
            if (assembly)
            {
                Bounds bounds = prototype.assembly.bounds;
                p.assemblyCenter = bounds.center;
                p.assemblyExtent = bounds.extents.magnitude + prototype.assemblyType.displacementRadius;
                p.assemblySwitchError = prototype.assembly.switchError;
                p.assemblyType = (uint)prototype.assemblyType.index;
            }
            return p;
        }

        // Writes the GPU data of every instance of set. previous is the placement of the last
        // frame for a single moving instance; batches carry no motion.
        void WriteSet(InstanceSet set, Matrix4x4? previous = null)
        {
            InvalidateShadows(set);
            CaptureRendererState(set);
            InstanceWriteParams p = WriteParams(set);
            if (set.Count == 1)
            {
                Matrix4x4 m = set.IsBatch ? set.matrices[0] : set.placement;
                m_Data[set.gpuStart] = InstanceWriter.Build(m, previous ?? m, p);
            }
            else
                InstanceWriter.Write(set.matrices, m_Data.AsArray().GetSubArray(set.gpuStart, set.Count), p);
            set.boundsWritten = true;
            set.shadowChunks = null;
            InvalidateShadows(set);
            m_DirtyInstances.Add(set.gpuStart, set.Count);
        }

        void RemoveSet(InstanceSet set)
        {
            if (set.IsBatch)
                m_Batches.Remove(set);
            else
                m_Renderers.Remove(set.id);
            if (set.queuedMove)
            {
                m_Moved.Remove(set);
                set.queuedMove = false;
            }
            SetHidden(set, false);
            if (set.active)
            {
                InvalidateShadows(set);
                if (set.IsBatch)
                    m_BatchOwners.Remove(set.gpuStart);
                else
                    m_SingleOwners.Remove(set.gpuStart);
                for (int i = 0; i < set.Count; i++)
                    m_Data[set.gpuStart + i] = default;
                m_DirtyInstances.Add(set.gpuStart, set.Count);
                m_GpuRanges.Free(set.gpuStart, set.Count);
                set.active = false;
                set.gpuStart = -1;
                if (set.IsBatch)
                    InvalidateFieldTopology();
                else if (m_DistanceFieldRenderers.ContainsKey(set.id))
                    m_FieldChanges.Add(set.id);
                ActiveCount -= set.Count;
            }
            else if (set.prototype != null)
                m_PendingInstances -= set.Count;
            InstancePrototype prototype = set.prototype;
            set.prototype = null;
            if (prototype != null && prototype.sets.Remove(set) && prototype.sets.Count == 0)
                ReleasePrototype(prototype);
            set.Dispose();
        }

        // ---------------------------------------------------------------------------------------
        // Batches

        // Adds instances of mesh at matrices; the caller keeps ownership of matrices. Returns null
        // when the mesh cannot render as clusters (missing geometry or incompatible materials).
        internal InstanceSet AddBatch(GameObject owner, Mesh mesh, Material[] materials, NativeArray<Matrix4x4> matrices, bool castShadows, GRRPAssembly assembly = null)
        {
            if (owner == null || mesh == null || materials == null || materials.Length == 0 || matrices.Length == 0)
                return null;
            foreach (var material in materials)
                if (!MaterialRegistry.IsCompatible(material))
                    return null;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null || !catalog.TryGetDistanceField(mesh, out _))
                DistanceFieldMissing?.Invoke(mesh);
            if (catalog == null || !catalog.TryGet(mesh, out GeometryCatalog.Entry entry))
            {
                GeometryMissing?.Invoke(mesh, materials);
                return null;
            }
            var key = new PrototypeKey(mesh, materials, AssemblyKey(assembly));
            var set = new InstanceSet
            {
                owner = owner,
                castShadows = castShadows,
                isStatic = owner.isStatic,
                layer = owner.layer,
                matrices = SpatialOrder.Sort(matrices, Allocator.Persistent)
            };
            m_Batches.Add(set);
            DistanceFieldVersion++;
            RayTracingVersion++;
            AttachSet(set, AcquirePrototype(key, mesh, materials, assembly, catalog, entry));
            return set;
        }

        internal void RemoveBatch(InstanceSet set)
        {
            if (set == null || !m_Batches.Contains(set))
                return;
            InvalidateFieldTopology();
            RayTracingVersion++;
            RemoveSet(set);
        }

        // ---------------------------------------------------------------------------------------
        // Frame update

        public void Update(int frame)
        {
            m_Frame = frame;
            if (m_VoxelFoliage != m_Asset.foliage.voxelFoliage)
            {
                m_VoxelFoliage = m_Asset.foliage.voxelFoliage;
                foreach (var prototype in m_Prototypes.Values)
                    foreach (var set in prototype.sets)
                        if (set.active)
                            WriteSet(set);
            }

            m_ChangedRenderers.Clear();
            m_Destroyed.Clear();
            if (m_Tracker.CollectRendererChanges(m_ChangedRenderers, m_Destroyed, m_FullScanPending))
                RequestFullScan();
            foreach (var id in m_Destroyed)
            {
                RemoveDistanceField(id);
                if (m_Renderers.TryGetValue(id, out InstanceSet set))
                    RemoveSet(set);
            }

            m_ChangedRendererIds.Clear();
            foreach (var renderer in m_ChangedRenderers)
            {
                if (renderer == null)
                    continue;
                EntityId id = renderer.GetInstanceID();
                if (!m_ChangedRendererIds.Add(id))
                    continue;
                if (m_Renderers.ContainsKey(id) || m_DistanceFieldRenderers.ContainsKey(id))
                    Evaluate(renderer);
                else if (!m_FullScanPending)
                    QueueRenderer(renderer);
            }

            if (m_FullScanPending)
            {
                m_FullScanPending = false;
                var renderers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var renderer in renderers)
                    QueueRenderer(renderer);
            }
            RegisterPendingRenderers();
            ReevaluateMeshes();

            m_ChangedMaterials.Clear();
            m_ChangedMeshes.Clear();
            m_DestroyedMeshes.Clear();
            m_Tracker.CollectAssetChanges(m_ChangedMaterials, m_ChangedMeshes, m_DestroyedMeshes);
            m_ChangedMaterials.AddRange(m_InspectorTessellationEdits);
            m_InspectorTessellationEdits.Clear();
            if (m_ChangedMaterials.Count > 0)
                OnMaterialsChanged();
            if (m_ChangedMeshes.Count > 0 || m_DestroyedMeshes.Count > 0)
                OnMeshesChanged();

            m_Transformed.Clear();
            m_Matrices.Clear();
            m_Tracker.CollectTransformChanges(m_Transformed, m_Matrices);
            for (int i = 0; i < m_Transformed.Count; i++)
            {
                EntityId id = m_Transformed[i];
                Matrix4x4 matrix = m_Matrices[i];
                if (m_DistanceFieldRenderers.TryGetValue(id, out var field) && field.localToWorld != matrix)
                {
                    field.localToWorld = matrix;
                    m_DistanceFieldRenderers[id] = field;
                    m_FieldMoves.Add(id);
                    m_FieldChanges.Add(id);
                }
                if (m_Renderers.TryGetValue(id, out InstanceSet set))
                    Move(set, matrix);
            }

            for (int i = m_Moved.Count - 1; i >= 0; i--)
            {
                InstanceSet set = m_Moved[i];
                if (set.movedFrame == frame)
                    continue;
                m_Moved.RemoveAt(i);
                set.queuedMove = false;
                if (set.active)
                    ClearMotion(set.gpuStart);
            }
        }

        void ClearMotion(int index)
        {
            GpuInstance data = m_Data[index];
            data.prevObjectToWorld0 = data.objectToWorld0;
            data.prevObjectToWorld1 = data.objectToWorld1;
            data.prevObjectToWorld2 = data.objectToWorld2;
            m_Data[index] = data;
            m_DirtyInstances.Add(index, 1);
        }

        // Reacts to edits of meshes that GRRP renders. Other meshes, such as procedural meshes of
        // UI, text or overlays rebuilt every frame, are ignored: reacting to them rebuilt the ray
        // tracing scene and every terrain tree and detail each frame.
        void OnMeshesChanged()
        {
            m_ChangedMeshes.RemoveAll(mesh => !UsesMesh(mesh));
            m_DestroyedMeshes.RemoveAll(mesh => !UsesMesh(mesh));
            if (m_ChangedMeshes.Count == 0 && m_DestroyedMeshes.Count == 0)
                return;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog != null)
            {
                bool invalidateFields = false;
                foreach (EntityId mesh in m_ChangedMeshes)
                    invalidateFields |= catalog.InvalidateDistanceFieldAlias(mesh);
                foreach (EntityId mesh in m_DestroyedMeshes)
                    invalidateFields |= catalog.InvalidateDistanceFieldAlias(mesh);
                if (invalidateFields)
                    InvalidateFieldTopology();
                RayTracingVersion++;
            }
            RebuildPrototypes(prototype => prototype.mesh == null || m_ChangedMeshes.Contains(prototype.meshId) || m_DestroyedMeshes.Contains(prototype.meshId));
        }

        public void ReevaluateMesh(Mesh mesh)
        {
            if (mesh != null)
                m_MeshesToReevaluate.Add(mesh);
        }

        void ReevaluateMeshes()
        {
            if (m_MeshesToReevaluate.Count == 0)
                return;
            m_RenderersToReevaluate.Clear();
            foreach (var pair in m_DistanceFieldRenderers)
                if (m_MeshesToReevaluate.Contains(pair.Value.mesh) && !m_Renderers.ContainsKey(pair.Key))
                    m_RenderersToReevaluate.Add(pair.Key);
            RebuildPrototypes(prototype => m_MeshesToReevaluate.Contains(prototype.mesh));
            foreach (Mesh mesh in m_MeshesToReevaluate)
                if (mesh != null)
                    InvalidateBatchSource(mesh.GetInstanceID());
            m_MeshesToReevaluate.Clear();
            foreach (EntityId id in m_RenderersToReevaluate)
                if (Resources.EntityIdToObject(id) is MeshRenderer renderer && renderer != null)
                    QueueRenderer(renderer);
            foreach (var type in m_TypesById)
                if (type != null && !type.ready)
                    TryCompleteAssembly(type);
        }

        void QueueRenderer(MeshRenderer renderer)
        {
            if (renderer != null && m_PendingRendererSet.Add(renderer))
                m_PendingRenderers.Enqueue(renderer);
        }

        void RegisterPendingRenderers()
        {
            if (m_PendingRenderers.Count == 0 && m_ReadyPrototypes.Count == 0)
                return;
            long deadline = System.Diagnostics.Stopwatch.GetTimestamp() +
                (long)(System.Diagnostics.Stopwatch.Frequency * (m_Asset.geometry.RegistrationMilliseconds / 1000.0));
            int budget = m_Asset.geometry.RegistrationCount;
            int operations = 0;
            while (budget > 0 && (m_ReadyPrototypes.Count > 0 || m_PendingRenderers.Count > 0))
            {
                if (operations > 0 && (operations & 31) == 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                    break;
                operations++;
                if (m_ReadyPrototypes.Count > 0)
                {
                    InstancePrototype prototype = m_ReadyPrototypes.Peek();
                    if (prototype.waiting == null || prototype.waiting.Count == 0)
                    {
                        prototype.waiting = null;
                        m_ReadyPrototypes.Dequeue();
                        continue;
                    }
                    InstanceSet set = prototype.waiting.Dequeue();
                    if (set.prototype == prototype && set.owner != null)
                    {
                        ActivateSet(set);
                        budget -= set.Count;
                    }
                }
                else
                {
                    MeshRenderer renderer = m_PendingRenderers.Dequeue();
                    m_PendingRendererSet.Remove(renderer);
                    if (renderer != null)
                        Evaluate(renderer);
                    budget--;
                }
            }
        }

        // ---------------------------------------------------------------------------------------
        // Renderers

        static int RendererLod(MeshRenderer renderer, out LODGroup group)
        {
            group = renderer.GetComponentInParent<LODGroup>();
            if (group == null)
                return -1;
            LOD[] lods = group.GetLODs();
            for (int i = 0; i < lods.Length; i++)
                if (Array.IndexOf(lods[i].renderers, renderer) >= 0)
                    return i;
            group = null;
            return -1;
        }

        bool TryGetRendererMesh(MeshRenderer renderer, out Mesh mesh)
        {
            mesh = null;
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return false;
#if UNITY_EDITOR
            if (UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(renderer.gameObject.scene))
                return false;
#endif
            if (!renderer.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null)
                return false;
            if (renderer.isPartOfStaticBatch)
            {
                if (!s_StaticBatchLogged)
                {
                    Debug.LogWarning("GRRP: static batching replaced the meshes of static objects (first: " + renderer.name +
                        "), so they lose clusters and distance fields. Disable Static Batching in Player Settings.", renderer);
                    s_StaticBatchLogged = true;
                }
                return false;
            }
            mesh = filter.sharedMesh;
            renderer.GetSharedMaterials(m_SharedMaterials);
            return m_SharedMaterials.Count > 0;
        }

        static Material DistanceFieldMaterial(IReadOnlyList<Material> materials)
        {
            foreach (var material in materials)
                if (material != null && material.renderQueue <= (int)RenderQueue.GeometryLast)
                    return material;
            return null;
        }

        void RemoveDistanceField(EntityId id)
        {
            if (m_DistanceFieldRenderers.Remove(id, out var field))
            {
                UnindexFieldMaterials(id, field.materials);
                InvalidateFieldTopology();
                RayTracingVersion++;
            }
        }

        void TrackDistanceField(EntityId id, MeshRenderer renderer, Mesh mesh, bool visible, LODGroup group, int lod, Material[] shared = null)
        {
            Material material = visible ? DistanceFieldMaterial(m_SharedMaterials) : null;
            if (material == null)
            {
                RemoveDistanceField(id);
                return;
            }

            Matrix4x4 matrix = renderer.localToWorldMatrix;
            int layer = renderer.gameObject.layer;
            bool castShadows = renderer.shadowCastingMode != ShadowCastingMode.Off;
            bool tracked = m_DistanceFieldRenderers.TryGetValue(id, out var previous);
            bool topology = !tracked || previous.mesh != mesh || previous.layer != layer || previous.lodGroup != group ||
                previous.lod != lod || previous.groupEnabled != (group != null && group.enabled);
            bool binding = !tracked || previous.material != material || !SameMaterials(previous.materials, m_SharedMaterials);
            bool moved = tracked && previous.localToWorld != matrix;
            if (!topology && !binding && !moved && previous.castShadows == castShadows)
                return;

            Material[] materials = previous.materials;
            if (binding)
            {
                if (tracked)
                    UnindexFieldMaterials(id, materials);
                materials = shared ?? m_SharedMaterials.ToArray();
                IndexFieldMaterials(id, materials);
            }
            m_DistanceFieldRenderers[id] = new DistanceFieldRenderer
            {
                mesh = mesh, material = material, materials = materials, localToWorld = matrix,
                layer = layer, lodGroup = group, lod = lod, groupEnabled = group != null && group.enabled, castShadows = castShadows
            };
            if (topology && tracked)
                InvalidateFieldTopology();
            else if (topology)
                DistanceFieldVersion++;
            else if (moved || binding)
                m_FieldChanges.Add(id);

            if (moved)
                m_FieldMoves.Add(id);
            if (topology || binding || previous.castShadows != castShadows)
                RayTracingVersion++;
            if (topology)
            {
                GeometryCatalog catalog = GeometryCatalog.Instance;
                if (catalog == null || !catalog.TryGetDistanceField(mesh, out _))
                    DistanceFieldMissing?.Invoke(mesh);
            }
        }

        void Evaluate(MeshRenderer renderer, bool force = false)
        {
            if (renderer == null)
                return;
            EntityId id = renderer.GetInstanceID();
            m_Renderers.TryGetValue(id, out InstanceSet existing);

            bool visible = TryGetRendererMesh(renderer, out Mesh mesh);
            LODGroup group = null;
            int lod = visible ? RendererLod(renderer, out group) : -1;
            bool eligible = visible && lod <= 0;
            if (eligible)
                foreach (var material in m_SharedMaterials)
                    if (!MaterialRegistry.IsCompatible(material) || WorldPositionOffsetSystem.HasProvider(material))
                    {
                        eligible = false;
                        break;
                    }
            GeometryCatalog catalog = GeometryCatalog.Instance;
            GeometryCatalog.Entry entry = default;
            bool cooked = eligible && catalog != null && catalog.TryGet(mesh, out entry);

            if (!cooked)
            {
                // Non-cluster renderers may still contribute a mesh distance field.
                TrackDistanceField(id, renderer, mesh, visible, group, lod);
                if (eligible)
                    GeometryMissing?.Invoke(mesh, m_DistanceFieldRenderers.TryGetValue(id, out var field)
                        ? field.materials : m_SharedMaterials.ToArray());
                if (existing != null)
                    RemoveSet(existing);
                return;
            }

            renderer.TryGetComponent(out GRRPAssembly assembly);
            var key = new PrototypeKey(mesh, m_SharedMaterials, AssemblyKey(assembly));
            if (existing != null && !force && existing.prototype != null && existing.prototype.key.Equals(key))
            {
                TrackDistanceField(id, renderer, mesh, visible, group, lod, existing.prototype.materials);
                if (existing.prototype.assemblyType != null)
                    TryCompleteAssembly(existing.prototype.assemblyType);
                UpdateProperties(existing);
                return;
            }

            InstancePrototype target = AcquirePrototype(key, mesh, m_SharedMaterials, assembly, catalog, entry);
            TrackDistanceField(id, renderer, mesh, visible, group, lod, target.materials);
            if (existing != null)
            {
                if (ReferenceEquals(existing.prototype, target))
                {
                    UpdateProperties(existing);
                    return;
                }
                if (existing.active && target.Ready)
                {
                    InstancePrototype old = existing.prototype;
                    old.sets.Remove(existing);
                    existing.prototype = target;
                    target.sets.Add(existing);
                    existing.placement = renderer.localToWorldMatrix;
                    WriteSet(existing);
                    if (old.sets.Count == 0)
                        ReleasePrototype(old);
                    return;
                }
                RemoveSet(existing);
            }

            var set = new InstanceSet
            {
                renderer = renderer,
                owner = renderer.gameObject,
                id = id, placement = renderer.localToWorldMatrix
            };
            CaptureRendererState(set);
            m_Renderers.Add(id, set);
            AttachSet(set, target);
        }

        internal void CollectDistanceFields(MeshDistanceField fields)
        {
            foreach (var pair in m_DistanceFieldRenderers)
            {
                DistanceFieldRenderer entry = pair.Value;
                LODGroup group = entry.lodGroup != null && entry.lodGroup.enabled ? entry.lodGroup : null;
                int owner = m_Renderers.TryGetValue(pair.Key, out InstanceSet set) && set.active ? set.gpuStart : -1;
                fields.Add(pair.Key, entry.mesh, entry.material, entry.materials, entry.localToWorld, entry.layer, owner, group, entry.lod);
            }
            foreach (var set in m_Batches)
            {
                Material material = DistanceFieldMaterial(set.prototype.materials);
                fields.AddBatch(set, material);
            }
        }

        static bool SameMaterials(Material[] a, List<Material> b)
        {
            if (a == null || a.Length != b.Count)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        static void CaptureRendererState(InstanceSet set)
        {
            MeshRenderer renderer = set.renderer;
            if (renderer == null)
                return;
            set.castShadows = renderer.shadowCastingMode != ShadowCastingMode.Off;
            set.shadowsOnly = renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
            set.isStatic = renderer.gameObject.isStatic;
            set.layer = renderer.gameObject.layer;
        }

        void UpdateProperties(InstanceSet set)
        {
            if (!set.active)
                return;
            Matrix4x4 matrix = set.renderer.localToWorldMatrix;
            if (set.placement != matrix)
                Move(set, matrix);
            else if (set.layer != set.renderer.gameObject.layer || set.isStatic != set.renderer.gameObject.isStatic ||
                set.castShadows != (set.renderer.shadowCastingMode != ShadowCastingMode.Off) ||
                set.shadowsOnly != (set.renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly))
                WriteSet(set);
        }

        void Move(InstanceSet set, Matrix4x4 matrix)
        {
            Matrix4x4 previous = set.placement;
            if (previous == matrix)
                return;
            set.placement = matrix;
            if (!set.active)
                return;
            set.movedFrame = m_Frame;
            if (!set.queuedMove)
            {
                set.queuedMove = true;
                m_Moved.Add(set);
            }
            WriteSet(set, previous);
        }

        // Hides the Unity renderer of a single instance, and its lower LODs, while GRRP draws it.
        void SetHidden(InstanceSet set, bool hidden)
        {
            if (set.IsBatch || set.hidden == hidden)
                return;
            set.hidden = hidden;
            if (set.renderer != null)
                set.renderer.forceRenderingOff = hidden;

            if (hidden)
            {
                LODGroup group = set.renderer != null ? set.renderer.GetComponentInParent<LODGroup>() : null;
                if (group == null)
                    return;
                LOD[] lods = group.GetLODs();
                if (lods.Length == 0 || Array.IndexOf(lods[0].renderers, set.renderer) < 0)
                    return;
                set.hiddenLods = new List<Renderer>();
                for (int i = 1; i < lods.Length; i++)
                {
                    foreach (var r in lods[i].renderers)
                    {
                        if (r != null && !r.forceRenderingOff)
                        {
                            r.forceRenderingOff = true;
                            set.hiddenLods.Add(r);
                        }
                    }
                }
            }
            else if (set.hiddenLods != null)
            {
                foreach (var r in set.hiddenLods)
                    if (r != null)
                        r.forceRenderingOff = false;
                set.hiddenLods = null;
            }
        }

        bool UsesMesh(EntityId mesh)
        {
            if (m_MeshUsers.ContainsKey(mesh))
                return true;
            if (m_DistanceFieldMeshesVersion != DistanceFieldVersion)
            {
                m_DistanceFieldMeshesVersion = DistanceFieldVersion;
                m_DistanceFieldMeshes.Clear();
                foreach (var field in m_DistanceFieldRenderers.Values)
                    if (field.mesh != null)
                        m_DistanceFieldMeshes.Add(field.mesh.GetInstanceID());
            }
            return m_DistanceFieldMeshes.Contains(mesh);
        }

        // ---------------------------------------------------------------------------------------
        // Dynamic instances (skinned meshes)

        internal int AllocateDynamicInstance(GameObject owner, Material[] materials, int submeshCount,
            out int materialOffset, out int[] materialSlots)
        {
            int gpuIndex = m_GpuRanges.Allocate(1);
            if (m_Data.Length < m_GpuRanges.Capacity)
                m_Data.Resize(m_GpuRanges.Capacity, NativeArrayOptions.ClearMemory);
            m_SingleOwners[gpuIndex] = owner;

            materialOffset = m_MaterialRanges.Allocate(submeshCount);
            if (m_MaterialData.Length < m_MaterialRanges.Capacity)
                m_MaterialData.Resize(m_MaterialRanges.Capacity, NativeArrayOptions.ClearMemory);
            materialSlots = new int[submeshCount];
            for (int i = 0; i < submeshCount; i++)
            {
                Material mat = i < materials.Length ? materials[i] : materials[materials.Length - 1];
                int slot = m_Materials.Acquire(mat);
                materialSlots[i] = slot;
                m_MaterialData[materialOffset + i] = (uint)slot;
            }
            m_DirtyMaterials.Add(materialOffset, submeshCount);
            ActiveCount++;
            return gpuIndex;
        }

        internal void UpdateDynamicInstance(int gpuIndex, in GpuInstance data, bool invalidateShadows)
        {
            if (gpuIndex < 0 || gpuIndex >= m_Data.Length)
                return;
            if (invalidateShadows)
                InvalidateShadows(m_Data[gpuIndex]);
            m_Data[gpuIndex] = data;
            if (invalidateShadows)
                InvalidateShadows(data);
            m_DirtyInstances.Add(gpuIndex, 1);
        }

        internal void FreeDynamicInstance(int gpuIndex, int materialOffset, int[] materialSlots)
        {
            if (gpuIndex >= 0 && gpuIndex < m_Data.Length)
            {
                InvalidateShadows(m_Data[gpuIndex]);
                m_Data[gpuIndex] = default;
                m_DirtyInstances.Add(gpuIndex, 1);
                m_SingleOwners.Remove(gpuIndex);
                m_GpuRanges.Free(gpuIndex, 1);
                ActiveCount--;
            }
            if (materialSlots != null && materialOffset >= 0)
            {
                for (int i = 0; i < materialSlots.Length; i++)
                    m_Materials.ReleaseSlot(materialSlots[i]);
                m_MaterialRanges.Free(materialOffset, materialSlots.Length);
            }
        }

        // ---------------------------------------------------------------------------------------
        // Upload

        public void Upload(CommandBuffer cmd)
        {
            if (m_Gpu.EnsureCapacity(m_GpuRanges.Capacity + TransientCapacity))
            {
                m_DirtyInstances.Clear();
                m_DirtyInstances.Add(0, m_Data.Length);
            }
            int chunks = ChunkCount;
            if (m_Chunks.Length < chunks)
            {
                m_DirtyChunks.Add(m_Chunks.Length, chunks - m_Chunks.Length);
                m_Chunks.Resize(chunks, NativeArrayOptions.ClearMemory);
            }
            bool chunkBufferGrew = m_GpuChunks.EnsureCapacity(Math.Max(1, chunks));
            var instances = m_Data.AsArray();
            m_DirtyInstances.Merge();
            for (int i = 0; i < m_DirtyInstances.Count; i++)
            {
                var (start, end) = m_DirtyInstances[i];
                end = Math.Min(end, instances.Length);
                if (end <= start)
                    continue;
                cmd.SetBufferData(m_Gpu.Buffer, instances, start, start, end - start);
                int first = start / InstanceWriter.ChunkSize;
                int last = Math.Min(chunks, (end + InstanceWriter.ChunkSize - 1) / InstanceWriter.ChunkSize);
                m_DirtyChunks.Add(first, last - first);
            }
            m_DirtyInstances.Clear();
            m_DirtyChunks.Merge();
            var bounds = m_Chunks.AsArray();
            for (int i = 0; i < m_DirtyChunks.Count; i++)
            {
                var (start, end) = m_DirtyChunks[i];
                InstanceWriter.WriteChunks(instances, bounds, start, end - start);
                if (!chunkBufferGrew)
                    cmd.SetBufferData(m_GpuChunks.Buffer, bounds, start, start, end - start);
            }
            m_DirtyChunks.Clear();
            if (chunkBufferGrew && chunks > 0)
                cmd.SetBufferData(m_GpuChunks.Buffer, bounds, 0, 0, chunks);

            UploadList(cmd, m_TypeBuffer, m_TypeData, ref m_DirtyTypes);
            UploadList(cmd, m_PlacementBuffer, m_PlacementData, ref m_DirtyPlacements);
            UploadList(cmd, m_PartBuffer, m_PartData, ref m_DirtyParts);

            if (m_GpuMaterials.EnsureCapacity(Math.Max(1, m_MaterialData.Length)))
                m_DirtyMaterials = new int2Range { min = 0, max = m_MaterialData.Length };
            if (!m_DirtyMaterials.IsEmpty)
            {
                int start = Math.Max(0, m_DirtyMaterials.min);
                int end = Math.Min(m_MaterialData.Length, m_DirtyMaterials.max);
                if (end > start)
                    cmd.SetBufferData(m_GpuMaterials.Buffer, m_MaterialData.AsArray(), start, start, end - start);
                m_DirtyMaterials = default;
            }
        }

        static void UploadList<T>(CommandBuffer cmd, GpuBuffer buffer, NativeList<T> data, ref int2Range dirty) where T : unmanaged
        {
            if (buffer.EnsureCapacity(Math.Max(1, data.Length)))
                dirty = new int2Range { min = 0, max = data.Length };
            if (dirty.IsEmpty)
                return;
            int start = Math.Max(0, dirty.min);
            int end = Math.Min(data.Length, dirty.max);
            if (end > start)
                cmd.SetBufferData(buffer.Buffer, data.AsArray(), start, start, end - start);
            dirty = default;
        }

        public void Dispose()
        {
            IsDisposed = true;
            m_Geometry.ResourceReady -= OnResourceReady;
            m_Geometry.ResourceFailed -= OnResourceFailed;
            m_Geometry.PageResidencyChanged -= OnPageResidencyChanged;
            m_PendingRenderers.Clear();
            m_PendingRendererSet.Clear();
            m_ReadyPrototypes.Clear();
            m_MeshesToReevaluate.Clear();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            m_DistanceFieldRenderers.Clear();
            foreach (var set in new List<InstanceSet>(m_Renderers.Values))
                RemoveSet(set);
            foreach (var set in new List<InstanceSet>(m_Batches))
                RemoveSet(set);
            m_Tracker.Dispose();
            m_Gpu.Dispose();
            m_GpuMaterials.Dispose();
            m_GpuChunks.Dispose();
            m_Chunks.Dispose();
            m_Data.Dispose();
            m_MaterialData.Dispose();
            m_TypeBuffer.Dispose();
            m_PlacementBuffer.Dispose();
            m_PartBuffer.Dispose();
            m_TypeData.Dispose();
            m_PlacementData.Dispose();
            m_PartData.Dispose();
        }
    }
}
