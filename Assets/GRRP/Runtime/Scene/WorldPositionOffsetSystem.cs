using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Public extensibility contract for Mesh-Shader World Position Offset (WPO) effects.
    // Implement this interface and register it with WorldPositionOffsetSystem.RegisterProvider
    // to animate any MeshRenderer material through GRRP's native Mesh Shader cluster pipeline.
    public interface IGRRPWPOProvider
    {
        bool SupportsMaterial(Material material);
        float GetMaxDisplacement(Material material);
        int GetPhaseVariantCount(Material material);
        int ComputePhaseIndex(Material material, Vector3 worldPosition);
        float GetPhaseValue(Material material, int phaseIndex, int phaseCount);
        ComputeShader ComputeShader { get; }
        int Kernel { get; }
        void BindParameters(CommandBuffer cmd, ComputeShader shader, Material material);
        uint[] GetBakedVertexData(Renderer renderer, Mesh mesh, out int version);
        bool WantsDynamicShadows(Renderer renderer);
    }

    // Generic World Position Offset (WPO) system for GRRP's native Mesh Shader pipeline.
    // Manages rest-pose cluster templates, phase-instanced ping-pong dynamic cluster pages,
    // VSM shadow invalidation, and exact per-vertex motion vectors with zero effect hardcoding.
    public sealed class WorldPositionOffsetSystem : IDisposable
    {
        const int kMaxClusterVertices = 64;
        const int kMaxClusterTriangles = 128;
        const int kClusterHeaderSize = 32;
        const int kClustersPerGroup = 32;
        const float kLeafNodeError = 1e10f;
        const int kSceneScanInterval = 30;

        // Global performance tuning knobs (can be adjusted at runtime).
        public static float MaxWpoDistance = 45f;
        public static float MediumWpoDistance = 20f;
        public static float MaxShadowInvalidationDistance = 12f;
        public static int ShadowInvalidationInterval = 6;

        [StructLayout(LayoutKind.Sequential)]
        struct WPORestVertex
        {
            public Vector3 position;
            public uint color;
            public Vector3 normal;
            public float uvX;
            public float uvY;
            public uint wpoData;
            public float pad0;
            public float pad1;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WPOClusterMeta
        {
            public uint dataOffset;
            public uint page;
            public uint vertexStart;
            public uint counts;
            public int uvBaseX;
            public int uvBaseY;
            public uint colorBase;
            public uint uvExpAndColorFlags;
        }

        readonly struct VariantKey : IEquatable<VariantKey>
        {
            public readonly Mesh mesh;
            public readonly Material wpoMaterial;
            public readonly IGRRPWPOProvider provider;
            public readonly int phaseIndex;

            public VariantKey(Mesh mesh, Material wpoMaterial, IGRRPWPOProvider provider, int phaseIndex)
            {
                this.mesh = mesh;
                this.wpoMaterial = wpoMaterial;
                this.provider = provider;
                this.phaseIndex = phaseIndex;
            }

            public bool Equals(VariantKey other) =>
                ReferenceEquals(mesh, other.mesh) && ReferenceEquals(wpoMaterial, other.wpoMaterial) &&
                ReferenceEquals(provider, other.provider) && phaseIndex == other.phaseIndex;

            public override bool Equals(object obj) => obj is VariantKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = mesh != null ? mesh.GetHashCode() : 0;
                    h = (h * 397) ^ (wpoMaterial != null ? wpoMaterial.GetHashCode() : 0);
                    h = (h * 397) ^ (provider != null ? provider.GetHashCode() : 0);
                    h = (h * 397) ^ phaseIndex;
                    return h;
                }
            }
        }

        static class IDs
        {
            public static readonly int RestVertices = Shader.PropertyToID("_GRRPWPORestVertices");
            public static readonly int ClusterMetas = Shader.PropertyToID("_GRRPWPOClusterMetas");
            public static readonly int ClusterVerts = Shader.PropertyToID("_GRRPWPOClusterVerts");
            public static readonly int PageTable = Shader.PropertyToID("_GRRPPageTable");
            public static readonly int PagePool = Shader.PropertyToID("_GRRPPagePool");
            public static readonly int Clusters = Shader.PropertyToID("_GRRPClusters");
            public static readonly int ClusterCount = Shader.PropertyToID("_ClusterCount");
            public static readonly int ClusterOffset = Shader.PropertyToID("_ClusterOffset");
            public static readonly int PageTableOffset = Shader.PropertyToID("_PageTableOffset");
            public static readonly int PageCount = Shader.PropertyToID("_PageCount");
            public static readonly int PositionExp = Shader.PropertyToID("_PositionExp");
            public static readonly int WriteBothSlots = Shader.PropertyToID("_WriteBothSlots");
            public static readonly int BoundsMin = Shader.PropertyToID("_WPOBoundsMin");
            public static readonly int BoundsSize = Shader.PropertyToID("_WPOBoundsSize");
        }

        sealed class WPOMeshTemplate : IDisposable
        {
            public readonly Mesh mesh;
            public readonly int submeshCount;
            public readonly int clusterCount;
            public readonly int pageCount;
            public readonly Bounds restBounds;
            public readonly int basePositionExp;
            public readonly GpuNode[] nodes;
            public readonly GpuGroup[] groups;
            public readonly GpuCluster[] clusters;
            public readonly uint[][] pageWords;
            public readonly WPORestVertex[] restVertices;
            public readonly GraphicsBuffer restVertexBuffer;
            public readonly GraphicsBuffer clusterMetaBuffer;
            public readonly GraphicsBuffer clusterVertBuffer;
            public int bakedDataVersion;
            public int refCount;

            public WPOMeshTemplate(Mesh mesh, int submeshCount, int clusterCount, int pageCount,
                Bounds restBounds, int basePositionExp, GpuNode[] nodes, GpuGroup[] groups, GpuCluster[] clusters,
                uint[][] pageWords, WPORestVertex[] restVertices, GraphicsBuffer restVertexBuffer, GraphicsBuffer clusterMetaBuffer, GraphicsBuffer clusterVertBuffer)
            {
                this.restVertices = restVertices;
                this.mesh = mesh;
                this.submeshCount = submeshCount;
                this.clusterCount = clusterCount;
                this.pageCount = pageCount;
                this.restBounds = restBounds;
                this.basePositionExp = basePositionExp;
                this.nodes = nodes;
                this.groups = groups;
                this.clusters = clusters;
                this.pageWords = pageWords;
                this.restVertexBuffer = restVertexBuffer;
                this.clusterMetaBuffer = clusterMetaBuffer;
                this.clusterVertBuffer = clusterVertBuffer;
            }

            public void Dispose()
            {
                restVertexBuffer?.Release();
                clusterMetaBuffer?.Release();
                clusterVertBuffer?.Release();
            }
        }

        sealed class WPOVariant
        {
            public VariantKey key;
            public WPOMeshTemplate template;
            public GeometryRegistry.Resource resource;
            public int refCount;
            public int positionExp;
            public bool initialized;
            public bool activeThisFrame;
            public float minDistSq;
            public int phaseCount;
            public int staggerId;
            public float maxDisplacement;
            public Vector4 boundsMinAndTime;
            public Vector4 boundsSizeAndPhase;
        }

        sealed class WPOEntry
        {
            public MeshRenderer renderer;
            public Mesh mesh;
            public Material wpoMaterial;
            public WPOVariant variant;
            public int gpuInstance;
            public int materialOffset;
            public int[] materialSlots;
            public Material[] materials;
            public Matrix4x4 prevObjectToWorld;
            public uint lastFlags;
            public float lastWorldRadius;
            public uint lastMeshIndex;
            public int staggerId;
            public bool initialized;
            public int lastSeenFrame;
        }

        sealed class PendingReadback : IDisposable
        {
            public GraphicsBuffer[] vertexBuffers;
            public AsyncGPUReadbackRequest[] vertexRequests;
            public GraphicsBuffer indexBuffer;
            public AsyncGPUReadbackRequest indexRequest;
            public bool IsDone
            {
                get
                {
                    if (!indexRequest.done)
                        return false;
                    for (int i = 0; i < vertexRequests.Length; i++)
                        if (!vertexRequests[i].done)
                            return false;
                    return true;
                }
            }
            public bool HasError
            {
                get
                {
                    if (indexRequest.hasError)
                        return true;
                    for (int i = 0; i < vertexRequests.Length; i++)
                        if (vertexRequests[i].hasError)
                            return true;
                    return false;
                }
            }
            public void Dispose()
            {
                indexBuffer?.Release();
                if (vertexBuffers != null)
                    for (int i = 0; i < vertexBuffers.Length; i++)
                        vertexBuffers[i]?.Release();
            }
        }

        static readonly ProfilingSampler s_UpdateSampler = new ProfilingSampler("GRRP WPO Clusters");
        static readonly List<IGRRPWPOProvider> s_Providers = new List<IGRRPWPOProvider>();

        readonly GeometryRegistry m_Geometry;
        readonly SceneSystem m_Scene;
        readonly Dictionary<Mesh, WPOMeshTemplate> m_Templates = new Dictionary<Mesh, WPOMeshTemplate>();
        readonly Dictionary<Mesh, PendingReadback> m_PendingReadbacks = new Dictionary<Mesh, PendingReadback>();
        readonly HashSet<Mesh> m_FailedMeshes = new HashSet<Mesh>();
        readonly List<Mesh> m_CompletedReadbacks = new List<Mesh>();
        readonly Dictionary<VariantKey, WPOVariant> m_Variants = new Dictionary<VariantKey, WPOVariant>();
        readonly List<WPOVariant> m_ActiveVariants = new List<WPOVariant>();
        readonly Dictionary<int, WPOEntry> m_Entries = new Dictionary<int, WPOEntry>();
        readonly List<int> m_StaleKeys = new List<int>();
        readonly List<WPOEntry> m_ExistingEntries = new List<WPOEntry>(64);
        readonly List<Material> m_SharedMaterials = new List<Material>(8);
        int m_LastScanFrame = -1000;
        int m_LastSceneActiveCount = -1;
        int m_NextStaggerId;

        public static void RegisterProvider(IGRRPWPOProvider provider)
        {
            if (provider != null && !s_Providers.Contains(provider))
                s_Providers.Add(provider);
        }

        public static void UnregisterProvider(IGRRPWPOProvider provider)
        {
            if (provider != null)
                s_Providers.Remove(provider);
        }

        public static bool HasProvider(Material material)
        {
            if (material == null)
                return false;
            for (int i = 0; i < s_Providers.Count; i++)
                if (s_Providers[i].SupportsMaterial(material))
                    return true;
            return false;
        }

        static IGRRPWPOProvider FindProvider(Material material)
        {
            if (material == null)
                return null;
            for (int i = 0; i < s_Providers.Count; i++)
                if (s_Providers[i].SupportsMaterial(material))
                    return s_Providers[i];
            return null;
        }

        // Note: GRRP/WindLit now evaluates WPO natively inside MSCluster / MSClusterMasked
        // on cooked Nanite LOD clusters with zero dynamic page pool overhead.
        // WorldPositionOffsetSystem remains available for custom compute-based IGRRPWPOProvider effects.

        internal WorldPositionOffsetSystem(GeometryRegistry geometry, SceneSystem scene)
        {
            m_Geometry = geometry;
            m_Scene = scene;
        }

        static float CurrentTime()
        {
#if UNITY_EDITOR
            return Application.isPlaying ? Time.time : (float)UnityEditor.EditorApplication.timeSinceStartup;
#else
            return Time.time;
#endif
        }

        static bool TryFindWPOMaterial(List<Material> materials, out Material wpoMaterial, out IGRRPWPOProvider provider)
        {
            wpoMaterial = null;
            provider = null;
            if (materials.Count == 0)
                return false;
            for (int i = 0; i < materials.Count; i++)
            {
                Material m = materials[i];
                if (!MaterialRegistry.IsCompatible(m))
                    return false;
                if (provider == null)
                {
                    IGRRPWPOProvider p = FindProvider(m);
                    if (p != null)
                    {
                        wpoMaterial = m;
                        provider = p;
                    }
                }
            }
            return provider != null;
        }

        internal void Update(CommandBuffer cmd, int frame, Vector3 cameraPosition)
        {
            m_ActiveVariants.Clear();
            foreach (var v in m_Variants.Values)
            {
                v.activeThisFrame = false;
                v.minDistSq = float.MaxValue;
            }

            if (s_Providers.Count == 0)
                return;

            ProcessPendingReadbacks();

            float time = CurrentTime();
            bool doFullScan = (frame - m_LastScanFrame >= kSceneScanInterval)
                || m_LastSceneActiveCount != m_Scene.ActiveCount
                || m_PendingReadbacks.Count > 0;

            if (doFullScan)
            {
                m_LastScanFrame = frame;
                m_LastSceneActiveCount = m_Scene.ActiveCount;

                MeshRenderer[] renderers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(
                    FindObjectsInactive.Exclude, FindObjectsSortMode.None);

                for (int i = 0; i < renderers.Length; i++)
                    ProcessRenderer(renderers[i], frame, cameraPosition, cmd);
            }
            else
            {
                m_ExistingEntries.Clear();
                foreach (var entry in m_Entries.Values)
                    m_ExistingEntries.Add(entry);
                for (int i = 0; i < m_ExistingEntries.Count; i++)
                    ProcessRenderer(m_ExistingEntries[i].renderer, frame, cameraPosition, cmd);
            }

            m_StaleKeys.Clear();
            foreach (var pair in m_Entries)
            {
                if (pair.Value.lastSeenFrame != frame)
                    m_StaleKeys.Add(pair.Key);
            }
            for (int i = 0; i < m_StaleKeys.Count; i++)
            {
                int key = m_StaleKeys[i];
                RemoveEntry(m_Entries[key]);
                m_Entries.Remove(key);
            }

            // Finalize only variants that actually have an instance within MaxWpoDistance (or need first-frame init).
            float maxDistSq = MaxWpoDistance * MaxWpoDistance;
            float medDistSq = MediumWpoDistance * MediumWpoDistance;
            foreach (var v in m_Variants.Values)
            {
                if (!v.activeThisFrame)
                    continue;
                if (v.initialized)
                {
                    if (v.minDistSq > maxDistSq)
                        continue;
                    if (v.minDistSq > medDistSq && ((frame + v.staggerId) & 1) != 0)
                        continue;
                }
                FinalizeVariantDispatch(v, time);
            }
        }

        void ProcessRenderer(MeshRenderer mr, int frame, Vector3 cameraPosition, CommandBuffer cmd)
        {
            if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy)
                return;
            if (!mr.TryGetComponent(out MeshFilter mf) || mf.sharedMesh == null)
                return;

            m_SharedMaterials.Clear();
            mr.GetSharedMaterials(m_SharedMaterials);
            if (!TryFindWPOMaterial(m_SharedMaterials, out Material wpoMat, out IGRRPWPOProvider provider))
                return;
            if (provider.ComputeShader == null || provider.Kernel < 0)
                return;

            Mesh mesh = mf.sharedMesh;
            int id = mr.GetInstanceID();
            int phaseCount = Math.Max(1, provider.GetPhaseVariantCount(wpoMat));
            Vector3 worldPos = mr.transform.position;
            int phaseIndex = Mathf.Clamp(provider.ComputePhaseIndex(wpoMat, worldPos), 0, phaseCount - 1);

            if (m_Entries.TryGetValue(id, out WPOEntry entry))
            {
                if (!ReferenceEquals(entry.mesh, mesh) || !ReferenceEquals(entry.wpoMaterial, wpoMat) ||
                    !ReferenceEquals(entry.variant.key.provider, provider) ||
                    entry.variant.key.phaseIndex != phaseIndex || !MaterialsMatch(entry.materials, m_SharedMaterials))
                {
                    RemoveEntry(entry);
                    m_Entries.Remove(id);
                    entry = CreateEntry(mr, mesh, wpoMat, provider, phaseIndex, m_SharedMaterials, cmd);
                    if (entry == null)
                        return;
                    m_Entries[id] = entry;
                }
            }
            else
            {
                entry = CreateEntry(mr, mesh, wpoMat, provider, phaseIndex, m_SharedMaterials, cmd);
                if (entry == null)
                    return;
                m_Entries[id] = entry;
            }

            entry.lastSeenFrame = frame;
            WPOVariant variant = entry.variant;
            variant.activeThisFrame = true;
            variant.phaseCount = phaseCount;
            float distSq = (worldPos - cameraPosition).sqrMagnitude;
            if (distSq < variant.minDistSq)
                variant.minDistSq = distSq;

            SyncBakedVertexData(variant.template, provider, mr, mesh);
            UpdateEntry(entry, provider, frame, distSq);
        }

        void FinalizeVariantDispatch(WPOVariant variant, float time)
        {
            m_ActiveVariants.Add(variant);

            if (variant.initialized)
                m_Geometry.SwapDynamicPages(variant.resource);

            IGRRPWPOProvider provider = variant.key.provider;
            Material m = variant.key.wpoMaterial;
            float maxDisp = Mathf.Max(0f, provider.GetMaxDisplacement(m));
            float phase = provider.GetPhaseValue(m, variant.key.phaseIndex, Math.Max(1, variant.phaseCount));
            Bounds rest = variant.template.restBounds;

            variant.maxDisplacement = maxDisp;
            variant.boundsMinAndTime = new Vector4(rest.min.x, rest.min.y, rest.min.z, time);
            variant.boundsSizeAndPhase = new Vector4(
                Mathf.Max(rest.size.x, 0.01f),
                Mathf.Max(rest.size.y, 0.01f),
                Mathf.Max(rest.size.z, 0.01f),
                phase);

            float expandedRadius = Mathf.Max(rest.extents.magnitude + maxDisp * 1.35f, 0.05f);
            float maxExtent = Mathf.Max(rest.size.magnitude + maxDisp * 2.5f, 0.25f);
            variant.positionExp = Mathf.Max(variant.template.basePositionExp, Mathf.CeilToInt(Mathf.Log(maxExtent / 32768f, 2f)));
            m_Geometry.UpdateDynamicBounds(variant.resource, rest.center, expandedRadius);
        }

        static void SyncBakedVertexData(WPOMeshTemplate template, IGRRPWPOProvider provider, Renderer renderer, Mesh mesh)
        {
            if (template == null || template.restVertices == null || template.restVertexBuffer == null)
                return;
            uint[] baked = provider.GetBakedVertexData(renderer, mesh, out int version);
            if (template.bakedDataVersion == version)
                return;

            WPORestVertex[] verts = template.restVertices;
            bool valid = baked != null && baked.Length == verts.Length;
            for (int i = 0; i < verts.Length; i++)
                verts[i].wpoData = valid ? baked[i] : 0u;
            template.restVertexBuffer.SetData(verts);
            template.bakedDataVersion = version;
        }

        internal void Dispatch(CommandBuffer cmd)
        {
            if (m_ActiveVariants.Count == 0)
                return;

            using (new ProfilingScope(cmd, s_UpdateSampler))
            {
                for (int i = 0; i < m_ActiveVariants.Count; i++)
                {
                    WPOVariant variant = m_ActiveVariants[i];
                    IGRRPWPOProvider provider = variant.key.provider;
                    ComputeShader shader = provider.ComputeShader;
                    int kernel = provider.Kernel;
                    if (shader == null || kernel < 0)
                        continue;

                    WPOMeshTemplate template = variant.template;
                    GeometryRegistry.Resource resource = variant.resource;

                    cmd.SetComputeBufferParam(shader, kernel, IDs.PageTable, m_Geometry.PageTable);
                    cmd.SetComputeBufferParam(shader, kernel, IDs.PagePool, m_Geometry.PagePool);
                    cmd.SetComputeBufferParam(shader, kernel, IDs.Clusters, m_Geometry.Clusters);
                    cmd.SetComputeBufferParam(shader, kernel, IDs.RestVertices, template.restVertexBuffer);
                    cmd.SetComputeBufferParam(shader, kernel, IDs.ClusterMetas, template.clusterMetaBuffer);
                    cmd.SetComputeBufferParam(shader, kernel, IDs.ClusterVerts, template.clusterVertBuffer);
                    cmd.SetComputeIntParam(shader, IDs.ClusterCount, template.clusterCount);
                    cmd.SetComputeIntParam(shader, IDs.ClusterOffset, resource.clusterOffset);
                    cmd.SetComputeIntParam(shader, IDs.PageTableOffset, resource.pageTableOffset);
                    cmd.SetComputeIntParam(shader, IDs.PageCount, template.pageCount);
                    cmd.SetComputeIntParam(shader, IDs.PositionExp, variant.positionExp);
                    cmd.SetComputeIntParam(shader, IDs.WriteBothSlots, variant.initialized ? 0 : 1);
                    cmd.SetComputeVectorParam(shader, IDs.BoundsMin, variant.boundsMinAndTime);
                    cmd.SetComputeVectorParam(shader, IDs.BoundsSize, variant.boundsSizeAndPhase);
                    provider.BindParameters(cmd, shader, variant.key.wpoMaterial);
                    cmd.DispatchCompute(shader, kernel, template.clusterCount, 1, 1);

                    variant.initialized = true;
                }
            }
        }

        WPOVariant AcquireVariant(Mesh mesh, Material wpoMaterial, IGRRPWPOProvider provider, int phaseIndex, CommandBuffer cmd)
        {
            var key = new VariantKey(mesh, wpoMaterial, provider, phaseIndex);
            if (m_Variants.TryGetValue(key, out WPOVariant existing))
            {
                existing.refCount++;
                return existing;
            }

            WPOMeshTemplate template = GetOrCreateTemplate(mesh);
            if (template == null)
                return null;

            Bounds restBounds = template.restBounds;
            var initialMesh = new GpuMeshData
            {
                center = restBounds.center,
                radius = Mathf.Max(restBounds.extents.magnitude, 0.05f),
                aabbMin = restBounds.min,
                aabbMax = restBounds.max,
                rootCount = (uint)template.nodes.Length,
                pageCount = (uint)template.pageCount,
                rootPageCount = (uint)template.pageCount
            };

            GeometryRegistry.Resource resource = m_Geometry.CreateDynamicResource(
                mesh, in initialMesh, template.nodes, template.groups, template.clusters, template.pageWords, cmd);
            if (resource == null)
                return null;

            template.refCount++;
            var variant = new WPOVariant
            {
                key = key,
                template = template,
                resource = resource,
                refCount = 1,
                staggerId = m_NextStaggerId++,
                positionExp = template.basePositionExp,
                initialized = false
            };
            m_Variants.Add(key, variant);
            return variant;
        }

        void ReleaseVariant(WPOVariant variant)
        {
            if (variant == null || --variant.refCount > 0)
                return;
            m_Variants.Remove(variant.key);
            m_Geometry.ReleaseDynamicResource(variant.resource);
            if (variant.template != null && --variant.template.refCount <= 0)
            {
                m_Templates.Remove(variant.template.mesh);
                variant.template.Dispose();
            }
        }

        WPOEntry CreateEntry(MeshRenderer mr, Mesh mesh, Material wpoMat, IGRRPWPOProvider provider, int phaseIndex,
            List<Material> sharedMaterials, CommandBuffer cmd)
        {
            WPOVariant variant = AcquireVariant(mesh, wpoMat, provider, phaseIndex, cmd);
            if (variant == null)
                return null;

            int submeshCount = variant.template.submeshCount;
            var materials = new Material[submeshCount];
            for (int i = 0; i < submeshCount; i++)
                materials[i] = i < sharedMaterials.Count ? sharedMaterials[i] : sharedMaterials[sharedMaterials.Count - 1];

            int gpuInstance = m_Scene.AllocateDynamicInstance(mr.gameObject, materials, submeshCount,
                out int materialOffset, out int[] materialSlots);

            mr.forceRenderingOff = true;

            return new WPOEntry
            {
                renderer = mr,
                mesh = mesh,
                wpoMaterial = wpoMat,
                variant = variant,
                gpuInstance = gpuInstance,
                materialOffset = materialOffset,
                materialSlots = materialSlots,
                materials = materials,
                prevObjectToWorld = mr.transform.localToWorldMatrix,
                staggerId = m_NextStaggerId++,
                initialized = false
            };
        }

        void UpdateEntry(WPOEntry entry, IGRRPWPOProvider provider, int frame, float distSq)
        {
            MeshRenderer mr = entry.renderer;
            if (!mr.forceRenderingOff)
                mr.forceRenderingOff = true;

            Matrix4x4 objectToWorld = mr.transform.localToWorldMatrix;
            Matrix4x4 prevObjectToWorld = entry.initialized ? entry.prevObjectToWorld : objectToWorld;
            bool moved = !entry.initialized || objectToWorld != prevObjectToWorld;

            Bounds rest = entry.variant.template.restBounds;
            Vector3 lossy = mr.transform.lossyScale;
            float maxScale = Mathf.Max(Mathf.Abs(lossy.x), Mathf.Max(Mathf.Abs(lossy.y), Mathf.Abs(lossy.z)));
            float maxDisp = Mathf.Max(0f, provider.GetMaxDisplacement(entry.wpoMaterial));
            float worldRadius = Mathf.Max((rest.extents.magnitude + maxDisp * 1.35f) * Mathf.Max(maxScale, 1e-4f), 0.05f);

            ShadowCastingMode shadowMode = mr.shadowCastingMode;
            bool castShadows = shadowMode != ShadowCastingMode.Off;
            bool shadowsOnly = shadowMode == ShadowCastingMode.ShadowsOnly;
            uint layerBits = ((uint)mr.gameObject.layer & 0x1Fu) << 8;
            // InstanceSkinned enables ping-pong prevSlot motion vectors and dynamic GI reprojection.
            uint flags = GpuFlags.InstanceEnabled | GpuFlags.InstanceResident | GpuFlags.InstanceSkinned
                | (castShadows ? GpuFlags.InstanceShadows : 0u)
                | (shadowsOnly ? GpuFlags.InstanceShadowsOnly : 0u)
                | layerBits;

            uint meshIdx = (uint)entry.variant.resource.meshIndex;
            bool wantsDynShadow = castShadows && maxDisp > 1e-4f
                && provider.WantsDynamicShadows(mr)
                && distSq <= MaxShadowInvalidationDistance * MaxShadowInvalidationDistance
                && (ShadowInvalidationInterval <= 1 || ((frame + entry.staggerId) % ShadowInvalidationInterval) == 0);
            bool invalidateShadows = castShadows && (moved || wantsDynShadow);

            // Skip GPU instance buffer upload if nothing changed this frame.
            if (!moved && !invalidateShadows &&
                entry.lastFlags == flags &&
                entry.lastMeshIndex == meshIdx &&
                Mathf.Abs(entry.lastWorldRadius - worldRadius) < 1e-3f)
                return;

            Vector3 worldCenter = objectToWorld.MultiplyPoint3x4(rest.center);
            var data = new GpuInstance
            {
                objectToWorld0 = objectToWorld.GetRow(0),
                objectToWorld1 = objectToWorld.GetRow(1),
                objectToWorld2 = objectToWorld.GetRow(2),
                prevObjectToWorld0 = prevObjectToWorld.GetRow(0),
                prevObjectToWorld1 = prevObjectToWorld.GetRow(1),
                prevObjectToWorld2 = prevObjectToWorld.GetRow(2),
                meshIndex = meshIdx,
                materialOffset = (uint)entry.materialOffset,
                flags = flags,
                voxelDistance = 0f,
                boundsCenter = worldCenter,
                boundsRadius = worldRadius
            };

            m_Scene.UpdateDynamicInstance(entry.gpuInstance, in data, invalidateShadows);
            entry.prevObjectToWorld = objectToWorld;
            entry.lastFlags = flags;
            entry.lastWorldRadius = worldRadius;
            entry.lastMeshIndex = meshIdx;
            entry.initialized = true;
        }

        void RemoveEntry(WPOEntry entry)
        {
            if (entry.renderer != null)
                entry.renderer.forceRenderingOff = false;
            m_Scene.FreeDynamicInstance(entry.gpuInstance, entry.materialOffset, entry.materialSlots);
            ReleaseVariant(entry.variant);
        }

        static bool MaterialsMatch(Material[] current, List<Material> incoming)
        {
            if (current == null || incoming.Count == 0)
                return false;
            for (int i = 0; i < current.Length; i++)
            {
                Material expected = i < incoming.Count ? incoming[i] : incoming[incoming.Count - 1];
                if (!ReferenceEquals(current[i], expected))
                    return false;
            }
            return true;
        }

        // ---------------------------------------------------------------------------------------
        // Rest-pose cluster template builder (bit-exact with GRRP GeometryFetch / SkinnedMeshSystem)

        void ProcessPendingReadbacks()
        {
            if (m_PendingReadbacks.Count == 0)
                return;

            m_CompletedReadbacks.Clear();
            foreach (var pair in m_PendingReadbacks)
                if (pair.Key == null || pair.Value.IsDone)
                    m_CompletedReadbacks.Add(pair.Key);

            for (int i = 0; i < m_CompletedReadbacks.Count; i++)
            {
                Mesh mesh = m_CompletedReadbacks[i];
                PendingReadback pending = m_PendingReadbacks[mesh];
                m_PendingReadbacks.Remove(mesh);
                try
                {
                    if (mesh != null && !pending.HasError)
                    {
                        WPOMeshTemplate built = BuildTemplateFromGpuReadback(mesh, pending);
                        if (built != null)
                            m_Templates[mesh] = built;
                        else
                            m_FailedMeshes.Add(mesh);
                    }
                    else if (mesh != null)
                        m_FailedMeshes.Add(mesh);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"GRRP WorldPositionOffsetSystem: failed to read GPU buffers for '{mesh?.name}': {e.Message}");
                    if (mesh != null)
                        m_FailedMeshes.Add(mesh);
                }
                finally
                {
                    pending.Dispose();
                }
            }
        }

        WPOMeshTemplate GetOrCreateTemplate(Mesh mesh)
        {
            if (m_Templates.TryGetValue(mesh, out WPOMeshTemplate existing))
                return existing;
            if (m_FailedMeshes.Contains(mesh) || m_PendingReadbacks.ContainsKey(mesh))
                return null;

#if UNITY_EDITOR
            try
            {
                using (Mesh.MeshDataArray dataArray = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh))
                {
                    WPOMeshTemplate built = BuildTemplateFromMeshData(mesh, dataArray[0]);
                    if (built != null)
                    {
                        m_Templates[mesh] = built;
                        return built;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP WorldPositionOffsetSystem: failed to build clusters for '{mesh.name}': {e.Message}");
            }
            m_FailedMeshes.Add(mesh);
            return null;
#else
            if (mesh.isReadable)
            {
                try
                {
                    using (Mesh.MeshDataArray dataArray = Mesh.AcquireReadOnlyMeshData(mesh))
                    {
                        WPOMeshTemplate built = BuildTemplateFromMeshData(mesh, dataArray[0]);
                        if (built != null)
                        {
                            m_Templates[mesh] = built;
                            return built;
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"GRRP WorldPositionOffsetSystem: failed to build clusters for '{mesh.name}': {e.Message}");
                }
                m_FailedMeshes.Add(mesh);
                return null;
            }

            StartGpuReadback(mesh);
            return null;
#endif
        }

        void StartGpuReadback(Mesh mesh)
        {
            try
            {
                int streamCount = mesh.vertexBufferCount;
                if (streamCount <= 0)
                {
                    m_FailedMeshes.Add(mesh);
                    return;
                }
                var vertexBuffers = new GraphicsBuffer[streamCount];
                var vertexRequests = new AsyncGPUReadbackRequest[streamCount];
                for (int s = 0; s < streamCount; s++)
                {
                    vertexBuffers[s] = mesh.GetVertexBuffer(s);
                    if (vertexBuffers[s] == null)
                    {
                        for (int j = 0; j < s; j++) vertexBuffers[j]?.Release();
                        m_FailedMeshes.Add(mesh);
                        return;
                    }
                    vertexRequests[s] = AsyncGPUReadback.Request(vertexBuffers[s]);
                }
                GraphicsBuffer indexBuffer = mesh.GetIndexBuffer();
                if (indexBuffer == null)
                {
                    for (int s = 0; s < streamCount; s++) vertexBuffers[s]?.Release();
                    m_FailedMeshes.Add(mesh);
                    return;
                }
                m_PendingReadbacks[mesh] = new PendingReadback
                {
                    vertexBuffers = vertexBuffers,
                    vertexRequests = vertexRequests,
                    indexBuffer = indexBuffer,
                    indexRequest = AsyncGPUReadback.Request(indexBuffer)
                };
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP WorldPositionOffsetSystem: GPU readback failed for '{mesh.name}': {e.Message}");
                m_FailedMeshes.Add(mesh);
            }
        }

        static WPOMeshTemplate BuildTemplateFromMeshData(Mesh mesh, Mesh.MeshData source)
        {
            int vertexCount = source.vertexCount;
            if (vertexCount <= 0)
                return null;

            var positions = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
            var normals = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
            var uvs = new NativeArray<Vector2>(vertexCount, Allocator.Temp);
            var colors = new NativeArray<Color32>(vertexCount, Allocator.Temp);

            try
            {
                source.GetVertices(positions);
                if (source.HasVertexAttribute(VertexAttribute.Normal))
                    source.GetNormals(normals);
                else
                    for (int i = 0; i < vertexCount; i++) normals[i] = Vector3.up;

                bool hasUvs = source.HasVertexAttribute(VertexAttribute.TexCoord0);
                if (hasUvs)
                    source.GetUVs(0, uvs);

                bool hasColors = source.HasVertexAttribute(VertexAttribute.Color);
                if (hasColors)
                    source.GetColors(colors);

                var restVertices = new WPORestVertex[vertexCount];
                var uvArray = new Vector2[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    Color32 c = hasColors ? colors[i] : new Color32(255, 255, 255, 255);
                    Vector3 n = normals[i];
                    if (n.sqrMagnitude < 1e-10f) n = Vector3.up;
                    else n.Normalize();
                    Vector2 uv = hasUvs ? uvs[i] : Vector2.zero;
                    uvArray[i] = uv;
                    restVertices[i] = new WPORestVertex
                    {
                        position = positions[i],
                        color = (uint)c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24),
                        normal = n,
                        uvX = uv.x,
                        uvY = uv.y
                    };
                }

                int submeshCount = Math.Max(1, source.subMeshCount);
                var submeshIndices = new int[submeshCount][];
                for (int s = 0; s < submeshCount; s++)
                {
                    SubMeshDescriptor desc = source.GetSubMesh(s);
                    if (desc.topology != MeshTopology.Triangles || desc.indexCount < 3)
                    {
                        submeshIndices[s] = Array.Empty<int>();
                        continue;
                    }
                    var idx = new NativeArray<int>(desc.indexCount, Allocator.Temp);
                    try
                    {
                        source.GetIndices(idx, s);
                        submeshIndices[s] = idx.ToArray();
                    }
                    finally
                    {
                        idx.Dispose();
                    }
                }

                return BuildClusters(mesh, restVertices, uvArray, hasUvs, hasColors, submeshIndices);
            }
            finally
            {
                positions.Dispose();
                normals.Dispose();
                uvs.Dispose();
                colors.Dispose();
            }
        }

        static unsafe WPOMeshTemplate BuildTemplateFromGpuReadback(Mesh mesh, PendingReadback pending)
        {
            int vertexCount = mesh.vertexCount;
            if (vertexCount <= 0)
                return null;

            int streamCount = pending.vertexRequests.Length;
            var streams = new NativeArray<byte>[streamCount];
            var strides = new int[streamCount];
            for (int s = 0; s < streamCount; s++)
            {
                streams[s] = pending.vertexRequests[s].GetData<byte>();
                strides[s] = mesh.GetVertexBufferStride(s);
            }

            var restVertices = new WPORestVertex[vertexCount];
            var uvArray = new Vector2[vertexCount];
            bool hasNormal = mesh.HasVertexAttribute(VertexAttribute.Normal);
            bool hasUvs = mesh.HasVertexAttribute(VertexAttribute.TexCoord0);
            bool hasColors = mesh.HasVertexAttribute(VertexAttribute.Color);

            int posStream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
            int posOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
            int normStream = hasNormal ? mesh.GetVertexAttributeStream(VertexAttribute.Normal) : -1;
            int normOffset = hasNormal ? mesh.GetVertexAttributeOffset(VertexAttribute.Normal) : 0;
            int uvStream = hasUvs ? mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0) : -1;
            int uvOffset = hasUvs ? mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0) : 0;
            int colStream = hasColors ? mesh.GetVertexAttributeStream(VertexAttribute.Color) : -1;
            int colOffset = hasColors ? mesh.GetVertexAttributeOffset(VertexAttribute.Color) : 0;
            VertexAttributeFormat colFmt = hasColors ? mesh.GetVertexAttributeFormat(VertexAttribute.Color) : VertexAttributeFormat.UNorm8;

            byte* posPtr = (byte*)streams[posStream].GetUnsafeReadOnlyPtr();
            byte* normPtr = normStream >= 0 ? (byte*)streams[normStream].GetUnsafeReadOnlyPtr() : null;
            byte* uvPtr = uvStream >= 0 ? (byte*)streams[uvStream].GetUnsafeReadOnlyPtr() : null;
            byte* colPtr = colStream >= 0 ? (byte*)streams[colStream].GetUnsafeReadOnlyPtr() : null;

            for (int i = 0; i < vertexCount; i++)
            {
                Vector3 p = *(Vector3*)(posPtr + i * strides[posStream] + posOffset);
                Vector3 n = normPtr != null ? *(Vector3*)(normPtr + i * strides[normStream] + normOffset) : Vector3.up;
                if (n.sqrMagnitude < 1e-10f) n = Vector3.up;
                else n.Normalize();
                Vector2 uv = uvPtr != null ? *(Vector2*)(uvPtr + i * strides[uvStream] + uvOffset) : Vector2.zero;
                uint col = 0xFFFFFFFFu;
                if (colPtr != null)
                {
                    byte* cp = colPtr + i * strides[colStream] + colOffset;
                    if (colFmt == VertexAttributeFormat.UNorm8)
                        col = *(uint*)cp;
                    else if (colFmt == VertexAttributeFormat.Float32)
                    {
                        Color cf = *(Color*)cp;
                        Color32 c32 = cf;
                        col = (uint)c32.r | ((uint)c32.g << 8) | ((uint)c32.b << 16) | ((uint)c32.a << 24);
                    }
                }
                uvArray[i] = uv;
                restVertices[i] = new WPORestVertex { position = p, color = col, normal = n, uvX = uv.x, uvY = uv.y };
            }

            NativeArray<byte> indexBytes = pending.indexRequest.GetData<byte>();
            byte* idxPtr = (byte*)indexBytes.GetUnsafeReadOnlyPtr();
            bool is32 = mesh.indexFormat == IndexFormat.UInt32;
            int submeshCount = Math.Max(1, mesh.subMeshCount);
            var submeshIndices = new int[submeshCount][];
            for (int s = 0; s < submeshCount; s++)
            {
                SubMeshDescriptor desc = mesh.GetSubMesh(s);
                if (desc.topology != MeshTopology.Triangles || desc.indexCount < 3)
                {
                    submeshIndices[s] = Array.Empty<int>();
                    continue;
                }
                var arr = new int[desc.indexCount];
                for (int k = 0; k < desc.indexCount; k++)
                {
                    int idx = desc.indexStart + k;
                    int raw = is32 ? *(int*)(idxPtr + idx * 4) : *(ushort*)(idxPtr + idx * 2);
                    arr[k] = raw + desc.baseVertex;
                }
                submeshIndices[s] = arr;
            }

            return BuildClusters(mesh, restVertices, uvArray, hasUvs, hasColors, submeshIndices);
        }

        static WPOMeshTemplate BuildClusters(Mesh mesh, WPORestVertex[] restVertices, Vector2[] uvs,
            bool hasUvs, bool hasColors, int[][] submeshIndices)
        {
            int vertexCount = restVertices.Length;
            int submeshCount = submeshIndices.Length;
            var clusterMetas = new List<WPOClusterMeta>();
            var clusterVerts = new List<Vector2Int>();
            var gpuClusters = new List<GpuCluster>();
            var pages = new List<uint[]>();

            Bounds restBounds = new Bounds(restVertices[0].position, Vector3.zero);
            for (int i = 1; i < vertexCount; i++)
                restBounds.Encapsulate(restVertices[i].position);
            float restRadius = Mathf.Max(restBounds.extents.magnitude, 0.05f);
            int basePosExp = Mathf.CeilToInt(Mathf.Log(Mathf.Max(restBounds.size.magnitude, 0.25f) / 32768f, 2f));
            int vertBytes = hasColors ? 16 : 12;

            uint[] currentPage = new uint[GeometryFormat.PageSize / 4];
            pages.Add(currentPage);
            int pageIndex = 0;
            int pageCursor = 0;

            int[] meshToLocal = new int[vertexCount];
            int[] meshStamp = new int[vertexCount];
            int stamp = 0;
            var localVerts = new List<int>(kMaxClusterVertices);
            var localTris = new List<uint>(kMaxClusterTriangles * 3);

            void FlushCluster(int submesh)
            {
                int vc = localVerts.Count;
                int tc = localTris.Count / 3;
                if (vc == 0 || tc == 0)
                    return;

                int indexBits = vc > 1 ? (int)Mathf.Floor(Mathf.Log(vc - 1, 2f)) + 1 : 0;
                int triStreamBits = tc * 3 * indexBits;
                int triStreamBytes = ((triStreamBits + 31) / 32) * 4;
                int clusterBytes = kClusterHeaderSize + vc * vertBytes + triStreamBytes;
                int alignedBytes = ((clusterBytes + 15) / 16) * 16;

                if (pageCursor + alignedBytes + 16 > GeometryFormat.PageSize)
                {
                    currentPage = new uint[GeometryFormat.PageSize / 4];
                    pages.Add(currentPage);
                    pageIndex++;
                    pageCursor = 0;
                }

                Vector2 uvMin = new Vector2(float.MaxValue, float.MaxValue);
                Vector2 uvMax = new Vector2(float.MinValue, float.MinValue);
                for (int i = 0; i < vc; i++)
                {
                    Vector2 uv = hasUvs ? uvs[localVerts[i]] : Vector2.zero;
                    if (uv.x < uvMin.x) uvMin.x = uv.x;
                    if (uv.y < uvMin.y) uvMin.y = uv.y;
                    if (uv.x > uvMax.x) uvMax.x = uv.x;
                    if (uv.y > uvMax.y) uvMax.y = uv.y;
                }

                float uvSpan = Mathf.Max(uvMax.x - uvMin.x, uvMax.y - uvMin.y);
                int uvExp = Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(Mathf.Max(uvSpan, 1e-4f) / 8191f, 2f)), -20, 10);
                float uvStep = Mathf.Pow(2f, uvExp);
                int uvBaseX = Mathf.FloorToInt(uvMin.x / uvStep);
                int uvBaseY = Mathf.FloorToInt(uvMin.y / uvStep);

                int vertexStart = clusterVerts.Count;
                for (int i = 0; i < vc; i++)
                {
                    int mv = localVerts[i];
                    Vector2 uv = hasUvs ? uvs[mv] : Vector2.zero;
                    int qu = Mathf.Clamp(Mathf.RoundToInt(uv.x / uvStep) - uvBaseX, 0, 8191);
                    int qv = Mathf.Clamp(Mathf.RoundToInt(uv.y / uvStep) - uvBaseY, 0, 8191);
                    int uvPacked = (qu & 0x1FFF) | ((qv & 0x1FFF) << 13);
                    clusterVerts.Add(new Vector2Int(mv, uvPacked));
                }

                // Bit-pack triangle indices identically to GRRP's GeometryFetch decoder.
                int triWordBase = (pageCursor + kClusterHeaderSize + vc * vertBytes) / 4;
                int bitPos = 0;
                for (int i = 0; i < localTris.Count; i++)
                {
                    uint val = localTris[i];
                    if (indexBits > 0)
                    {
                        int w = triWordBase + (bitPos >> 5);
                        int shift = bitPos & 31;
                        currentPage[w] |= val << shift;
                        if (shift != 0 && shift + indexBits > 32)
                            currentPage[w + 1] |= val >> (32 - shift);
                        bitPos += indexBits;
                    }
                }

                uint counts = (uint)vc | ((uint)tc << 8) | ((uint)submesh << 16);
                uint uvExpAndFlags = ((uint)(uvExp + 128) & 0xFFu) | (hasColors ? 0x100u : 0u);
                clusterMetas.Add(new WPOClusterMeta
                {
                    dataOffset = (uint)pageCursor,
                    page = (uint)pageIndex,
                    vertexStart = (uint)vertexStart,
                    counts = counts,
                    uvBaseX = uvBaseX,
                    uvBaseY = uvBaseY,
                    colorBase = hasColors ? 0u : 0xFFFFFFFFu,
                    uvExpAndColorFlags = uvExpAndFlags
                });

                Vector3 cMin = restVertices[localVerts[0]].position;
                Vector3 cMax = cMin;
                for (int i = 1; i < vc; i++)
                {
                    Vector3 vp = restVertices[localVerts[i]].position;
                    cMin = Vector3.Min(cMin, vp);
                    cMax = Vector3.Max(cMax, vp);
                }
                Vector3 cCenter = 0.5f * (cMin + cMax);
                float cRadius = Mathf.Max(0.5f * Vector3.Distance(cMin, cMax), 1e-3f);

                gpuClusters.Add(new GpuCluster
                {
                    center = cCenter,
                    radius = cRadius,
                    refined = -1,
                    dataOffset = (uint)pageCursor,
                    counts = counts,
                    page = (uint)pageIndex
                });

                pageCursor += alignedBytes;
                localVerts.Clear();
                localTris.Clear();
                stamp++;
            }

            for (int s = 0; s < submeshCount; s++)
            {
                int[] tris = submeshIndices[s];
                if (tris == null || tris.Length < 3)
                    continue;

                stamp++;
                localVerts.Clear();
                localTris.Clear();

                // Sort triangles by 30-bit 3D Morton code of centroid for tight cluster bounds & Hi-Z/VSM culling.
                int triCount = tris.Length / 3;
                uint[] mortonKeys = new uint[triCount];
                int[] triOrder = new int[triCount];
                Vector3 invSize = new Vector3(
                    1f / Mathf.Max(restBounds.size.x, 1e-4f),
                    1f / Mathf.Max(restBounds.size.y, 1e-4f),
                    1f / Mathf.Max(restBounds.size.z, 1e-4f));
                for (int ti = 0; ti < triCount; ti++)
                {
                    triOrder[ti] = ti;
                    int a = tris[ti * 3], b = tris[ti * 3 + 1], c = tris[ti * 3 + 2];
                    if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount)
                        continue;
                    Vector3 cen = (restVertices[a].position + restVertices[b].position + restVertices[c].position) * (1f / 3f);
                    Vector3 n = Vector3.Scale(cen - restBounds.min, invSize);
                    uint mx = (uint)Mathf.Clamp(Mathf.FloorToInt(n.x * 1023f), 0, 1023);
                    uint my = (uint)Mathf.Clamp(Mathf.FloorToInt(n.y * 1023f), 0, 1023);
                    uint mz = (uint)Mathf.Clamp(Mathf.FloorToInt(n.z * 1023f), 0, 1023);
                    mortonKeys[ti] = (ExpandBits10(mx) << 2) | (ExpandBits10(my) << 1) | ExpandBits10(mz);
                }
                Array.Sort(mortonKeys, triOrder);

                for (int ti = 0; ti < triCount; ti++)
                {
                    int t = triOrder[ti] * 3;
                    int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                    if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                        continue;

                    int newVerts = 0;
                    if (meshStamp[i0] != stamp) newVerts++;
                    if (i1 != i0 && meshStamp[i1] != stamp) newVerts++;
                    if (i2 != i0 && i2 != i1 && meshStamp[i2] != stamp) newVerts++;

                    if (localVerts.Count + newVerts > kMaxClusterVertices || localTris.Count / 3 >= kMaxClusterTriangles)
                        FlushCluster(s);

                    if (meshStamp[i0] != stamp) { meshStamp[i0] = stamp; meshToLocal[i0] = localVerts.Count; localVerts.Add(i0); }
                    if (meshStamp[i1] != stamp) { meshStamp[i1] = stamp; meshToLocal[i1] = localVerts.Count; localVerts.Add(i1); }
                    if (meshStamp[i2] != stamp) { meshStamp[i2] = stamp; meshToLocal[i2] = localVerts.Count; localVerts.Add(i2); }

                    localTris.Add((uint)meshToLocal[i0]);
                    localTris.Add((uint)meshToLocal[i1]);
                    localTris.Add((uint)meshToLocal[i2]);
                }
                FlushCluster(s);
            }

            if (gpuClusters.Count == 0)
                return null;

            var groups = new List<GpuGroup>();
            var nodes = new List<GpuNode>();
            int cIdx = 0;
            while (cIdx < gpuClusters.Count)
            {
                uint groupPage = gpuClusters[cIdx].page;
                int start = cIdx;
                while (cIdx < gpuClusters.Count && cIdx - start < kClustersPerGroup && gpuClusters[cIdx].page == groupPage)
                    cIdx++;

                Bounds gBounds = new Bounds(gpuClusters[start].center, Vector3.one * (gpuClusters[start].radius * 2f));
                for (int k = start + 1; k < cIdx; k++)
                    gBounds.Encapsulate(new Bounds(gpuClusters[k].center, Vector3.one * (gpuClusters[k].radius * 2f)));
                float gRadius = Mathf.Max(gBounds.extents.magnitude, 0.05f);

                int groupIndex = groups.Count;
                groups.Add(new GpuGroup
                {
                    center = gBounds.center,
                    radius = gRadius,
                    error = kLeafNodeError,
                    clusterStart = (uint)start,
                    clusterCount = (uint)(cIdx - start),
                    pageAndDepth = groupPage
                });
                nodes.Add(new GpuNode
                {
                    center = gBounds.center,
                    radius = gRadius,
                    error = kLeafNodeError,
                    childOffset = 0,
                    childCount = 0,
                    group = groupIndex
                });
            }

            var restVertexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, restVertices.Length, Marshal.SizeOf<WPORestVertex>())
            {
                name = "GRRP WPO Rest Vertices"
            };
            restVertexBuffer.SetData(restVertices);

            var clusterMetaBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusterMetas.Count, Marshal.SizeOf<WPOClusterMeta>())
            {
                name = "GRRP WPO Cluster Metas"
            };
            clusterMetaBuffer.SetData(clusterMetas);

            var clusterVertBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusterVerts.Count, 8)
            {
                name = "GRRP WPO Cluster Verts"
            };
            clusterVertBuffer.SetData(clusterVerts);

            return new WPOMeshTemplate(
                mesh, submeshCount, gpuClusters.Count, pages.Count, restBounds, basePosExp,
                nodes.ToArray(), groups.ToArray(), gpuClusters.ToArray(), pages.ToArray(),
                restVertices, restVertexBuffer, clusterMetaBuffer, clusterVertBuffer);
        }

        static uint ExpandBits10(uint v)
        {
            v = (v | (v << 16)) & 0x030000FFu;
            v = (v | (v << 8)) & 0x0300F00Fu;
            v = (v | (v << 4)) & 0x030C30C3u;
            v = (v | (v << 2)) & 0x09249249u;
            return v;
        }

        public void Dispose()
        {
            foreach (var entry in m_Entries.Values)
            {
                if (entry.renderer != null)
                    entry.renderer.forceRenderingOff = false;
                m_Scene.FreeDynamicInstance(entry.gpuInstance, entry.materialOffset, entry.materialSlots);
            }
            m_Entries.Clear();

            foreach (var variant in m_Variants.Values)
                m_Geometry.ReleaseDynamicResource(variant.resource);
            m_Variants.Clear();
            m_ActiveVariants.Clear();

            foreach (var template in m_Templates.Values)
                template.Dispose();
            m_Templates.Clear();

            foreach (var pending in m_PendingReadbacks.Values)
                pending.Dispose();
            m_PendingReadbacks.Clear();
        }
    }
}
