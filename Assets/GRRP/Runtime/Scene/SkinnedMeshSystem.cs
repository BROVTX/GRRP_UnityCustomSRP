using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Routes SkinnedMeshRenderers directly into the GRRP cluster / Mesh Shader pipeline
    // by skinning and encoding their clusters into ping-ponged PagePool slots on the GPU.
    sealed class SkinnedMeshSystem : IDisposable
    {
        public const int RtSkinGroupSize = 64;

        const int kMaxClusterVertices = 64;
        const int kMaxClusterTriangles = 128;
        const int kClusterHeaderSize = 32;
        const int kClustersPerGroup = 32;
        const int kMinSkinMatrixCapacity = 64;
        const int kIndicesPerTriangle = 3;
        const float kLeafNodeError = 1e10f;
        const float kBoneMatrixCompareEpsilon = 1e-5f;
        const float kTransformCompareEpsilon = 1e-5f;

        internal struct RayTracingSkinnedInstance
        {
            public int rendererId;
            public Mesh mesh;
            public GraphicsBuffer restVertexBuffer;
            public int vertexCount;
            public int[] submeshStart;
            public int[] submeshCount;
            public uint[] indices;
            public Material[] materials;
            public Matrix4x4 localToWorld;
            public bool castShadows;
            public int boneOffset;
            public int boneCount;
            public int poseVersion;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SkinnedRestVertex
        {
            public Vector3 position;
            public uint color;
            public Vector3 normal;
            public uint packedUV;
            public uint bone0, bone1, bone2, bone3;
            public float weight0, weight1, weight2, weight3;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SkinnedClusterMeta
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

        [StructLayout(LayoutKind.Sequential)]
        struct SkinMatrix
        {
            public Vector4 row0;
            public Vector4 row1;
            public Vector4 row2;
        }

        static class IDs
        {
            public static readonly int RestVertices = Shader.PropertyToID("_GRRPSkinnedRestVertices");
            public static readonly int ClusterMetas = Shader.PropertyToID("_GRRPSkinnedClusterMetas");
            public static readonly int ClusterVerts = Shader.PropertyToID("_GRRPSkinnedClusterVerts");
            public static readonly int SkinMatrices = Shader.PropertyToID("_GRRPSkinMatrices");
            public static readonly int PageTable = Shader.PropertyToID("_GRRPPageTable");
            public static readonly int PagePool = Shader.PropertyToID("_GRRPPagePool");
            public static readonly int Clusters = Shader.PropertyToID("_GRRPClusters");
            public static readonly int ClusterCount = Shader.PropertyToID("_ClusterCount");
            public static readonly int ClusterOffset = Shader.PropertyToID("_ClusterOffset");
            public static readonly int PageTableOffset = Shader.PropertyToID("_PageTableOffset");
            public static readonly int PageCount = Shader.PropertyToID("_PageCount");
            public static readonly int BoneOffset = Shader.PropertyToID("_BoneOffset");
            public static readonly int BoneCount = Shader.PropertyToID("_BoneCount");
            public static readonly int PositionExp = Shader.PropertyToID("_PositionExp");
            public static readonly int WriteBothSlots = Shader.PropertyToID("_WriteBothSlots");
            public static readonly int RtSkinnedPositions = Shader.PropertyToID("_GRRPRtSkinnedPositions");
            public static readonly int RtAttributesOut = Shader.PropertyToID("_GRRPRtAttributesOut");
            public static readonly int RtVertexCount = Shader.PropertyToID("_RtVertexCount");
            public static readonly int RtPosOffset = Shader.PropertyToID("_RtPosOffset");
            public static readonly int RtAttrVertexOffset = Shader.PropertyToID("_RtAttrVertexOffset");
        }

        sealed class SkinnedMeshTemplate : IDisposable
        {
            public readonly Mesh mesh;
            public readonly int submeshCount;
            public readonly int clusterCount;
            public readonly int pageCount;
            public readonly Matrix4x4[] bindposes;
            public readonly Bounds restBounds;
            public readonly GpuNode[] nodes;
            public readonly GpuGroup[] groups;
            public readonly GpuCluster[] clusters;
            public readonly uint[][] pageWords;
            public readonly int vertexCount;
            public readonly int[] rtSubmeshStart;
            public readonly int[] rtSubmeshCount;
            public readonly uint[] rtIndices;
            public readonly GraphicsBuffer restVertexBuffer;
            public readonly GraphicsBuffer clusterMetaBuffer;
            public readonly GraphicsBuffer clusterVertBuffer;
            public int refCount;

            public SkinnedMeshTemplate(Mesh mesh, int submeshCount, int clusterCount, int pageCount,
                int vertexCount, int[] rtSubmeshStart, int[] rtSubmeshCount, uint[] rtIndices,
                Matrix4x4[] bindposes, Bounds restBounds, GpuNode[] nodes, GpuGroup[] groups,
                GpuCluster[] clusters, uint[][] pageWords, GraphicsBuffer restVertexBuffer,
                GraphicsBuffer clusterMetaBuffer, GraphicsBuffer clusterVertBuffer)
            {
                this.mesh = mesh;
                this.submeshCount = submeshCount;
                this.clusterCount = clusterCount;
                this.pageCount = pageCount;
                this.vertexCount = vertexCount;
                this.rtSubmeshStart = rtSubmeshStart;
                this.rtSubmeshCount = rtSubmeshCount;
                this.rtIndices = rtIndices;
                this.bindposes = bindposes;
                this.restBounds = restBounds;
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

        sealed class PendingReadback : IDisposable
        {
            public readonly Mesh mesh;
            public readonly GraphicsBuffer[] vertexBuffers;
            public readonly GraphicsBuffer indexBuffer;
            public readonly AsyncGPUReadbackRequest[] vertexRequests;
            public readonly AsyncGPUReadbackRequest indexRequest;

            public PendingReadback(Mesh mesh, GraphicsBuffer[] vertexBuffers, GraphicsBuffer indexBuffer)
            {
                this.mesh = mesh;
                this.vertexBuffers = vertexBuffers;
                this.indexBuffer = indexBuffer;
                vertexRequests = new AsyncGPUReadbackRequest[vertexBuffers.Length];
                for (int i = 0; i < vertexBuffers.Length; i++)
                    vertexRequests[i] = AsyncGPUReadback.Request(vertexBuffers[i]);
                indexRequest = AsyncGPUReadback.Request(indexBuffer);
            }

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
                for (int i = 0; i < vertexBuffers.Length; i++)
                    vertexBuffers[i]?.Dispose();
                indexBuffer?.Dispose();
            }
        }

        sealed class SkinnedEntry
        {
            public SkinnedMeshRenderer renderer;
            public Mesh mesh;
            public SkinnedMeshTemplate template;
            public GeometryRegistry.Resource resource;
            public int gpuInstance = -1;
            public int materialOffset = -1;
            public int[] materialSlots;
            public Material[] materials;
            public Matrix4x4 prevObjectToWorld;
            public SkinMatrix[] prevBoneMatrices;
            public ShadowCastingMode prevShadowCastingMode;
            public bool initialized;
            public bool prevPoseChanged;
            public bool prevTransformChanged;
            public bool needsClusterSkin;
            public bool writeBothSlots;
            public int poseVersion;
            public int lastSeenFrame;
            public int boneOffset;
            public int boneCount;
            public int positionExp;
        }

        static readonly ProfilingSampler s_UpdateSampler = new ProfilingSampler("GRRP Skinned Clusters");

        readonly GeometryRegistry m_Geometry;
        readonly SceneSystem m_Scene;
        readonly Dictionary<Mesh, SkinnedMeshTemplate> m_Templates = new Dictionary<Mesh, SkinnedMeshTemplate>();
        readonly Dictionary<Mesh, PendingReadback> m_PendingReadbacks = new Dictionary<Mesh, PendingReadback>();
        readonly HashSet<Mesh> m_FailedMeshes = new HashSet<Mesh>();
        readonly Dictionary<int, SkinnedEntry> m_Entries = new Dictionary<int, SkinnedEntry>();
        readonly List<SkinnedEntry> m_Active = new List<SkinnedEntry>();
        readonly List<int> m_RemoveScratch = new List<int>();
        readonly List<Mesh> m_CompletedReadbacks = new List<Mesh>();
        readonly List<Material> m_MaterialScratch = new List<Material>();
        readonly List<SkinMatrix> m_SkinMatrices = new List<SkinMatrix>();

        ComputeShader m_Shader;
        int m_Kernel = -1;
        int m_RtSkinKernel = -1;
        int m_TopologyVersion;
        int m_LastUploadedTopologyVersion = -1;
        bool m_SkinMatricesDirty;
        GraphicsBuffer m_SkinMatrixBuffer;

        public SkinnedMeshSystem(GeometryRegistry geometry, SceneSystem scene)
        {
            m_Geometry = geometry;
            m_Scene = scene;
        }

        public int ActiveCount => m_Active.Count;
        public int TopologyVersion => m_TopologyVersion;
        internal GraphicsBuffer SkinMatrixBuffer => m_SkinMatrixBuffer;
        internal ComputeShader SkinComputeShader => m_Shader;
        internal int RtSkinKernel => m_RtSkinKernel;

        internal void CollectRayTracing(List<RayTracingSkinnedInstance> dst)
        {
            dst.Clear();
            for (int i = 0; i < m_Active.Count; i++)
            {
                SkinnedEntry entry = m_Active[i];
                SkinnedMeshTemplate template = entry.template;
                if (entry.renderer == null || template == null || template.restVertexBuffer == null ||
                    template.rtIndices == null || template.rtIndices.Length < kIndicesPerTriangle)
                    continue;
                dst.Add(new RayTracingSkinnedInstance
                {
                    rendererId = entry.renderer.GetInstanceID(),
                    mesh = entry.mesh,
                    restVertexBuffer = template.restVertexBuffer,
                    vertexCount = template.vertexCount,
                    submeshStart = template.rtSubmeshStart,
                    submeshCount = template.rtSubmeshCount,
                    indices = template.rtIndices,
                    materials = entry.materials,
                    localToWorld = entry.prevObjectToWorld,
                    castShadows = entry.renderer.shadowCastingMode != ShadowCastingMode.Off,
                    boneOffset = entry.boneOffset,
                    boneCount = entry.boneCount,
                    poseVersion = entry.poseVersion
                });
            }
        }

        internal void DispatchRayTracingSkin(CommandBuffer cmd, GraphicsBuffer restVertexBuffer, int vertexCount,
            int boneOffset, int boneCount, GraphicsBuffer positionsOut, int posOffset,
            GraphicsBuffer attributesOut, int attrVertexOffset)
        {
            if (cmd == null || m_Shader == null || m_RtSkinKernel < 0 || m_SkinMatrixBuffer == null ||
                restVertexBuffer == null || positionsOut == null || attributesOut == null || vertexCount <= 0)
                return;
            cmd.SetComputeBufferParam(m_Shader, m_RtSkinKernel, IDs.RestVertices, restVertexBuffer);
            cmd.SetComputeBufferParam(m_Shader, m_RtSkinKernel, IDs.SkinMatrices, m_SkinMatrixBuffer);
            cmd.SetComputeBufferParam(m_Shader, m_RtSkinKernel, IDs.RtSkinnedPositions, positionsOut);
            cmd.SetComputeBufferParam(m_Shader, m_RtSkinKernel, IDs.RtAttributesOut, attributesOut);
            cmd.SetComputeIntParam(m_Shader, IDs.RtVertexCount, vertexCount);
            cmd.SetComputeIntParam(m_Shader, IDs.BoneOffset, boneOffset);
            cmd.SetComputeIntParam(m_Shader, IDs.BoneCount, boneCount);
            cmd.SetComputeIntParam(m_Shader, IDs.RtPosOffset, posOffset);
            cmd.SetComputeIntParam(m_Shader, IDs.RtAttrVertexOffset, attrVertexOffset);
            int groups = (vertexCount + RtSkinGroupSize - 1) / RtSkinGroupSize;
            cmd.DispatchCompute(m_Shader, m_RtSkinKernel, groups, 1, 1);
        }

        bool EnsureShader()
        {
            if (m_Kernel >= 0)
                return true;
            m_Shader = GRRPResources.SkinnedClusters;
            if (m_Shader == null || !m_Shader.HasKernel("UpdateSkinnedClusters"))
                return false;
            int k = m_Shader.FindKernel("UpdateSkinnedClusters");
            if (!m_Shader.IsSupported(k))
                return false;
            m_Kernel = k;
            if (m_Shader.HasKernel("SkinRayTracingVertices"))
            {
                int rtK = m_Shader.FindKernel("SkinRayTracingVertices");
                m_RtSkinKernel = m_Shader.IsSupported(rtK) ? rtK : -1;
            }
            return true;
        }

        public void Update(CommandBuffer cmd, int frame)
        {
            m_Active.Clear();
            m_SkinMatrices.Clear();
            m_SkinMatricesDirty = false;

            if (!NativeRaster.IsReady || !EnsureShader())
            {
                if (m_Entries.Count > 0)
                    ReleaseAllEntries();
                return;
            }

            ProcessPendingReadbacks();

            SkinnedMeshRenderer[] renderers = UnityEngine.Object.FindObjectsByType<SkinnedMeshRenderer>(
                FindObjectsInactive.Exclude, FindObjectsSortMode.None);

            for (int i = 0; i < renderers.Length; i++)
            {
                SkinnedMeshRenderer smr = renderers[i];
                if (smr == null || !smr.enabled || !smr.gameObject.activeInHierarchy)
                    continue;

                Mesh mesh = smr.sharedMesh;
                if (mesh == null || mesh.vertexCount == 0 || mesh.subMeshCount == 0 || m_FailedMeshes.Contains(mesh))
                    continue;

                m_MaterialScratch.Clear();
                smr.GetSharedMaterials(m_MaterialScratch);
                if (!AreMaterialsClusterCompatible(m_MaterialScratch, mesh.subMeshCount))
                    continue;

                int id = smr.GetInstanceID();
                if (m_Entries.TryGetValue(id, out SkinnedEntry entry))
                {
                    if (entry.mesh != mesh || !MaterialsEqual(entry.materials, m_MaterialScratch, mesh.subMeshCount))
                    {
                        RemoveEntry(entry);
                        m_Entries.Remove(id);
                        entry = null;
                    }
                }

                if (entry == null)
                {
                    entry = CreateEntry(smr, mesh, m_MaterialScratch, cmd);
                    if (entry == null)
                        continue;
                    m_Entries.Add(id, entry);
                }

                entry.lastSeenFrame = frame;
                UpdateEntry(entry);
                m_Active.Add(entry);
            }

            if (m_Entries.Count > m_Active.Count)
            {
                m_RemoveScratch.Clear();
                foreach (var pair in m_Entries)
                {
                    if (pair.Value.lastSeenFrame != frame)
                        m_RemoveScratch.Add(pair.Key);
                }
                for (int i = 0; i < m_RemoveScratch.Count; i++)
                {
                    int key = m_RemoveScratch[i];
                    RemoveEntry(m_Entries[key]);
                    m_Entries.Remove(key);
                }
            }
        }

        public void Dispatch(CommandBuffer cmd)
        {
            if (m_Active.Count == 0 || m_Kernel < 0)
                return;

            int matrixCount = Math.Max(1, m_SkinMatrices.Count);
            bool bufferRecreated = false;
            if (m_SkinMatrixBuffer == null || m_SkinMatrixBuffer.count < matrixCount)
            {
                m_SkinMatrixBuffer?.Release();
                int capacity = Mathf.NextPowerOfTwo(Math.Max(kMinSkinMatrixCapacity, matrixCount));
                m_SkinMatrixBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, Marshal.SizeOf<SkinMatrix>())
                {
                    name = "GRRP Skinned Matrices"
                };
                bufferRecreated = true;
            }
            if (m_SkinMatrices.Count > 0 &&
                (bufferRecreated || m_SkinMatricesDirty || m_LastUploadedTopologyVersion != m_TopologyVersion))
            {
                cmd.SetBufferData(m_SkinMatrixBuffer, m_SkinMatrices);
                m_LastUploadedTopologyVersion = m_TopologyVersion;
            }

            bool anyClusterSkinNeeded = false;
            for (int i = 0; i < m_Active.Count; i++)
            {
                if (m_Active[i].needsClusterSkin)
                {
                    anyClusterSkinNeeded = true;
                    break;
                }
            }
            if (!anyClusterSkinNeeded)
                return;

            using (new ProfilingScope(cmd, s_UpdateSampler))
            {
                cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.SkinMatrices, m_SkinMatrixBuffer);
                cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.PageTable, m_Geometry.PageTable);
                cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.PagePool, m_Geometry.PagePool);
                cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.Clusters, m_Geometry.Clusters);

                for (int i = 0; i < m_Active.Count; i++)
                {
                    SkinnedEntry entry = m_Active[i];
                    if (!entry.needsClusterSkin)
                        continue;
                    SkinnedMeshTemplate template = entry.template;
                    GeometryRegistry.Resource resource = entry.resource;

                    cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.RestVertices, template.restVertexBuffer);
                    cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.ClusterMetas, template.clusterMetaBuffer);
                    cmd.SetComputeBufferParam(m_Shader, m_Kernel, IDs.ClusterVerts, template.clusterVertBuffer);
                    cmd.SetComputeIntParam(m_Shader, IDs.ClusterCount, template.clusterCount);
                    cmd.SetComputeIntParam(m_Shader, IDs.ClusterOffset, resource.clusterOffset);
                    cmd.SetComputeIntParam(m_Shader, IDs.PageTableOffset, resource.pageTableOffset);
                    cmd.SetComputeIntParam(m_Shader, IDs.PageCount, template.pageCount);
                    cmd.SetComputeIntParam(m_Shader, IDs.BoneOffset, entry.boneOffset);
                    cmd.SetComputeIntParam(m_Shader, IDs.BoneCount, entry.boneCount);
                    cmd.SetComputeIntParam(m_Shader, IDs.PositionExp, entry.positionExp);
                    cmd.SetComputeIntParam(m_Shader, IDs.WriteBothSlots, entry.writeBothSlots ? 1 : 0);
                    cmd.DispatchCompute(m_Shader, m_Kernel, template.clusterCount, 1, 1);

                    entry.initialized = true;
                    entry.needsClusterSkin = false;
                }
            }
        }

        void ProcessPendingReadbacks()
        {
            if (m_PendingReadbacks.Count == 0)
                return;

            m_CompletedReadbacks.Clear();
            foreach (var pair in m_PendingReadbacks)
            {
                if (pair.Key == null || pair.Value.IsDone)
                    m_CompletedReadbacks.Add(pair.Key);
            }

            for (int i = 0; i < m_CompletedReadbacks.Count; i++)
            {
                Mesh mesh = m_CompletedReadbacks[i];
                PendingReadback pending = m_PendingReadbacks[mesh];
                m_PendingReadbacks.Remove(mesh);
                try
                {
                    if (mesh != null && !pending.HasError)
                    {
                        SkinnedMeshTemplate built = BuildTemplateFromGpuReadback(mesh, pending);
                        if (built != null)
                            m_Templates[mesh] = built;
                        else
                            m_FailedMeshes.Add(mesh);
                    }
                    else if (mesh != null)
                    {
                        m_FailedMeshes.Add(mesh);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"GRRP SkinnedMeshSystem: failed to read GPU buffers for '{mesh?.name}': {e.Message}");
                    if (mesh != null)
                        m_FailedMeshes.Add(mesh);
                }
                finally
                {
                    pending.Dispose();
                }
            }
        }

        static bool AreMaterialsClusterCompatible(List<Material> materials, int submeshCount)
        {
            if (materials.Count == 0)
                return false;
            int count = Math.Min(submeshCount, materials.Count);
            for (int i = 0; i < count; i++)
            {
                if (!SceneSystem.IsClusterCompatibleMaterial(materials[i]))
                    return false;
            }
            return true;
        }

        static bool MaterialsEqual(Material[] existing, List<Material> current, int submeshCount)
        {
            if (existing == null || existing.Length != submeshCount)
                return false;
            for (int i = 0; i < submeshCount; i++)
            {
                Material mat = i < current.Count ? current[i] : current[current.Count - 1];
                if (!ReferenceEquals(existing[i], mat))
                    return false;
            }
            return true;
        }

        SkinnedEntry CreateEntry(SkinnedMeshRenderer smr, Mesh mesh, List<Material> sharedMaterials, CommandBuffer cmd)
        {
            SkinnedMeshTemplate template = GetOrCreateTemplate(mesh);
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

            var materials = new Material[template.submeshCount];
            for (int i = 0; i < template.submeshCount; i++)
                materials[i] = i < sharedMaterials.Count ? sharedMaterials[i] : sharedMaterials[sharedMaterials.Count - 1];

            int gpuInstance = m_Scene.AllocateDynamicInstance(smr.gameObject, materials, template.submeshCount,
                out int materialOffset, out int[] materialSlots);

            template.refCount++;
            smr.forceRenderingOff = true;
            m_TopologyVersion++;

            return new SkinnedEntry
            {
                renderer = smr,
                mesh = mesh,
                template = template,
                resource = resource,
                gpuInstance = gpuInstance,
                materialOffset = materialOffset,
                materialSlots = materialSlots,
                materials = materials,
                prevObjectToWorld = smr.transform.localToWorldMatrix,
                prevShadowCastingMode = smr.shadowCastingMode,
                initialized = false
            };
        }

        static bool SkinMatricesDiffer(in SkinMatrix a, in SkinMatrix b)
        {
            return Mathf.Abs(a.row0.x - b.row0.x) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row0.y - b.row0.y) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row0.z - b.row0.z) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row0.w - b.row0.w) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row1.x - b.row1.x) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row1.y - b.row1.y) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row1.z - b.row1.z) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row1.w - b.row1.w) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row2.x - b.row2.x) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row2.y - b.row2.y) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row2.z - b.row2.z) > kBoneMatrixCompareEpsilon ||
                   Mathf.Abs(a.row2.w - b.row2.w) > kBoneMatrixCompareEpsilon;
        }

        static bool TransformsDiffer(in Matrix4x4 a, in Matrix4x4 b)
        {
            return Mathf.Abs(a.m00 - b.m00) > kTransformCompareEpsilon || Mathf.Abs(a.m01 - b.m01) > kTransformCompareEpsilon ||
                   Mathf.Abs(a.m02 - b.m02) > kTransformCompareEpsilon || Mathf.Abs(a.m03 - b.m03) > kTransformCompareEpsilon ||
                   Mathf.Abs(a.m10 - b.m10) > kTransformCompareEpsilon || Mathf.Abs(a.m11 - b.m11) > kTransformCompareEpsilon ||
                   Mathf.Abs(a.m12 - b.m12) > kTransformCompareEpsilon || Mathf.Abs(a.m13 - b.m13) > kTransformCompareEpsilon ||
                   Mathf.Abs(a.m20 - b.m20) > kTransformCompareEpsilon || Mathf.Abs(a.m21 - b.m21) > kTransformCompareEpsilon ||
                   Mathf.Abs(a.m22 - b.m22) > kTransformCompareEpsilon || Mathf.Abs(a.m23 - b.m23) > kTransformCompareEpsilon;
        }

        void UpdateEntry(SkinnedEntry entry)
        {
            SkinnedMeshRenderer smr = entry.renderer;
            if (!smr.forceRenderingOff)
                smr.forceRenderingOff = true;

            Matrix4x4 objectToWorld = smr.transform.localToWorldMatrix;
            Matrix4x4 worldToLocal = smr.transform.worldToLocalMatrix;
            Matrix4x4 prevObjectToWorld = entry.initialized ? entry.prevObjectToWorld : objectToWorld;

            entry.boneOffset = m_SkinMatrices.Count;
            Transform[] bones = smr.bones;
            Matrix4x4[] bindposes = entry.template.bindposes;
            int boneCount = bones != null && bindposes != null ? Math.Min(bones.Length, bindposes.Length) : 0;
            entry.boneCount = boneCount;

            bool bonesChanged = !entry.initialized || entry.prevBoneMatrices == null || entry.prevBoneMatrices.Length != boneCount;
            if (entry.prevBoneMatrices == null || entry.prevBoneMatrices.Length != boneCount)
                entry.prevBoneMatrices = boneCount > 0 ? new SkinMatrix[boneCount] : Array.Empty<SkinMatrix>();

            for (int b = 0; b < boneCount; b++)
            {
                Transform bone = bones[b];
                Matrix4x4 m = bone != null ? worldToLocal * bone.localToWorldMatrix * bindposes[b] : Matrix4x4.identity;
                var sm = new SkinMatrix
                {
                    row0 = m.GetRow(0),
                    row1 = m.GetRow(1),
                    row2 = m.GetRow(2)
                };
                if (!bonesChanged && SkinMatricesDiffer(in sm, in entry.prevBoneMatrices[b]))
                    bonesChanged = true;
                entry.prevBoneMatrices[b] = sm;
                m_SkinMatrices.Add(sm);
            }

            bool transformChanged = !entry.initialized || TransformsDiffer(in objectToWorld, in entry.prevObjectToWorld);
            bool shadowModeChanged = !entry.initialized || smr.shadowCastingMode != entry.prevShadowCastingMode;
            bool poseChanged = !entry.initialized || bonesChanged;
            if (poseChanged)
            {
                entry.poseVersion++;
                m_SkinMatricesDirty = true;
            }

            bool settleVelocityPages = !poseChanged && entry.prevPoseChanged;
            bool settleVelocityTransform = !transformChanged && entry.prevTransformChanged;
            entry.needsClusterSkin = poseChanged || settleVelocityPages;
            entry.writeBothSlots = !entry.initialized || settleVelocityPages;

            if (poseChanged || transformChanged || shadowModeChanged || settleVelocityTransform)
            {
                Bounds worldBounds = smr.bounds;
                Vector3 localCenter;
                float localRadius;
                if (worldBounds.extents.sqrMagnitude > 1e-8f)
                {
                    localCenter = worldToLocal.MultiplyPoint3x4(worldBounds.center);
                    Vector3 ex = worldToLocal.MultiplyVector(new Vector3(worldBounds.extents.x, 0f, 0f));
                    Vector3 ey = worldToLocal.MultiplyVector(new Vector3(0f, worldBounds.extents.y, 0f));
                    Vector3 ez = worldToLocal.MultiplyVector(new Vector3(0f, 0f, worldBounds.extents.z));
                    Vector3 localExtents = new Vector3(
                        Mathf.Abs(ex.x) + Mathf.Abs(ey.x) + Mathf.Abs(ez.x),
                        Mathf.Abs(ex.y) + Mathf.Abs(ey.y) + Mathf.Abs(ez.y),
                        Mathf.Abs(ex.z) + Mathf.Abs(ey.z) + Mathf.Abs(ez.z));
                    localRadius = Mathf.Max(localExtents.magnitude * 1.15f + 0.05f, 0.05f);
                }
                else
                {
                    localCenter = entry.template.restBounds.center;
                    localRadius = Mathf.Max(entry.template.restBounds.extents.magnitude * 1.15f + 0.05f, 0.05f);
                }

                if (poseChanged)
                {
                    float span = Mathf.Max(localRadius * 2f, 0.01f);
                    entry.positionExp = Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(span / 32768f, 2f)), -20, 10);
                    m_Geometry.UpdateDynamicBounds(entry.resource, localCenter, localRadius);
                    if (entry.initialized)
                        m_Geometry.SwapDynamicPages(entry.resource);
                }

                bool shadowsOnly = smr.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
                bool castShadows = smr.shadowCastingMode != ShadowCastingMode.Off;
                uint flags = GpuFlags.InstanceEnabled | GpuFlags.InstanceResident | GpuFlags.InstanceSkinned
                    | (castShadows ? GpuFlags.InstanceShadows : 0u)
                    | (shadowsOnly ? GpuFlags.InstanceShadowsOnly : 0u)
                    | ((uint)(smr.gameObject.layer & 31) << GpuFlags.InstanceLayerShift);

                var writeParams = new InstanceWriteParams
                {
                    boundsCenter = localCenter,
                    boundsRadius = localRadius,
                    displacementRadius = 0f,
                    meshIndex = (uint)entry.resource.meshIndex,
                    materialOffset = (uint)entry.materialOffset,
                    flags = flags,
                    voxelDistance = 0f,
                    assembly = false
                };

                GpuInstance gpuInst = InstanceWriter.Build(in objectToWorld, in prevObjectToWorld, in writeParams);
                bool invalidateShadows = poseChanged || transformChanged || shadowModeChanged;
                m_Scene.UpdateDynamicInstance(entry.gpuInstance, in gpuInst, invalidateShadows: invalidateShadows);
            }

            entry.prevObjectToWorld = objectToWorld;
            entry.prevShadowCastingMode = smr.shadowCastingMode;
            entry.prevPoseChanged = poseChanged;
            entry.prevTransformChanged = transformChanged;
        }

        void RemoveEntry(SkinnedEntry entry)
        {
            if (entry.renderer != null)
                entry.renderer.forceRenderingOff = false;
            if (entry.gpuInstance >= 0)
            {
                m_Scene.FreeDynamicInstance(entry.gpuInstance, entry.materialOffset, entry.materialSlots);
                entry.gpuInstance = -1;
            }
            if (entry.resource != null)
            {
                m_Geometry.ReleaseDynamicResource(entry.resource);
                entry.resource = null;
            }
            if (entry.template != null)
            {
                entry.template.refCount--;
                if (entry.template.refCount <= 0)
                {
                    m_Templates.Remove(entry.template.mesh);
                    entry.template.Dispose();
                }
                entry.template = null;
            }
            m_TopologyVersion++;
        }

        void ReleaseAllEntries()
        {
            foreach (var entry in m_Entries.Values)
                RemoveEntry(entry);
            m_Entries.Clear();
            m_Active.Clear();
        }

        SkinnedMeshTemplate GetOrCreateTemplate(Mesh mesh)
        {
            if (m_Templates.TryGetValue(mesh, out SkinnedMeshTemplate existing))
                return existing;

#if UNITY_EDITOR
            try
            {
                using Mesh.MeshDataArray dataArray = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh);
                SkinnedMeshTemplate built = BuildTemplateFromMeshData(mesh, dataArray[0]);
                if (built != null)
                {
                    m_Templates.Add(mesh, built);
                    return built;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP SkinnedMeshSystem: failed to build clusters for '{mesh.name}': {e.Message}");
            }
            m_FailedMeshes.Add(mesh);
            return null;
#else
            if (mesh.isReadable)
            {
                try
                {
                    using Mesh.MeshDataArray dataArray = Mesh.AcquireReadOnlyMeshData(mesh);
                    SkinnedMeshTemplate built = BuildTemplateFromMeshData(mesh, dataArray[0]);
                    if (built != null)
                    {
                        m_Templates.Add(mesh, built);
                        return built;
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"GRRP SkinnedMeshSystem: failed to build clusters for '{mesh.name}': {e.Message}");
                }
                m_FailedMeshes.Add(mesh);
                return null;
            }

            if (!m_PendingReadbacks.ContainsKey(mesh))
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
                var vbufs = new GraphicsBuffer[streamCount];
                for (int i = 0; i < streamCount; i++)
                {
                    vbufs[i] = mesh.GetVertexBuffer(i);
                    if (vbufs[i] == null)
                    {
                        for (int j = 0; j < i; j++)
                            vbufs[j]?.Dispose();
                        m_FailedMeshes.Add(mesh);
                        return;
                    }
                }
                GraphicsBuffer ibuf = mesh.GetIndexBuffer();
                if (ibuf == null)
                {
                    for (int i = 0; i < streamCount; i++)
                        vbufs[i]?.Dispose();
                    m_FailedMeshes.Add(mesh);
                    return;
                }
                m_PendingReadbacks.Add(mesh, new PendingReadback(mesh, vbufs, ibuf));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GRRP SkinnedMeshSystem: GPU readback failed for '{mesh.name}': {e.Message}");
                m_FailedMeshes.Add(mesh);
            }
        }

        static SkinnedMeshTemplate BuildTemplateFromMeshData(Mesh mesh, Mesh.MeshData source)
        {
            int vertexCount = source.vertexCount;
            if (vertexCount <= 0)
                return null;

            var positions = new Vector3[vertexCount];
            using (var posNative = new NativeArray<Vector3>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
            {
                source.GetVertices(posNative);
                posNative.CopyTo(positions);
            }

            Vector3[] normals = null;
            if (source.HasVertexAttribute(VertexAttribute.Normal))
            {
                normals = new Vector3[vertexCount];
                using var normNative = new NativeArray<Vector3>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                source.GetNormals(normNative);
                normNative.CopyTo(normals);
            }

            Vector2[] uvs = null;
            if (source.HasVertexAttribute(VertexAttribute.TexCoord0))
            {
                uvs = new Vector2[vertexCount];
                using var uvNative = new NativeArray<Vector2>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                source.GetUVs(0, uvNative);
                uvNative.CopyTo(uvs);
            }

            Color32[] colors = null;
            if (source.HasVertexAttribute(VertexAttribute.Color))
            {
                colors = new Color32[vertexCount];
                using var colNative = new NativeArray<Color32>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                source.GetColors(colNative);
                colNative.CopyTo(colors);
            }

            var restVertices = new SkinnedRestVertex[vertexCount];
            bool hasColors = InitRestBase(restVertices, positions, normals, uvs, colors);

            bool filledWeights = TryFillBoneWeightsFromMesh(mesh, restVertices);
            if (!filledWeights)
                FillBoneWeightsFromMeshData(source, restVertices);

            int submeshCount = source.subMeshCount;
            var submeshTris = new int[submeshCount][];
            for (int s = 0; s < submeshCount; s++)
            {
                SubMeshDescriptor desc = source.GetSubMesh(s);
                if (desc.topology != MeshTopology.Triangles || desc.indexCount < 3)
                    continue;
                using var sub = new NativeArray<int>(desc.indexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                source.GetIndices(sub, s, true);
                submeshTris[s] = sub.ToArray();
            }

            return BuildClusters(mesh, restVertices, uvs, hasColors, submeshCount, submeshTris);
        }

        static unsafe SkinnedMeshTemplate BuildTemplateFromGpuReadback(Mesh mesh, PendingReadback pending)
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

            var positions = new Vector3[vertexCount];
            Vector3[] normals = mesh.HasVertexAttribute(VertexAttribute.Normal) ? new Vector3[vertexCount] : null;
            Vector2[] uvs = mesh.HasVertexAttribute(VertexAttribute.TexCoord0) ? new Vector2[vertexCount] : null;
            Color32[] colors = mesh.HasVertexAttribute(VertexAttribute.Color) ? new Color32[vertexCount] : null;

            ReadVector3Attribute(mesh, VertexAttribute.Position, streams, strides, positions);
            if (normals != null)
                ReadVector3Attribute(mesh, VertexAttribute.Normal, streams, strides, normals);
            if (uvs != null)
                ReadVector2Attribute(mesh, VertexAttribute.TexCoord0, streams, strides, uvs);
            if (colors != null)
                ReadColorAttribute(mesh, VertexAttribute.Color, streams, strides, colors);

            var restVertices = new SkinnedRestVertex[vertexCount];
            bool hasColors = InitRestBase(restVertices, positions, normals, uvs, colors);

            if (!TryFillBoneWeightsFromMesh(mesh, restVertices))
                ReadBoneWeightsFromStreams(mesh, streams, strides, restVertices);

            NativeArray<byte> indexBytes = pending.indexRequest.GetData<byte>();
            bool is32Bit = mesh.indexFormat == IndexFormat.UInt32;
            byte* indexPtr = (byte*)indexBytes.GetUnsafeReadOnlyPtr();
            int submeshCount = mesh.subMeshCount;
            var submeshTris = new int[submeshCount][];
            for (int s = 0; s < submeshCount; s++)
            {
                SubMeshDescriptor desc = mesh.GetSubMesh(s);
                if (desc.topology != MeshTopology.Triangles || desc.indexCount < 3)
                    continue;
                var tris = new int[desc.indexCount];
                int baseV = desc.baseVertex;
                int start = desc.indexStart;
                if (is32Bit)
                {
                    uint* p = (uint*)indexPtr + start;
                    for (int k = 0; k < desc.indexCount; k++)
                        tris[k] = (int)p[k] + baseV;
                }
                else
                {
                    ushort* p = (ushort*)indexPtr + start;
                    for (int k = 0; k < desc.indexCount; k++)
                        tris[k] = p[k] + baseV;
                }
                submeshTris[s] = tris;
            }

            return BuildClusters(mesh, restVertices, uvs, hasColors, submeshCount, submeshTris);
        }

        static bool InitRestBase(SkinnedRestVertex[] restVertices, Vector3[] positions, Vector3[] normals, Vector2[] uvs, Color32[] colors)
        {
            int vertexCount = restVertices.Length;
            bool hasNormals = normals != null && normals.Length == vertexCount;
            bool hasUvs = uvs != null && uvs.Length == vertexCount;
            bool hasColors = false;
            if (colors != null && colors.Length == vertexCount)
            {
                for (int i = 0; i < vertexCount; i++)
                {
                    Color32 c = colors[i];
                    if (c.r != 255 || c.g != 255 || c.b != 255 || c.a != 255)
                    {
                        hasColors = true;
                        break;
                    }
                }
            }

            for (int i = 0; i < vertexCount; i++)
            {
                uint packedColor = 0xFFFFFFFFu;
                if (hasColors)
                {
                    Color32 c = colors[i];
                    packedColor = c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24);
                }

                restVertices[i] = new SkinnedRestVertex
                {
                    position = positions[i],
                    color = packedColor,
                    normal = hasNormals ? normals[i] : Vector3.up,
                    packedUV = hasUvs ? RayTracingGeometry.PackTexcoord(uvs[i]) : 0u,
                    weight0 = 1f
                };
            }
            return hasColors;
        }

        static bool TryFillBoneWeightsFromMesh(Mesh mesh, SkinnedRestVertex[] restVertices)
        {
            try
            {
                NativeArray<byte> bonesPerVertex = mesh.GetBonesPerVertex();
                NativeArray<BoneWeight1> allWeights = mesh.GetAllBoneWeights();
                if (!bonesPerVertex.IsCreated || bonesPerVertex.Length != restVertices.Length || !allWeights.IsCreated || allWeights.Length == 0)
                    return false;

                int cursor = 0;
                for (int i = 0; i < restVertices.Length; i++)
                {
                    int count = bonesPerVertex[i];
                    uint b0 = 0, b1 = 0, b2 = 0, b3 = 0;
                    float w0 = 0f, w1 = 0f, w2 = 0f, w3 = 0f;
                    int take = Math.Min(count, 4);
                    for (int k = 0; k < take; k++)
                    {
                        BoneWeight1 bw = allWeights[cursor + k];
                        if (k == 0) { b0 = (uint)bw.boneIndex; w0 = bw.weight; }
                        else if (k == 1) { b1 = (uint)bw.boneIndex; w1 = bw.weight; }
                        else if (k == 2) { b2 = (uint)bw.boneIndex; w2 = bw.weight; }
                        else { b3 = (uint)bw.boneIndex; w3 = bw.weight; }
                    }
                    cursor += count;
                    NormalizeWeights(ref restVertices[i], b0, b1, b2, b3, w0, w1, w2, w3);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        static unsafe void FillBoneWeightsFromMeshData(Mesh.MeshData source, SkinnedRestVertex[] restVertices)
        {
            if (!source.HasVertexAttribute(VertexAttribute.BlendWeight) || !source.HasVertexAttribute(VertexAttribute.BlendIndices))
                return;

            int wStream = source.GetVertexAttributeStream(VertexAttribute.BlendWeight);
            int iStream = source.GetVertexAttributeStream(VertexAttribute.BlendIndices);
            int wOffset = source.GetVertexAttributeOffset(VertexAttribute.BlendWeight);
            int iOffset = source.GetVertexAttributeOffset(VertexAttribute.BlendIndices);
            VertexAttributeFormat wFmt = source.GetVertexAttributeFormat(VertexAttribute.BlendWeight);
            VertexAttributeFormat iFmt = source.GetVertexAttributeFormat(VertexAttribute.BlendIndices);
            int wDim = source.GetVertexAttributeDimension(VertexAttribute.BlendWeight);
            int iDim = source.GetVertexAttributeDimension(VertexAttribute.BlendIndices);
            int wStride = source.GetVertexBufferStride(wStream);
            int iStride = source.GetVertexBufferStride(iStream);
            byte* wBase = (byte*)source.GetVertexData<byte>(wStream).GetUnsafeReadOnlyPtr();
            byte* iBase = (byte*)source.GetVertexData<byte>(iStream).GetUnsafeReadOnlyPtr();

            for (int v = 0; v < restVertices.Length; v++)
            {
                Vector4 w = DecodeFloat4(wBase + v * wStride + wOffset, wFmt, wDim);
                DecodeUInt4(iBase + v * iStride + iOffset, iFmt, iDim, out uint b0, out uint b1, out uint b2, out uint b3);
                NormalizeWeights(ref restVertices[v], b0, b1, b2, b3, w.x, w.y, w.z, w.w);
            }
        }

        static unsafe void ReadBoneWeightsFromStreams(Mesh mesh, NativeArray<byte>[] streams, int[] strides, SkinnedRestVertex[] restVertices)
        {
            if (!mesh.HasVertexAttribute(VertexAttribute.BlendWeight) || !mesh.HasVertexAttribute(VertexAttribute.BlendIndices))
                return;

            int wStream = mesh.GetVertexAttributeStream(VertexAttribute.BlendWeight);
            int iStream = mesh.GetVertexAttributeStream(VertexAttribute.BlendIndices);
            int wOffset = mesh.GetVertexAttributeOffset(VertexAttribute.BlendWeight);
            int iOffset = mesh.GetVertexAttributeOffset(VertexAttribute.BlendIndices);
            VertexAttributeFormat wFmt = mesh.GetVertexAttributeFormat(VertexAttribute.BlendWeight);
            VertexAttributeFormat iFmt = mesh.GetVertexAttributeFormat(VertexAttribute.BlendIndices);
            int wDim = mesh.GetVertexAttributeDimension(VertexAttribute.BlendWeight);
            int iDim = mesh.GetVertexAttributeDimension(VertexAttribute.BlendIndices);
            byte* wBase = (byte*)streams[wStream].GetUnsafeReadOnlyPtr();
            byte* iBase = (byte*)streams[iStream].GetUnsafeReadOnlyPtr();

            for (int v = 0; v < restVertices.Length; v++)
            {
                Vector4 w = DecodeFloat4(wBase + v * strides[wStream] + wOffset, wFmt, wDim);
                DecodeUInt4(iBase + v * strides[iStream] + iOffset, iFmt, iDim, out uint b0, out uint b1, out uint b2, out uint b3);
                NormalizeWeights(ref restVertices[v], b0, b1, b2, b3, w.x, w.y, w.z, w.w);
            }
        }

        static unsafe void ReadVector3Attribute(Mesh mesh, VertexAttribute attr, NativeArray<byte>[] streams, int[] strides, Vector3[] dst)
        {
            int s = mesh.GetVertexAttributeStream(attr);
            int offset = mesh.GetVertexAttributeOffset(attr);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(attr);
            int dim = mesh.GetVertexAttributeDimension(attr);
            byte* ptr = (byte*)streams[s].GetUnsafeReadOnlyPtr();
            int stride = strides[s];
            for (int v = 0; v < dst.Length; v++)
            {
                Vector4 val = DecodeFloat4(ptr + v * stride + offset, fmt, dim);
                dst[v] = new Vector3(val.x, val.y, val.z);
            }
        }

        static unsafe void ReadVector2Attribute(Mesh mesh, VertexAttribute attr, NativeArray<byte>[] streams, int[] strides, Vector2[] dst)
        {
            int s = mesh.GetVertexAttributeStream(attr);
            int offset = mesh.GetVertexAttributeOffset(attr);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(attr);
            int dim = mesh.GetVertexAttributeDimension(attr);
            byte* ptr = (byte*)streams[s].GetUnsafeReadOnlyPtr();
            int stride = strides[s];
            for (int v = 0; v < dst.Length; v++)
            {
                Vector4 val = DecodeFloat4(ptr + v * stride + offset, fmt, dim);
                dst[v] = new Vector2(val.x, val.y);
            }
        }

        static unsafe void ReadColorAttribute(Mesh mesh, VertexAttribute attr, NativeArray<byte>[] streams, int[] strides, Color32[] dst)
        {
            int s = mesh.GetVertexAttributeStream(attr);
            int offset = mesh.GetVertexAttributeOffset(attr);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(attr);
            int dim = mesh.GetVertexAttributeDimension(attr);
            byte* ptr = (byte*)streams[s].GetUnsafeReadOnlyPtr();
            int stride = strides[s];
            for (int v = 0; v < dst.Length; v++)
            {
                Vector4 val = DecodeFloat4(ptr + v * stride + offset, fmt, dim);
                dst[v] = new Color32(
                    (byte)Mathf.Clamp(Mathf.RoundToInt(val.x * 255f), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(val.y * 255f), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(val.z * 255f), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt((dim >= 4 ? val.w : 1f) * 255f), 0, 255));
            }
        }

        static unsafe Vector4 DecodeFloat4(byte* p, VertexAttributeFormat fmt, int dim)
        {
            float c0 = 0f, c1 = 0f, c2 = 0f, c3 = 0f;
            switch (fmt)
            {
                case VertexAttributeFormat.Float32:
                    float* fp = (float*)p;
                    if (dim > 0) c0 = fp[0];
                    if (dim > 1) c1 = fp[1];
                    if (dim > 2) c2 = fp[2];
                    if (dim > 3) c3 = fp[3];
                    break;
                case VertexAttributeFormat.Float16:
                    ushort* hp = (ushort*)p;
                    if (dim > 0) c0 = Mathf.HalfToFloat(hp[0]);
                    if (dim > 1) c1 = Mathf.HalfToFloat(hp[1]);
                    if (dim > 2) c2 = Mathf.HalfToFloat(hp[2]);
                    if (dim > 3) c3 = Mathf.HalfToFloat(hp[3]);
                    break;
                case VertexAttributeFormat.UNorm8:
                    if (dim > 0) c0 = p[0] / 255f;
                    if (dim > 1) c1 = p[1] / 255f;
                    if (dim > 2) c2 = p[2] / 255f;
                    if (dim > 3) c3 = p[3] / 255f;
                    break;
                case VertexAttributeFormat.SNorm8:
                    sbyte* sp8 = (sbyte*)p;
                    if (dim > 0) c0 = Mathf.Max(sp8[0] / 127f, -1f);
                    if (dim > 1) c1 = Mathf.Max(sp8[1] / 127f, -1f);
                    if (dim > 2) c2 = Mathf.Max(sp8[2] / 127f, -1f);
                    if (dim > 3) c3 = Mathf.Max(sp8[3] / 127f, -1f);
                    break;
                case VertexAttributeFormat.UNorm16:
                    ushort* up16 = (ushort*)p;
                    if (dim > 0) c0 = up16[0] / 65535f;
                    if (dim > 1) c1 = up16[1] / 65535f;
                    if (dim > 2) c2 = up16[2] / 65535f;
                    if (dim > 3) c3 = up16[3] / 65535f;
                    break;
                case VertexAttributeFormat.SNorm16:
                    short* sp16 = (short*)p;
                    if (dim > 0) c0 = Mathf.Max(sp16[0] / 32767f, -1f);
                    if (dim > 1) c1 = Mathf.Max(sp16[1] / 32767f, -1f);
                    if (dim > 2) c2 = Mathf.Max(sp16[2] / 32767f, -1f);
                    if (dim > 3) c3 = Mathf.Max(sp16[3] / 32767f, -1f);
                    break;
            }
            return new Vector4(c0, c1, c2, c3);
        }

        static unsafe void DecodeUInt4(byte* p, VertexAttributeFormat fmt, int dim, out uint b0, out uint b1, out uint b2, out uint b3)
        {
            b0 = b1 = b2 = b3 = 0u;
            switch (fmt)
            {
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    uint* u32 = (uint*)p;
                    if (dim > 0) b0 = u32[0];
                    if (dim > 1) b1 = u32[1];
                    if (dim > 2) b2 = u32[2];
                    if (dim > 3) b3 = u32[3];
                    break;
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    ushort* u16 = (ushort*)p;
                    if (dim > 0) b0 = u16[0];
                    if (dim > 1) b1 = u16[1];
                    if (dim > 2) b2 = u16[2];
                    if (dim > 3) b3 = u16[3];
                    break;
                case VertexAttributeFormat.UInt8:
                case VertexAttributeFormat.SInt8:
                    if (dim > 0) b0 = p[0];
                    if (dim > 1) b1 = p[1];
                    if (dim > 2) b2 = p[2];
                    if (dim > 3) b3 = p[3];
                    break;
            }
        }

        static void NormalizeWeights(ref SkinnedRestVertex v, uint b0, uint b1, uint b2, uint b3, float w0, float w1, float w2, float w3)
        {
            float sum = w0 + w1 + w2 + w3;
            if (sum > 1e-6f)
            {
                float inv = 1f / sum;
                v.bone0 = b0; v.bone1 = b1; v.bone2 = b2; v.bone3 = b3;
                v.weight0 = w0 * inv; v.weight1 = w1 * inv; v.weight2 = w2 * inv; v.weight3 = w3 * inv;
            }
            else
            {
                v.bone0 = 0; v.bone1 = 0; v.bone2 = 0; v.bone3 = 0;
                v.weight0 = 1f; v.weight1 = 0f; v.weight2 = 0f; v.weight3 = 0f;
            }
        }

        static SkinnedMeshTemplate BuildClusters(Mesh mesh, SkinnedRestVertex[] restVertices, Vector2[] uvs,
            bool hasColors, int submeshCount, int[][] submeshTris)
        {
            int vertexCount = restVertices.Length;
            bool hasUvs = uvs != null && uvs.Length == vertexCount;
            Matrix4x4[] bindposes = mesh.bindposes;

            var clusterMetas = new List<SkinnedClusterMeta>();
            var gpuClusters = new List<GpuCluster>();
            var clusterVerts = new List<Vector2Int>();
            var pages = new List<uint[]>();
            uint[] currentPage = new uint[GeometryFormat.PageSize / 4];
            pages.Add(currentPage);
            int pageIndex = 0;
            int pageCursor = 0;

            int vertBytes = hasColors ? 16 : 12;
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
                clusterMetas.Add(new SkinnedClusterMeta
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

                gpuClusters.Add(new GpuCluster
                {
                    center = mesh.bounds.center,
                    radius = Mathf.Max(mesh.bounds.extents.magnitude, 0.05f),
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
                int[] tris = submeshTris[s];
                if (tris == null || tris.Length < 3)
                    continue;

                stamp++;
                localVerts.Clear();
                localTris.Clear();

                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int i0 = tris[t];
                    int i1 = tris[t + 1];
                    int i2 = tris[t + 2];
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
            Bounds restBounds = mesh.bounds;
            float restRadius = Mathf.Max(restBounds.extents.magnitude, 0.05f);

            int cIdx = 0;
            while (cIdx < gpuClusters.Count)
            {
                uint groupPage = gpuClusters[cIdx].page;
                int start = cIdx;
                while (cIdx < gpuClusters.Count && cIdx - start < kClustersPerGroup && gpuClusters[cIdx].page == groupPage)
                    cIdx++;

                int groupIndex = groups.Count;
                groups.Add(new GpuGroup
                {
                    center = restBounds.center,
                    radius = restRadius,
                    error = kLeafNodeError,
                    clusterStart = (uint)start,
                    clusterCount = (uint)(cIdx - start),
                    pageAndDepth = groupPage
                });
                nodes.Add(new GpuNode
                {
                    center = restBounds.center,
                    radius = restRadius,
                    error = kLeafNodeError,
                    childOffset = 0,
                    childCount = 0,
                    group = groupIndex
                });
            }

            var restVertexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, restVertices.Length, Marshal.SizeOf<SkinnedRestVertex>())
            {
                name = "GRRP Skinned Rest Vertices"
            };
            restVertexBuffer.SetData(restVertices);

            var clusterMetaBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusterMetas.Count, Marshal.SizeOf<SkinnedClusterMeta>())
            {
                name = "GRRP Skinned Cluster Metas"
            };
            clusterMetaBuffer.SetData(clusterMetas);

            var clusterVertBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, clusterVerts.Count, 8)
            {
                name = "GRRP Skinned Cluster Verts"
            };
            clusterVertBuffer.SetData(clusterVerts);

            var rtSubmeshStart = new int[submeshCount];
            var rtSubmeshCount = new int[submeshCount];
            int totalRtIndices = 0;
            for (int s = 0; s < submeshCount; s++)
            {
                int[] src = submeshTris[s];
                int count = src != null ? src.Length - (src.Length % kIndicesPerTriangle) : 0;
                rtSubmeshStart[s] = totalRtIndices;
                rtSubmeshCount[s] = count;
                totalRtIndices += count;
            }
            var rtIndices = totalRtIndices > 0 ? new uint[totalRtIndices] : Array.Empty<uint>();
            for (int s = 0; s < submeshCount; s++)
            {
                int[] src = submeshTris[s];
                int start = rtSubmeshStart[s];
                int count = rtSubmeshCount[s];
                for (int i = 0; i < count; i++)
                    rtIndices[start + i] = (uint)Mathf.Clamp(src[i], 0, vertexCount - 1);
            }

            return new SkinnedMeshTemplate(
                mesh, submeshCount, gpuClusters.Count, pages.Count,
                vertexCount, rtSubmeshStart, rtSubmeshCount, rtIndices,
                bindposes, restBounds, nodes.ToArray(), groups.ToArray(),
                gpuClusters.ToArray(), pages.ToArray(),
                restVertexBuffer, clusterMetaBuffer, clusterVertBuffer);
        }

        public void Dispose()
        {
            ReleaseAllEntries();
            foreach (var pending in m_PendingReadbacks.Values)
                pending.Dispose();
            m_PendingReadbacks.Clear();
            foreach (var template in m_Templates.Values)
                template.Dispose();
            m_Templates.Clear();
            m_FailedMeshes.Clear();
            m_SkinMatrixBuffer?.Release();
            m_SkinMatrixBuffer = null;
        }
    }
}
