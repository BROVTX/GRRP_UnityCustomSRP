using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    struct PathTracingDispatchArgs
    {
        public Vector4 params0;
        public Vector4 params1;
        public uint spp;
        public uint maxBounces;
        public uint rrStartBounce;
        public uint flags;
        public uint frameIndex;
        public uint debugView;
        public uint punctualCount;
        public uint hasSun;
        public Vector4 shadowParams;
        public Vector4 preTraceParams;
        public bool writeRR;
        public bool denoiseActive;
        public bool sunShadowActive;
        public bool needPrimaryBuffers;
        public bool preTraceActive;
        public RenderTexture colorTarget;
        public RenderTexture rawDiff;
        public RenderTexture rawSpec;
        public RenderTexture rawShadow;
        public RenderTexture temporalGuide;
        public RenderTexture primaryDiff;
        public RenderTexture primarySpec;
        public RenderTexture rrDiffuseAlbedo;
        public RenderTexture rrSpecularAlbedo;
        public RenderTexture rrNormalRoughness;
        public RenderTexture rrSpecularHitDist;
        public RenderTexture dummyRGBA;
        public RenderTexture dummyRG;
    }

    // Hardware ray tracing view of the GRRP scene, shared by all cameras. Supports either prebaked
    // fallback proxies (Proxies mode) or direct source meshes (SourceMeshes mode), and seamlessly
    // routes between GRRP's Native DirectX 12 (DXR 1.2 + SER + BLAS Compaction + Refit) backend
    // and Unity's built-in DXR 1.1 RayTracingAccelerationStructure without call-site branching.
    sealed class RayTracingScene : IDisposable
    {
        public const uint MaskGI = 1u;
        public const uint MaskShadow = 2u;
        public const uint MaskAll = 0xFFu;

        public const uint FlagTwoSided = 1u;
        public const uint FlagFoliage = 2u;
        public const uint FlagMasked = 4u;
        public const uint FlagGITwoSided = 8u;

        public const int PositionStrideBytes = 12;
        public const float MinProjectionScale = 0.01f;

        const int kIdleUnityBridgeReleaseFrames = 30;
        const int kStaticTlasReoptimizeFrames = 120;
        const int kInvalidFrame = -1000;
        const int kIndicesPerTriangle = 3;
        const int kPositionStrideBytes = PositionStrideBytes;
        const int kGpuGeometryStrideBytes = 112;
        const int kMaterialSlotStrideBytes = 64;
        const int kPunctualLightStrideBytes = 96;
        const int kTerrainStrideBytes = 48;
        const int kNativeRayStrideBytes = 48;
        const int kNativeHitStrideBytes = 16;
        const uint kUintStrideBytes = 4u;
        const uint kFloat4StrideBytes = 16u;
        const int kComputeGroupSize = 8;
        const uint kFrameIndexCycle = 1024u;
        const int kMinNativeInstanceUploadCapacity = 64;
        const int kMinNativeTransformUploadCapacity = 32;
        const int kMinPoolArrayCapacity = 1024;
        const int kMinGpuBufferElements = 2;
        const int kNativeBlasPruneMultiplier = 4;
        const int kNativeBlasPruneSlack = 64;
        const int kRuntimeGeometryPruneMultiplier = 2;
        const int kRuntimeGeometryPruneSlack = 32;
        const int kPoolResetMultiplier = 2;
        const int kPoolResetSlack = 16;
        const float kDefaultSpecular = 0.5f;
        const float kDefaultRoughness = 0.5f;
        const float kMatrixCompareEpsilon = 1e-6f;

        [StructLayout(LayoutKind.Sequential)]
        struct GpuGeometry
        {
            public uint indexOffset, vertexOffset, materialSlot, flags;
            public Vector4 albedo, emission, albedoST, pbr, giDiffuse, giEmission;
        }

        struct PoolRange
        {
            public int index, vertex, vertexCount;
        }

        readonly struct GroupKey : IEquatable<GroupKey>
        {
            public readonly RayTracingGeometry geometry;
            public readonly int submesh, record;
            public readonly uint mask;

            public GroupKey(RayTracingGeometry geometry, int submesh, int record, uint mask)
            {
                this.geometry = geometry;
                this.submesh = submesh;
                this.record = record;
                this.mask = mask;
            }

            public bool Equals(GroupKey other) => geometry == other.geometry && submesh == other.submesh && record == other.record && mask == other.mask;
            public override bool Equals(object obj) => obj is GroupKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(geometry != null ? geometry.GetInstanceID() : 0, submesh, record, mask);
        }

        readonly struct NativeBlasKey : IEquatable<NativeBlasKey>
        {
            public readonly RayTracingGeometry geometry;
            public readonly int submesh;
            public readonly bool masked;

            public NativeBlasKey(RayTracingGeometry geometry, int submesh, bool masked)
            {
                this.geometry = geometry;
                this.submesh = submesh;
                this.masked = masked;
            }

            public bool Equals(NativeBlasKey other) => geometry == other.geometry && submesh == other.submesh && masked == other.masked;
            public override bool Equals(object obj) => obj is NativeBlasKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(geometry != null ? geometry.GetInstanceID() : 0, submesh, masked);
        }

        struct NativeBlasInfo
        {
            public uint handle;
            public bool updatable;
        }

        readonly struct NativeSkinnedBlasKey : IEquatable<NativeSkinnedBlasKey>
        {
            public readonly int rendererId;
            public readonly int submesh;
            public readonly bool masked;

            public NativeSkinnedBlasKey(int rendererId, int submesh, bool masked)
            {
                this.rendererId = rendererId;
                this.submesh = submesh;
                this.masked = masked;
            }

            public bool Equals(NativeSkinnedBlasKey other) => rendererId == other.rendererId && submesh == other.submesh && masked == other.masked;
            public override bool Equals(object obj) => obj is NativeSkinnedBlasKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(rendererId, submesh, masked);
        }

        struct NativeSkinnedBlasInfo
        {
            public uint handle;
            public IntPtr vertexBuffer;
            public uint vertexByteOffset;
            public uint vertexCount;
            public IntPtr indexBuffer;
            public uint indexByteOffset;
            public uint indexCount;
            public bool updatable;
        }

        struct SkinnedRtSubmesh
        {
            public int submesh;
            public bool masked;
            public uint blasHandle;
            public int tlasInstanceIndex;
            public uint tlasMask;
            public uint tlasFlags;
            public uint tlasInstanceId;
            public int indexOffset;
            public int indexCount;
        }

        sealed class SkinnedRtInstanceState
        {
            public int rendererId;
            public Mesh mesh;
            public GraphicsBuffer restVertexBuffer;
            public int vertexCount;
            public int positionOffset;
            public int attributeOffset;
            public bool castShadows;
            public int lastPoseVersion;
            public Matrix4x4 lastLocalToWorld;
            public readonly List<SkinnedRtSubmesh> submeshes = new List<SkinnedRtSubmesh>();
        }

        struct NativeDynamicBinding
        {
            public int instanceIndex;
            public uint mask;
            public uint flags;
            public uint instanceId;
        }

        struct CachedInstanceEntry
        {
            public EntityId id;
            public RayTracingGeometry geometry;
            public int submesh;
            public int record;
            public uint mask;
            public uint instanceId;
            public Matrix4x4 localToWorld;
        }

        static readonly RayTracingSettings s_DefaultSettings = new RayTracingSettings();
        static readonly int[] s_BaseTextureIds = { ShaderIDs.MatBaseMap, ShaderIDs.MatBaseColorMap, ShaderIDs.MatMainTex };

        static readonly int s_BVHDebugOutput = Shader.PropertyToID("_GRRPBVHDebugOutput");
        static readonly int s_BVHDebugParams = Shader.PropertyToID("_GRRPBVHDebugParams");
        static readonly int s_SoftShadowParams = Shader.PropertyToID("_SoftShadowParams");
        static readonly int s_SoftShadowSize = Shader.PropertyToID("_SoftShadowSize");
        static readonly int s_SoftShadowProjection = Shader.PropertyToID("_SoftShadowProjection");
        static readonly int s_SoftShadowRayTracing = Shader.PropertyToID("_SoftShadowRayTracing");
        static readonly int s_SoftShadowGuideOutput = Shader.PropertyToID("_SoftShadowGuideOutput");
        static readonly int s_SoftShadowOutput = Shader.PropertyToID("_SoftShadowOutput");

        static readonly int s_PtDiffuseAlbedo = Shader.PropertyToID("_GRRPPtDiffuseAlbedo");
        static readonly int s_PtSpecularAlbedo = Shader.PropertyToID("_GRRPPtSpecularAlbedo");
        static readonly int s_PtNormalRoughness = Shader.PropertyToID("_GRRPPtNormalRoughness");
        static readonly int s_PtSpecularHitDist = Shader.PropertyToID("_GRRPPtSpecularHitDist");
        static readonly int s_PtDiffOut = Shader.PropertyToID("_GRRPPtDiffOut");
        static readonly int s_PtSpecOut = Shader.PropertyToID("_GRRPPtSpecOut");
        static readonly int s_PtShadowOut = Shader.PropertyToID("_GRRPPtShadowOut");
        static readonly int s_PtGuideOut = Shader.PropertyToID("_GRRPPtGuideOut");
        static readonly int s_PtPrimaryDiffOut = Shader.PropertyToID("_GRRPPtPrimaryDiffOut");
        static readonly int s_PtPrimarySpecOut = Shader.PropertyToID("_GRRPPtPrimarySpecOut");
        static readonly int s_FogVolumeOut = Shader.PropertyToID("_GRRPFogVolumeOut");
        static readonly int s_FogVolumeParams = Shader.PropertyToID("_GRRPFogVolumeParams");
        static readonly int s_FogGrid = Shader.PropertyToID("_GRRPFogGrid");
        static readonly int s_FogRtParams = Shader.PropertyToID("_GRRPFogRtParams");

        readonly MaterialRegistry m_Materials;
        readonly SdfTextureColors m_Colors;
        readonly Dictionary<Material, SdfMaterialTable.MaterialData> m_BounceMaterials = new();
        readonly List<SceneSystem.RayTracingSource> m_Sources = new List<SceneSystem.RayTracingSource>();
        readonly List<(SceneSystem.RayTracingSource source, RayTracingGeometry geometry)> m_Resolved = new List<(SceneSystem.RayTracingSource, RayTracingGeometry)>();
        readonly List<GpuGeometry> m_Records = new List<GpuGeometry>();
        readonly List<uint> m_InstanceToRecord = new List<uint>();
        readonly Dictionary<(RayTracingGeometry, int, Material, Material), int> m_RecordIndex = new();
        readonly Dictionary<RayTracingGeometry, PoolRange> m_Pool = new Dictionary<RayTracingGeometry, PoolRange>();
        readonly HashSet<RayTracingGeometry> m_Used = new HashSet<RayTracingGeometry>();
        readonly Dictionary<Mesh, RayTracingGeometry> m_RuntimeGeometries = new Dictionary<Mesh, RayTracingGeometry>();
        readonly HashSet<Mesh> m_FailedRuntimeMeshes = new HashSet<Mesh>();
        readonly List<Mesh> m_PruneMeshes = new List<Mesh>();
        readonly Dictionary<EntityId, List<int>> m_Handles = new Dictionary<EntityId, List<int>>();
        readonly Dictionary<GroupKey, List<Matrix4x4>> m_Groups = new Dictionary<GroupKey, List<Matrix4x4>>();
        readonly List<CachedInstanceEntry> m_CachedDynamic = new List<CachedInstanceEntry>();
        readonly List<Material> m_Acquired = new List<Material>();
        readonly List<Material> m_BounceFallbacks = new();
        readonly Dictionary<Material, int> m_AlbedoSlices = new Dictionary<Material, int>();
        readonly List<(Material material, int slice)> m_PendingAlbedo = new List<(Material, int)>();
        readonly List<EntityId> m_Moves = new List<EntityId>();

        // Native DXR 1.2 state (allocated only when NativeDXR backend is active).
        readonly Dictionary<NativeBlasKey, NativeBlasInfo> m_NativeBlases = new Dictionary<NativeBlasKey, NativeBlasInfo>();
        readonly Dictionary<NativeSkinnedBlasKey, NativeSkinnedBlasInfo> m_NativeSkinnedBlases = new Dictionary<NativeSkinnedBlasKey, NativeSkinnedBlasInfo>();
        readonly List<NativeBlasKey> m_DeadStaticBlasScratch = new List<NativeBlasKey>();
        readonly List<NativeSkinnedBlasKey> m_DeadSkinnedBlasScratch = new List<NativeSkinnedBlasKey>();
        readonly List<SkinnedMeshSystem.RayTracingSkinnedInstance> m_SkinnedSources = new List<SkinnedMeshSystem.RayTracingSkinnedInstance>();
        readonly List<SkinnedRtInstanceState> m_SkinnedInstances = new List<SkinnedRtInstanceState>();
        readonly Dictionary<int, SkinnedRtInstanceState> m_SkinnedInstanceById = new Dictionary<int, SkinnedRtInstanceState>();
        readonly Dictionary<Mesh, int> m_SkinnedTemplateIndexOffset = new Dictionary<Mesh, int>();
        readonly HashSet<Mesh> m_UpdatableMeshes = new HashSet<Mesh>();
        readonly Dictionary<EntityId, List<NativeDynamicBinding>> m_NativeHandles = new Dictionary<EntityId, List<NativeDynamicBinding>>();
        readonly List<NativeRtTlasInstance> m_NativeInstances = new List<NativeRtTlasInstance>();
        readonly List<NativeRtTlasTransformUpdate> m_NativeTransformUpdates = new List<NativeRtTlasTransformUpdate>();
        readonly NativeRtBlasSubmesh[] m_SingleSubmeshScratch = new NativeRtBlasSubmesh[1];
        NativeRtTlasInstance[] m_NativeInstanceUpload = Array.Empty<NativeRtTlasInstance>();
        NativeRtTlasTransformUpdate[] m_NativeTransformUpload = Array.Empty<NativeRtTlasTransformUpdate>();
        GraphicsBuffer m_Positions;
        GraphicsBuffer m_SkinnedPositions;
        Vector3[] m_PositionData = Array.Empty<Vector3>();
        int m_PositionEnd;
        int m_SkinnedIndexEnd;
        int m_SkinnedAttributeEnd;
        int m_SkinnedTopologyVersion = -1;
        bool m_NativeSceneInitialized;
        bool m_TlasMarkedDynamic;
        bool m_PreparedAllowRefit;
        bool m_PreparedCompactStaticBlas;
        int m_LastDynamicMoveFrame = -kStaticTlasReoptimizeFrames;

        RayTracingSettings m_Settings = s_DefaultSettings;
        RayTracingGeometryMode m_GeometryMode = RayTracingGeometryMode.Proxies;
        RayTracingBackend m_ActiveBackend = RayTracingBackend.Unity;
        bool m_HasActiveBackend;
        RayTracingAccelerationStructure m_Structure;
        int m_UnityStructureRevision = -1;
        int m_UnityStructureLastUsedFrame = kInvalidFrame;
        GraphicsBuffer m_Geometries, m_InstanceRecords, m_Indices, m_Attributes;
        RenderTexture m_AlbedoAtlas;
        Material m_HitMaterial, m_Utility;
        ComputeShader m_BVHDebugShader;
        int m_BVHDebugKernel = -1;
        ComputeShader m_SoftShadowsRtShader;
        int m_SoftShadowsRtKernel = -1;
        long m_TransformVersion = -1;
        int m_SceneVersion = -1, m_SceneRevision, m_CatalogRevision = -1, m_PreparedFrame = -1, m_RebuiltFrame = kInvalidFrame;
        uint[] m_IndexData = Array.Empty<uint>(), m_AttributeData = Array.Empty<uint>();
        int m_IndexEnd, m_AttributeEnd;
        bool m_Ready, m_HasPreparedMode, m_Admitting, m_StructureDirty, m_HasMasked, m_ForceRebuild;
        int m_GIMaterialRevision = -1;

        public RayTracingScene(MaterialRegistry materials, SdfTextureColors colors)
        {
            m_Materials = materials;
            m_Colors = colors;
        }

        public static bool UnitySupported => SystemInfo.supportsInlineRayTracing && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12;
        public static bool NativeSupported => NativeRayTracing.IsReady;
        public static bool Supported => NativeSupported || UnitySupported;

        // Finds a kernel of a compute shader that traces with RayTracing.hlsl.
        public static bool TryFindKernel(ComputeShader shader, string name, out int kernel)
        {
            kernel = -1;
            if (!UnitySupported || shader == null || !shader.HasKernel(name))
                return false;
            kernel = shader.FindKernel(name);
            if (shader.IsSupported(kernel))
                return true;
            kernel = -1;
            return false;
        }

        public bool Ready => m_Ready;
        public RayTracingBackend RequestedBackend => m_Settings.backend;
        public RayTracingBackend ActiveBackend => m_ActiveBackend;
        public bool UsingNativeDXR => m_ActiveBackend == RayTracingBackend.NativeDXR && NativeRayTracing.IsReady;
        public bool SupportsRefit => UsingNativeDXR && m_Settings.allowRefit && NativeRayTracing.Info.SupportsRefit;
        public bool SerActive => UsingNativeDXR && m_Settings.shaderExecutionReordering && NativeRayTracing.Info.SerSupported;
        public RayTracingGeometryMode GeometryMode => m_GeometryMode;
        public bool UsesSourceMeshes => m_GeometryMode == RayTracingGeometryMode.SourceMeshes;
        public bool HasMaskedGeometry => m_HasMasked;
        public int InstanceCount { get; private set; }
        public int GeometryCount => m_Pool.Count;
        public int MissingCount { get; private set; }
        public int Version => m_SceneRevision;
        public RayTracingAccelerationStructure AccelerationStructure => m_Structure;

        // Marks a mesh so its Native DXR BLAS is built with ALLOW_UPDATE (skipping static
        // compaction) and can be updated in-place via RefitGeometry. No-op in Unity DXR 1.1 mode.
        public void MarkGeometryUpdatable(Mesh mesh)
        {
            if (mesh != null)
                m_UpdatableMeshes.Add(mesh);
        }

        // Refits every Native DXR submesh BLAS of mesh from a GPU vertex buffer (for skinned,
        // deformed, or wind-animated geometry). Returns false cleanly when Native DXR Refit is off.
        public bool RefitGeometry(CommandBuffer cmd, Mesh mesh, GraphicsBuffer dynamicVertexBuffer,
            int vertexByteOffset = 0, int vertexStride = kPositionStrideBytes)
        {
            if (!SupportsRefit || cmd == null || mesh == null || dynamicVertexBuffer == null || vertexStride < kPositionStrideBytes)
                return false;
            if (!TryFindPooledGeometry(mesh, out RayTracingGeometry geometry, out PoolRange range))
                return false;

            m_UpdatableMeshes.Add(mesh);
            uint batchToken = 0u;
            IntPtr vbPtr = dynamicVertexBuffer.GetNativeBufferPtr();
            IntPtr ibPtr = m_Indices != null ? m_Indices.GetNativeBufferPtr() : IntPtr.Zero;
            if (vbPtr == IntPtr.Zero || ibPtr == IntPtr.Zero)
                return false;

            foreach (var pair in m_NativeBlases)
            {
                if (pair.Key.geometry != geometry)
                    continue;
                int submesh = pair.Key.submesh;
                int indexCount = geometry.submeshCount[submesh];
                if (indexCount < kIndicesPerTriangle)
                    continue;
                m_SingleSubmeshScratch[0] = new NativeRtBlasSubmesh
                {
                    vertexBuffer = vbPtr,
                    vertexByteOffset = (uint)Math.Max(0, vertexByteOffset),
                    vertexCount = (uint)range.vertexCount,
                    vertexStride = (uint)vertexStride,
                    opaque = pair.Key.masked ? 0u : 1u,
                    indexBuffer = ibPtr,
                    indexByteOffset = (uint)(range.index + geometry.submeshStart[submesh]) * kUintStrideBytes,
                    indexCount = (uint)indexCount,
                    indexFormat = 0u
                };
                uint tok = NativeRayTracing.StageBlasRefit(pair.Value.handle, m_SingleSubmeshScratch, 1);
                if (tok != 0u)
                    batchToken = tok;
            }

            if (batchToken == 0u)
                return false;

            // Refit TLAS bounding boxes in place to reflect updated BLAS extents.
            m_TlasMarkedDynamic = true;
            m_LastDynamicMoveFrame = m_PreparedFrame;
            uint tlasTok = NativeRayTracing.StageTlasRefit();
            if (tlasTok != 0u)
                batchToken = tlasTok;
            NativeRayTracing.IssueBuild(cmd, batchToken);
            return true;
        }

        // CPU convenience overload that updates pooled positions in place and refits the Native DXR BLAS.
        public bool RefitGeometry(CommandBuffer cmd, Mesh mesh, Vector3[] updatedPositions)
        {
            if (!SupportsRefit || cmd == null || mesh == null || updatedPositions == null || m_Positions == null)
                return false;
            if (!TryFindPooledGeometry(mesh, out _, out PoolRange range) || updatedPositions.Length < range.vertexCount)
                return false;

            Array.Copy(updatedPositions, 0, m_PositionData, range.vertex, range.vertexCount);
            cmd.SetBufferData(m_Positions, m_PositionData, range.vertex, range.vertex, range.vertexCount);
            return RefitGeometry(cmd, mesh, m_Positions, range.vertex * kPositionStrideBytes, kPositionStrideBytes);
        }

        bool TryFindPooledGeometry(Mesh mesh, out RayTracingGeometry geometry, out PoolRange range)
        {
            foreach (var pair in m_Pool)
            {
                if (pair.Key != null && pair.Key.mesh == mesh)
                {
                    geometry = pair.Key;
                    range = pair.Value;
                    return true;
                }
            }
            geometry = null;
            range = default;
            return false;
        }

        // Forces a full TLAS and geometry pool rebuild on the next Prepare call.
        public void Invalidate()
        {
            m_ForceRebuild = true;
            m_FailedRuntimeMeshes.Clear();
            m_PreparedFrame = -1;
        }

        public bool Prepare(CommandBuffer cmd, SceneSystem scene, int frame) =>
            Prepare(cmd, scene, null, s_DefaultSettings, frame);

        public bool Prepare(CommandBuffer cmd, SceneSystem scene, RayTracingSettings settings, int frame) =>
            Prepare(cmd, scene, null, settings, frame);

        public bool Prepare(CommandBuffer cmd, SceneSystem scene, SkinnedMeshSystem skinned, RayTracingSettings settings, int frame)
        {
            NativeRayTracing.DrainDeferredReleases();
            if (!Supported)
                return false;
            m_Settings = settings ?? s_DefaultSettings;

            RayTracingBackend targetBackend = m_Settings.backend == RayTracingBackend.NativeDXR && NativeRayTracing.IsReady
                ? RayTracingBackend.NativeDXR
                : RayTracingBackend.Unity;
            if (targetBackend == RayTracingBackend.Unity && !UnitySupported)
                return false;

            bool backendChanged = !m_HasActiveBackend || m_ActiveBackend != targetBackend;
            bool modeChanged = !m_HasPreparedMode || m_GeometryMode != m_Settings.geometryMode;
            bool nativeRefitSettingChanged = targetBackend == RayTracingBackend.NativeDXR && m_HasActiveBackend &&
                (m_PreparedAllowRefit != m_Settings.allowRefit || m_PreparedCompactStaticBlas != m_Settings.compactStaticBlas);
            if (m_PreparedFrame == frame && !backendChanged && !modeChanged && !nativeRefitSettingChanged && !m_ForceRebuild)
                return m_Ready;
            m_PreparedFrame = frame;

            GeometryCatalog catalog = GeometryCatalog.Instance;
            int revision = catalog != null ? catalog.Revision : -1;
            using (new ProfilingScope(cmd, Profiling.RayTracingBuild))
            {
                if (backendChanged)
                {
                    m_ActiveBackend = targetBackend;
                    m_HasActiveBackend = true;
                    m_ForceRebuild = true;
                    if (m_ActiveBackend == RayTracingBackend.NativeDXR)
                    {
                        ReleaseUnityStructure();
                    }
                    else
                    {
                        ReleaseNativeScene(cmd);
                        ResetPositionPool();
                    }
                }

                if (nativeRefitSettingChanged)
                    m_ForceRebuild = true;
                m_PreparedAllowRefit = m_Settings.allowRefit;
                m_PreparedCompactStaticBlas = m_Settings.compactStaticBlas;

                if (m_ActiveBackend == RayTracingBackend.Unity && m_Structure == null)
                {
                    CreateUnityStructure();
                }
                else if (m_ActiveBackend == RayTracingBackend.NativeDXR && m_Structure != null &&
                         frame - m_UnityStructureLastUsedFrame >= kIdleUnityBridgeReleaseFrames)
                {
                    ReleaseUnityStructure();
                }

                if (modeChanged)
                {
                    m_GeometryMode = m_Settings.geometryMode;
                    m_HasPreparedMode = true;
                    m_ForceRebuild = true;
                    ResetPool(cmd);
                    if (!UsesSourceMeshes)
                        ReleaseRuntimeGeometries();
                    else
                        m_FailedRuntimeMeshes.Clear();
                }

                int skinnedTopologyVersion = (UsingNativeDXR && skinned != null) ? skinned.TopologyVersion : -1;
                bool skinnedTopologyChanged = UsingNativeDXR && skinnedTopologyVersion != m_SkinnedTopologyVersion;
                bool catalogRelevant = !UsesSourceMeshes || MissingCount > 0;
                bool changed = m_ForceRebuild || skinnedTopologyChanged || scene.RayTracingVersion != m_SceneVersion ||
                    (catalogRelevant && revision != m_CatalogRevision) || m_Admitting;
                int rebuildInterval = RayTracingSettings.DefaultRebuildInterval;
                if (changed && (m_ForceRebuild || skinnedTopologyChanged || frame - m_RebuiltFrame >= rebuildInterval || InstanceCount == 0))
                {
                    m_ForceRebuild = false;
                    m_RebuiltFrame = frame;
                    Rebuild(cmd, scene, skinned, catalog);
                }
                else
                {
                    UpdateDynamicAndMoves(cmd, scene, skinned, frame);
                }

                m_Ready = InstanceCount > 0;
                if (!m_Ready)
                    return false;
                UploadAlbedo(cmd);
                if (m_ActiveBackend == RayTracingBackend.Unity && m_Structure != null && m_StructureDirty)
                {
                    cmd.BuildRayTracingAccelerationStructure(m_Structure);
                    m_StructureDirty = false;
                }
            }
            return true;
        }

        void CreateUnityStructure()
        {
            var asSettings = new RayTracingAccelerationStructure.Settings(
                RayTracingAccelerationStructure.ManagementMode.Manual,
                RayTracingAccelerationStructure.RayTracingModeMask.Everything, ~0);
            m_Structure = new RayTracingAccelerationStructure(asSettings);
            m_StructureDirty = true;
            m_UnityStructureRevision = -1;
        }

        void ReleaseUnityStructure()
        {
            m_Structure?.Release();
            m_Structure = null;
            m_Handles.Clear();
            m_StructureDirty = false;
            m_UnityStructureRevision = -1;
        }

        void ReleaseNativeScene(CommandBuffer cmd)
        {
            if (m_NativeSceneInitialized && NativeRayTracing.IsReady)
            {
                if (cmd != null)
                {
                    uint token = NativeRayTracing.StageResetScene();
                    if (token != 0u)
                        NativeRayTracing.IssueReleaseScene(cmd, token);
                }
                else
                {
                    NativeRayTracing.ReleaseScene(flushRenderThread: false);
                }
            }
            ClearNativeSceneCaches();
        }

        void ClearNativeSceneCaches()
        {
            m_NativeBlases.Clear();
            m_NativeSkinnedBlases.Clear();
            m_SkinnedInstances.Clear();
            m_SkinnedInstanceById.Clear();
            m_SkinnedTemplateIndexOffset.Clear();
            m_SkinnedTopologyVersion = -1;
            m_SkinnedIndexEnd = 0;
            m_SkinnedAttributeEnd = 0;
            m_SkinnedPositions?.Dispose();
            m_SkinnedPositions = null;
            m_NativeHandles.Clear();
            m_NativeInstances.Clear();
            m_NativeTransformUpdates.Clear();
            m_NativeSceneInitialized = false;
            m_TlasMarkedDynamic = false;
            m_LastDynamicMoveFrame = -kStaticTlasReoptimizeFrames;
        }

        void ResetPositionPool()
        {
            m_PositionEnd = 0;
            m_Positions?.Dispose();
            m_Positions = null;
            m_SkinnedPositions?.Dispose();
            m_SkinnedPositions = null;
        }

        void Rebuild(CommandBuffer cmd, SceneSystem scene, SkinnedMeshSystem skinned, GeometryCatalog catalog)
        {
            m_SceneVersion = scene.RayTracingVersion;
            m_SceneRevision++;
            m_CatalogRevision = catalog != null ? catalog.Revision : -1;
            m_TransformVersion = scene.DistanceFieldTransformVersion;
            m_Structure?.ClearInstances();
            m_Handles.Clear();
            m_Groups.Clear();
            m_CachedDynamic.Clear();
            m_SkinnedInstances.Clear();
            m_SkinnedInstanceById.Clear();
            m_SkinnedTemplateIndexOffset.Clear();
            m_Records.Clear();
            m_InstanceToRecord.Clear();
            m_RecordIndex.Clear();
            m_BounceMaterials.Clear();
            m_GIMaterialRevision = -1;
            var released = new List<Material>(m_Acquired);
            m_Acquired.Clear();
            m_BounceFallbacks.Clear();
            InstanceCount = 0;
            MissingCount = 0;
            m_Admitting = false;
            m_HasMasked = false;
            m_StructureDirty = true;
            m_UnityStructureRevision = -1;

            bool nativeMode = UsingNativeDXR;
            bool useSourceMeshes = UsesSourceMeshes;
            bool hasSkinnedCandidates = nativeMode && skinned != null && skinned.ActiveCount > 0;
            if (!useSourceMeshes && catalog == null && !hasSkinnedCandidates)
            {
                m_SkinnedTopologyVersion = nativeMode && skinned != null ? skinned.TopologyVersion : -1;
                if (nativeMode)
                {
                    m_NativeInstances.Clear();
                    m_NativeHandles.Clear();
                    uint emptyTok = NativeRayTracing.StageTlasBuild(null, 0, m_Settings.allowRefit);
                    NativeRayTracing.IssueBuild(cmd, emptyTok);
                }
                ReleaseMaterials(released);
                return;
            }

            CompactAlbedoSlicesIfNeeded();
            m_Sources.Clear();
            m_Resolved.Clear();
            m_Used.Clear();
            if (useSourceMeshes || catalog != null)
            {
                scene.CollectRayTracing(m_Sources);
                int admitted = 0;
                int maxNewPerRebuild = RayTracingSettings.DefaultNewGeometriesPerRebuild;
                foreach (var source in m_Sources)
                {
                    if (source.mesh == null || source.materials == null || source.materials.Length == 0)
                        continue;
                    bool canCreateRuntime = admitted < maxNewPerRebuild;
                    if (!TryResolveGeometry(source, catalog, useSourceMeshes, canCreateRuntime, out bool deferred, out RayTracingGeometry geometry))
                    {
                        if (deferred)
                        {
                            m_Admitting = true;
                            continue;
                        }
                        MissingCount++;
                        if (!useSourceMeshes)
                            SceneSystem.RayTracingMissing?.Invoke(source.mesh, source.materials);
                        continue;
                    }
                    if (!m_Pool.ContainsKey(geometry) && !m_Used.Contains(geometry))
                    {
                        if (admitted >= maxNewPerRebuild)
                        {
                            m_Admitting = true;
                            continue;
                        }
                        admitted++;
                    }
                    m_Resolved.Add((source, geometry));
                    m_Used.Add(geometry);
                }
            }
            if (useSourceMeshes)
                PruneRuntimeGeometries();
            EnsurePool(cmd);

            foreach (var (source, geometry) in m_Resolved)
            {
                uint mask = MaskGI | (source.castShadows ? MaskShadow : 0u);
                for (int submesh = 0; submesh < geometry.SubmeshCount; submesh++)
                {
                    Material material = source.materials[Math.Min(submesh, source.materials.Length - 1)];
                    if (material == null || material.renderQueue > (int)RenderQueue.GeometryLast || geometry.submeshCount[submesh] < kIndicesPerTriangle)
                        continue;
                    int record = GetRecord(geometry, submesh, material, source.bounceFallback);
                    if (record < 0)
                        continue;
                    if ((m_Records[record].flags & FlagMasked) != 0u)
                        m_HasMasked = true;
                    if (source.id != default)
                    {
                        uint instanceId = (uint)m_InstanceToRecord.Count;
                        m_InstanceToRecord.Add((uint)record);
                        m_CachedDynamic.Add(new CachedInstanceEntry
                        {
                            id = source.id,
                            geometry = geometry,
                            submesh = submesh,
                            record = record,
                            mask = mask,
                            instanceId = instanceId,
                            localToWorld = source.localToWorld
                        });
                        InstanceCount++;
                    }
                    else
                    {
                        var key = new GroupKey(geometry, submesh, record, mask);
                        if (!m_Groups.TryGetValue(key, out var matrices))
                            m_Groups.Add(key, matrices = new List<Matrix4x4>());
                        matrices.Add(source.localToWorld);
                    }
                }
            }

            // Assign consecutive DXR InstanceIDs for static instanced groups (trees, foliage, assemblies).
            foreach (var pair in m_Groups)
            {
                int count = pair.Value.Count;
                if (count <= 0)
                    continue;
                uint rec = (uint)pair.Key.record;
                for (int i = 0; i < count; i++)
                    m_InstanceToRecord.Add(rec);
                InstanceCount += count;
            }

            // Automatically include and GPU-skin active SkinnedMeshRenderers in Native DXR 1.2.
            if (nativeMode && skinned != null)
            {
                m_SkinnedTopologyVersion = skinned.TopologyVersion;
                BuildSkinnedNativeInstances(cmd, skinned);
            }
            else
            {
                m_SkinnedTopologyVersion = -1;
                m_SkinnedIndexEnd = m_IndexEnd;
                m_SkinnedAttributeEnd = m_AttributeEnd;
            }

            if (nativeMode)
                RebuildNativeAccelerationStructures(cmd);
            else
                PopulateUnityStructureFromCache();

            UploadRecords(cmd);
            UploadInstanceRecords(cmd);
            ReleaseMaterials(released);
        }

        void PopulateUnityStructureFromCache()
        {
            if (m_Structure == null)
                return;
            if (m_HitMaterial == null)
            {
                m_HitMaterial = CoreUtils.CreateEngineMaterial(GRRPResources.Utility);
                m_HitMaterial.enableInstancing = true;
            }
            m_Structure.ClearInstances();
            m_Handles.Clear();

            for (int i = 0; i < m_CachedDynamic.Count; i++)
            {
                CachedInstanceEntry e = m_CachedDynamic[i];
                var config = Config(e.geometry, e.submesh, e.record, e.mask, true);
                int handle = m_Structure.AddInstance(config, e.localToWorld, null, e.instanceId);
                if (!m_Handles.TryGetValue(e.id, out var handles))
                    m_Handles.Add(e.id, handles = new List<int>());
                handles.Add(handle);
            }

            uint nextGroupId = (uint)m_CachedDynamic.Count;
            foreach (var pair in m_Groups)
            {
                int count = pair.Value.Count;
                if (count <= 0)
                    continue;
                var config = Config(pair.Key.geometry, pair.Key.submesh, pair.Key.record, pair.Key.mask, false);
                m_Structure.AddInstances(config, pair.Value, count, 0, nextGroupId);
                nextGroupId += (uint)count;
            }

            m_StructureDirty = true;
            m_UnityStructureRevision = m_SceneRevision;
        }

        void EnsureUnityStructureSynced(CommandBuffer cmd)
        {
            if (!UnitySupported)
                return;
            m_UnityStructureLastUsedFrame = m_PreparedFrame;
            if (m_Structure == null)
                CreateUnityStructure();
            if (m_UnityStructureRevision != m_SceneRevision)
                PopulateUnityStructureFromCache();
            if (m_StructureDirty && m_Structure != null)
            {
                cmd.BuildRayTracingAccelerationStructure(m_Structure);
                m_StructureDirty = false;
            }
        }

        uint EnsureNativeBlas(RayTracingGeometry geometry, int submesh, bool masked, ref uint batchToken)
        {
            var key = new NativeBlasKey(geometry, submesh, masked);
            bool wantUpdatable = m_Settings.allowRefit && geometry.mesh != null && m_UpdatableMeshes.Contains(geometry.mesh);
            if (m_NativeBlases.TryGetValue(key, out NativeBlasInfo existing) && existing.handle != 0u &&
                existing.updatable == wantUpdatable)
                return existing.handle;

            if (!m_Pool.TryGetValue(geometry, out PoolRange range) || m_Positions == null || m_Indices == null)
                return 0u;
            int indexCount = geometry.submeshCount[submesh];
            if (indexCount < kIndicesPerTriangle || range.vertexCount <= 0)
                return 0u;

            uint handle = existing.handle != 0u ? existing.handle : NativeRayTracing.AllocateBlasHandle();
            if (handle == 0u)
                return 0u;

            m_SingleSubmeshScratch[0] = new NativeRtBlasSubmesh
            {
                vertexBuffer = m_Positions.GetNativeBufferPtr(),
                vertexByteOffset = (uint)(range.vertex * kPositionStrideBytes),
                vertexCount = (uint)range.vertexCount,
                vertexStride = kPositionStrideBytes,
                opaque = masked ? 0u : 1u,
                indexBuffer = m_Indices.GetNativeBufferPtr(),
                indexByteOffset = (uint)(range.index + geometry.submeshStart[submesh]) * kUintStrideBytes,
                indexCount = (uint)indexCount,
                indexFormat = 0u
            };

            uint blasFlags = 0u;
            if (wantUpdatable)
                blasFlags |= NativeRayTracing.BlasFlagAllowUpdate | NativeRayTracing.BlasFlagPreferFastBuild;
            else if (m_Settings.compactStaticBlas)
                blasFlags |= NativeRayTracing.BlasFlagAllowCompaction;

            uint tok = NativeRayTracing.StageBlasBuild(handle, m_SingleSubmeshScratch, 1, blasFlags);
            if (tok != 0u)
                batchToken = tok;

            m_NativeBlases[key] = new NativeBlasInfo { handle = handle, updatable = wantUpdatable };
            return handle;
        }

        void BuildSkinnedNativeInstances(CommandBuffer cmd, SkinnedMeshSystem skinned)
        {
            skinned.CollectRayTracing(m_SkinnedSources);
            if (m_SkinnedSources.Count == 0 || skinned.SkinMatrixBuffer == null || skinned.RtSkinKernel < 0)
            {
                m_SkinnedIndexEnd = m_IndexEnd;
                m_SkinnedAttributeEnd = m_AttributeEnd;
                m_SkinnedPositions?.Dispose();
                m_SkinnedPositions = null;
                return;
            }

            // Append deduplicated skinned template indices into the tail of m_Indices.
            int indexCursor = m_IndexEnd;
            for (int i = 0; i < m_SkinnedSources.Count; i++)
            {
                var src = m_SkinnedSources[i];
                if (src.mesh == null || src.indices == null || src.indices.Length < kIndicesPerTriangle)
                    continue;
                if (m_SkinnedTemplateIndexOffset.ContainsKey(src.mesh))
                    continue;
                m_SkinnedTemplateIndexOffset.Add(src.mesh, indexCursor);
                Grow(ref m_IndexData, indexCursor + src.indices.Length);
                Array.Copy(src.indices, 0, m_IndexData, indexCursor, src.indices.Length);
                indexCursor += src.indices.Length;
            }
            m_SkinnedIndexEnd = indexCursor;
            if (m_SkinnedIndexEnd > m_IndexEnd)
                Upload(cmd, ref m_Indices, m_IndexData, m_IndexEnd, m_SkinnedIndexEnd, "GRRP Ray Tracing Indices");

            int totalSkinnedVertices = 0;
            for (int i = 0; i < m_SkinnedSources.Count; i++)
            {
                var src = m_SkinnedSources[i];
                if (src.mesh != null && m_SkinnedTemplateIndexOffset.ContainsKey(src.mesh))
                    totalSkinnedVertices += src.vertexCount;
            }
            if (totalSkinnedVertices <= 0)
            {
                m_SkinnedAttributeEnd = m_AttributeEnd;
                return;
            }

            // Reserve per-instance deformed attribute slices in the tail of m_Attributes.
            m_SkinnedAttributeEnd = m_AttributeEnd + totalSkinnedVertices * RayTracingGeometry.AttributeStride;
            if (m_Attributes == null || m_Attributes.count < Math.Max(kMinGpuBufferElements, m_SkinnedAttributeEnd))
            {
                m_Attributes?.Dispose();
                int attrCapacity = Mathf.NextPowerOfTwo(Math.Max(kMinPoolArrayCapacity, m_SkinnedAttributeEnd));
                m_Attributes = new GraphicsBuffer(GraphicsBuffer.Target.Raw, attrCapacity, (int)kUintStrideBytes)
                {
                    name = "GRRP Ray Tracing Attributes"
                };
                if (m_AttributeEnd > 0)
                    cmd.SetBufferData(m_Attributes, m_AttributeData, 0, 0, m_AttributeEnd);
            }

            // Reserve per-instance deformed local-space positions for updatable BLASes.
            if (m_SkinnedPositions == null || m_SkinnedPositions.count < Math.Max(kMinGpuBufferElements, totalSkinnedVertices))
            {
                m_SkinnedPositions?.Dispose();
                int posCapacity = Mathf.NextPowerOfTwo(Math.Max(kMinPoolArrayCapacity, totalSkinnedVertices));
                m_SkinnedPositions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, posCapacity, kPositionStrideBytes)
                {
                    name = "GRRP Ray Tracing Skinned Positions"
                };
            }

            int posCursor = 0;
            int attrVertexCursor = m_AttributeEnd / RayTracingGeometry.AttributeStride;
            for (int i = 0; i < m_SkinnedSources.Count; i++)
            {
                var src = m_SkinnedSources[i];
                if (src.mesh == null || src.materials == null || src.materials.Length == 0 ||
                    !m_SkinnedTemplateIndexOffset.TryGetValue(src.mesh, out int templateIndexOffset))
                    continue;

                var state = new SkinnedRtInstanceState
                {
                    rendererId = src.rendererId,
                    mesh = src.mesh,
                    restVertexBuffer = src.restVertexBuffer,
                    vertexCount = src.vertexCount,
                    positionOffset = posCursor,
                    attributeOffset = attrVertexCursor,
                    castShadows = src.castShadows,
                    lastPoseVersion = src.poseVersion,
                    lastLocalToWorld = src.localToWorld
                };
                posCursor += src.vertexCount;
                attrVertexCursor += src.vertexCount;

                uint mask = MaskGI | (src.castShadows ? MaskShadow : 0u);
                int submeshTotal = src.submeshCount != null ? src.submeshCount.Length : 0;
                for (int submesh = 0; submesh < submeshTotal; submesh++)
                {
                    int idxCount = src.submeshCount[submesh];
                    if (idxCount < kIndicesPerTriangle)
                        continue;
                    Material material = src.materials[Math.Min(submesh, src.materials.Length - 1)];
                    if (material == null || material.renderQueue > (int)RenderQueue.GeometryLast)
                        continue;
                    int indexOffset = templateIndexOffset + src.submeshStart[submesh];
                    int record = AddMaterialRecord((uint)indexOffset, (uint)state.attributeOffset, material, null);
                    if (record < 0)
                        continue;
                    bool masked = (m_Records[record].flags & FlagMasked) != 0u;
                    if (masked)
                        m_HasMasked = true;
                    uint instanceId = (uint)m_InstanceToRecord.Count;
                    m_InstanceToRecord.Add((uint)record);
                    InstanceCount++;
                    uint instFlags = NativeRayTracing.InstanceFlagTriangleCullDisable |
                        (masked ? NativeRayTracing.InstanceFlagForceNonOpaque : NativeRayTracing.InstanceFlagForceOpaque);
                    state.submeshes.Add(new SkinnedRtSubmesh
                    {
                        submesh = submesh,
                        masked = masked,
                        tlasMask = mask,
                        tlasFlags = instFlags,
                        tlasInstanceId = instanceId,
                        indexOffset = indexOffset,
                        indexCount = idxCount
                    });
                }

                if (state.submeshes.Count > 0)
                {
                    // Skin into live pose before initial BLAS build so frame 0 matches rasterized GBuffer.
                    skinned.DispatchRayTracingSkin(cmd, src.restVertexBuffer, src.vertexCount,
                        src.boneOffset, src.boneCount, m_SkinnedPositions, state.positionOffset,
                        m_Attributes, state.attributeOffset);
                    m_SkinnedInstances.Add(state);
                    m_SkinnedInstanceById[state.rendererId] = state;
                }
            }
        }

        uint EnsureNativeSkinnedBlas(SkinnedRtInstanceState state, in SkinnedRtSubmesh sub, ref uint batchToken)
        {
            if (m_SkinnedPositions == null || m_Indices == null || sub.indexCount < kIndicesPerTriangle || state.vertexCount <= 0)
                return 0u;
            IntPtr vbPtr = m_SkinnedPositions.GetNativeBufferPtr();
            IntPtr ibPtr = m_Indices.GetNativeBufferPtr();
            if (vbPtr == IntPtr.Zero || ibPtr == IntPtr.Zero)
                return 0u;

            uint vbOffset = (uint)(state.positionOffset * kPositionStrideBytes);
            uint ibOffset = (uint)sub.indexOffset * kUintStrideBytes;
            uint vCount = (uint)state.vertexCount;
            uint iCount = (uint)sub.indexCount;
            bool wantUpdatable = m_Settings.allowRefit;

            var key = new NativeSkinnedBlasKey(state.rendererId, sub.submesh, sub.masked);
            m_SingleSubmeshScratch[0] = new NativeRtBlasSubmesh
            {
                vertexBuffer = vbPtr,
                vertexByteOffset = vbOffset,
                vertexCount = vCount,
                vertexStride = kPositionStrideBytes,
                opaque = sub.masked ? 0u : 1u,
                indexBuffer = ibPtr,
                indexByteOffset = ibOffset,
                indexCount = iCount,
                indexFormat = 0u
            };

            if (m_NativeSkinnedBlases.TryGetValue(key, out NativeSkinnedBlasInfo existing) && existing.handle != 0u &&
                existing.updatable == wantUpdatable && existing.vertexBuffer == vbPtr && existing.vertexByteOffset == vbOffset &&
                existing.vertexCount == vCount && existing.indexBuffer == ibPtr && existing.indexByteOffset == ibOffset &&
                existing.indexCount == iCount)
            {
                uint refitTok = wantUpdatable
                    ? NativeRayTracing.StageBlasRefit(existing.handle, m_SingleSubmeshScratch, 1)
                    : NativeRayTracing.StageBlasBuild(existing.handle, m_SingleSubmeshScratch, 1, NativeRayTracing.BlasFlagPreferFastBuild);
                if (refitTok != 0u)
                    batchToken = refitTok;
                return existing.handle;
            }

            uint handle = existing.handle != 0u ? existing.handle : NativeRayTracing.AllocateBlasHandle();
            if (handle == 0u)
                return 0u;
            uint blasFlags = NativeRayTracing.BlasFlagPreferFastBuild |
                (wantUpdatable ? NativeRayTracing.BlasFlagAllowUpdate : 0u);
            uint tok = NativeRayTracing.StageBlasBuild(handle, m_SingleSubmeshScratch, 1, blasFlags);
            if (tok != 0u)
                batchToken = tok;
            m_NativeSkinnedBlases[key] = new NativeSkinnedBlasInfo
            {
                handle = handle,
                vertexBuffer = vbPtr,
                vertexByteOffset = vbOffset,
                vertexCount = vCount,
                indexBuffer = ibPtr,
                indexByteOffset = ibOffset,
                indexCount = iCount,
                updatable = wantUpdatable
            };
            return handle;
        }

        void RebuildNativeAccelerationStructures(CommandBuffer cmd)
        {
            m_NativeSceneInitialized = true;
            m_NativeHandles.Clear();
            m_NativeInstances.Clear();
            uint batchToken = 0u;

            // Prune static BLAS entries whose geometries are no longer in the pool.
            if (m_NativeBlases.Count > m_Used.Count * kNativeBlasPruneMultiplier + kNativeBlasPruneSlack)
            {
                m_DeadStaticBlasScratch.Clear();
                foreach (var pair in m_NativeBlases)
                {
                    if (pair.Key.geometry == null || !m_Pool.ContainsKey(pair.Key.geometry))
                        m_DeadStaticBlasScratch.Add(pair.Key);
                }
                for (int i = 0; i < m_DeadStaticBlasScratch.Count; i++)
                {
                    NativeBlasKey dead = m_DeadStaticBlasScratch[i];
                    uint tok = NativeRayTracing.StageDestroyBlas(m_NativeBlases[dead].handle);
                    if (tok != 0u)
                        batchToken = tok;
                    m_NativeBlases.Remove(dead);
                }
            }

            // Immediately release BLASes of despawned or disabled SkinnedMeshRenderers.
            if (m_NativeSkinnedBlases.Count > 0)
            {
                m_DeadSkinnedBlasScratch.Clear();
                foreach (var pair in m_NativeSkinnedBlases)
                {
                    if (!m_SkinnedInstanceById.ContainsKey(pair.Key.rendererId))
                        m_DeadSkinnedBlasScratch.Add(pair.Key);
                }
                for (int i = 0; i < m_DeadSkinnedBlasScratch.Count; i++)
                {
                    NativeSkinnedBlasKey dead = m_DeadSkinnedBlasScratch[i];
                    uint tok = NativeRayTracing.StageDestroyBlas(m_NativeSkinnedBlases[dead].handle);
                    if (tok != 0u)
                        batchToken = tok;
                    m_NativeSkinnedBlases.Remove(dead);
                }
            }

            // Dynamic renderer instances (tracked by EntityId for in-place TLAS refit on moves).
            for (int i = 0; i < m_CachedDynamic.Count; i++)
            {
                CachedInstanceEntry e = m_CachedDynamic[i];
                bool masked = (m_Records[e.record].flags & FlagMasked) != 0u;
                uint blasHandle = EnsureNativeBlas(e.geometry, e.submesh, masked, ref batchToken);
                if (blasHandle == 0u)
                    continue;
                uint instFlags = NativeRayTracing.InstanceFlagTriangleCullDisable |
                    (masked ? NativeRayTracing.InstanceFlagForceNonOpaque : NativeRayTracing.InstanceFlagForceOpaque);

                int instIndex = m_NativeInstances.Count;
                var inst = new NativeRtTlasInstance
                {
                    blasHandle = blasHandle,
                    instanceId = e.instanceId,
                    mask = e.mask,
                    flags = instFlags
                };
                inst.SetTransform(in e.localToWorld);
                m_NativeInstances.Add(inst);

                if (!m_NativeHandles.TryGetValue(e.id, out var list))
                    m_NativeHandles.Add(e.id, list = new List<NativeDynamicBinding>());
                list.Add(new NativeDynamicBinding
                {
                    instanceIndex = instIndex,
                    mask = e.mask,
                    flags = instFlags,
                    instanceId = e.instanceId
                });
            }

            // Static instanced groups (forests, foliage, assemblies — one BLAS shared by all).
            uint nextGroupId = (uint)m_CachedDynamic.Count;
            foreach (var pair in m_Groups)
            {
                int count = pair.Value.Count;
                if (count <= 0)
                    continue;
                bool masked = (m_Records[pair.Key.record].flags & FlagMasked) != 0u;
                uint blasHandle = EnsureNativeBlas(pair.Key.geometry, pair.Key.submesh, masked, ref batchToken);
                if (blasHandle == 0u)
                {
                    nextGroupId += (uint)count;
                    continue;
                }
                uint instFlags = NativeRayTracing.InstanceFlagTriangleCullDisable |
                    (masked ? NativeRayTracing.InstanceFlagForceNonOpaque : NativeRayTracing.InstanceFlagForceOpaque);

                for (int i = 0; i < count; i++)
                {
                    var inst = new NativeRtTlasInstance
                    {
                        blasHandle = blasHandle,
                        instanceId = nextGroupId + (uint)i,
                        mask = pair.Key.mask,
                        flags = instFlags
                    };
                    Matrix4x4 m = pair.Value[i];
                    inst.SetTransform(in m);
                    m_NativeInstances.Add(inst);
                }
                nextGroupId += (uint)count;
            }

            // Automatic GPU-skinned dynamic instances (updatable BLASes refitted every frame).
            for (int i = 0; i < m_SkinnedInstances.Count; i++)
            {
                SkinnedRtInstanceState state = m_SkinnedInstances[i];
                for (int s = 0; s < state.submeshes.Count; s++)
                {
                    SkinnedRtSubmesh sub = state.submeshes[s];
                    uint blasHandle = EnsureNativeSkinnedBlas(state, in sub, ref batchToken);
                    if (blasHandle == 0u)
                        continue;
                    int instIndex = m_NativeInstances.Count;
                    sub.blasHandle = blasHandle;
                    sub.tlasInstanceIndex = instIndex;
                    state.submeshes[s] = sub;

                    var inst = new NativeRtTlasInstance
                    {
                        blasHandle = blasHandle,
                        instanceId = sub.tlasInstanceId,
                        mask = sub.tlasMask,
                        flags = sub.tlasFlags
                    };
                    inst.SetTransform(in state.lastLocalToWorld);
                    m_NativeInstances.Add(inst);
                }
            }

            if (m_NativeInstanceUpload.Length < m_NativeInstances.Count)
                m_NativeInstanceUpload = new NativeRtTlasInstance[Mathf.NextPowerOfTwo(Math.Max(kMinNativeInstanceUploadCapacity, m_NativeInstances.Count))];
            m_NativeInstances.CopyTo(m_NativeInstanceUpload);

            // Build pure PREFER_FAST_TRACE TLAS while static; automatically enable ALLOW_UPDATE for skinned or moving geometry.
            bool allowTlasUpdate = m_Settings.allowRefit &&
                (m_UpdatableMeshes.Count > 0 || m_SkinnedInstances.Count > 0 ||
                 (m_PreparedFrame - m_LastDynamicMoveFrame) < kStaticTlasReoptimizeFrames);
            m_TlasMarkedDynamic = allowTlasUpdate;
            uint tlasTok = NativeRayTracing.StageTlasBuild(m_NativeInstanceUpload, m_NativeInstances.Count, allowTlasUpdate);
            if (tlasTok != 0u)
                batchToken = tlasTok;
            if (batchToken != 0u)
                NativeRayTracing.IssueBuild(cmd, batchToken);
        }

        bool TryResolveGeometry(SceneSystem.RayTracingSource source, GeometryCatalog catalog,
            bool useSourceMeshes, bool canCreateRuntime, out bool deferred, out RayTracingGeometry geometry)
        {
            deferred = false;
            geometry = null;
            if (!useSourceMeshes)
                return catalog != null && catalog.TryGetRayTracing(source.mesh, out geometry);

            Mesh mesh = source.mesh;
            if (m_RuntimeGeometries.TryGetValue(mesh, out geometry))
            {
                if (geometry != null && geometry.IsValid && geometry.mesh == mesh && geometry.VertexCount == mesh.vertexCount)
                    return true;
                m_RuntimeGeometries.Remove(mesh);
                if (geometry != null)
                {
                    m_Pool.Remove(geometry);
                    CoreUtils.Destroy(geometry);
                }
            }

            if (!m_FailedRuntimeMeshes.Contains(mesh))
            {
                if (!canCreateRuntime)
                {
                    deferred = true;
                    return false;
                }
                geometry = RayTracingGeometry.CreateFromMesh(mesh, runtime: true);
                if (geometry != null && geometry.IsValid)
                {
                    m_RuntimeGeometries[mesh] = geometry;
                    return true;
                }
                if (geometry != null)
                    CoreUtils.Destroy(geometry);
                m_FailedRuntimeMeshes.Add(mesh);
            }

            if (catalog != null && catalog.TryGetRayTracing(mesh, out geometry) && geometry != null && geometry.IsValid)
                return true;

            geometry = null;
            return false;
        }

        void PruneRuntimeGeometries()
        {
            if (m_FailedRuntimeMeshes.Count > 0)
                m_FailedRuntimeMeshes.RemoveWhere(m => m == null);
            if (m_Admitting || m_RuntimeGeometries.Count <= kRuntimeGeometryPruneMultiplier * m_Used.Count + kRuntimeGeometryPruneSlack)
                return;
            m_PruneMeshes.Clear();
            foreach (var pair in m_RuntimeGeometries)
                if (pair.Key == null || pair.Value == null || !m_Used.Contains(pair.Value))
                    m_PruneMeshes.Add(pair.Key);
            foreach (Mesh mesh in m_PruneMeshes)
            {
                if (m_RuntimeGeometries.TryGetValue(mesh, out var geometry))
                {
                    m_RuntimeGeometries.Remove(mesh);
                    if (geometry != null)
                    {
                        m_Pool.Remove(geometry);
                        CoreUtils.Destroy(geometry);
                    }
                }
            }
            m_PruneMeshes.Clear();
        }

        void CompactAlbedoSlicesIfNeeded()
        {
            if (m_AlbedoSlices.Count == 0)
                return;
            bool hasDead = false;
            foreach (var pair in m_AlbedoSlices)
            {
                if (pair.Key == null)
                {
                    hasDead = true;
                    break;
                }
            }
            if (!hasDead)
                return;
            m_AlbedoSlices.Clear();
            m_PendingAlbedo.Clear();
            CameraRenderer.Release(ref m_AlbedoAtlas);
        }

        void ReleaseRuntimeGeometries()
        {
            foreach (var geometry in m_RuntimeGeometries.Values)
                if (geometry != null)
                    CoreUtils.Destroy(geometry);
            m_RuntimeGeometries.Clear();
            m_FailedRuntimeMeshes.Clear();
        }

        void ResetPool(CommandBuffer cmd = null)
        {
            m_Pool.Clear();
            m_IndexEnd = m_AttributeEnd = m_PositionEnd = 0;
            m_Indices?.Dispose();
            m_Attributes?.Dispose();
            m_Positions?.Dispose();
            m_Indices = m_Attributes = m_Positions = null;
            if (m_NativeSceneInitialized)
                ReleaseNativeScene(cmd);
        }

        void ReleaseMaterials(List<Material> materials)
        {
            foreach (Material material in materials)
                m_Materials.Release(material);
        }

        RayTracingMeshInstanceConfig Config(RayTracingGeometry geometry, int submesh, int record, uint mask, bool dynamicTransform)
        {
            bool masked = (m_Records[record].flags & FlagMasked) != 0u;
            if (masked)
                m_HasMasked = true;
            return new RayTracingMeshInstanceConfig(geometry.mesh, (uint)submesh, m_HitMaterial)
            {
                subMeshFlags = masked ? RayTracingSubMeshFlags.Enabled : RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly,
                enableTriangleCulling = false,
                mask = mask,
                rayTracingMode = dynamicTransform ? RayTracingMode.DynamicTransform : RayTracingMode.Static
            };
        }

        static bool MatricesDiffer(in Matrix4x4 a, in Matrix4x4 b)
        {
            return Mathf.Abs(a.m00 - b.m00) > kMatrixCompareEpsilon || Mathf.Abs(a.m01 - b.m01) > kMatrixCompareEpsilon ||
                   Mathf.Abs(a.m02 - b.m02) > kMatrixCompareEpsilon || Mathf.Abs(a.m03 - b.m03) > kMatrixCompareEpsilon ||
                   Mathf.Abs(a.m10 - b.m10) > kMatrixCompareEpsilon || Mathf.Abs(a.m11 - b.m11) > kMatrixCompareEpsilon ||
                   Mathf.Abs(a.m12 - b.m12) > kMatrixCompareEpsilon || Mathf.Abs(a.m13 - b.m13) > kMatrixCompareEpsilon ||
                   Mathf.Abs(a.m20 - b.m20) > kMatrixCompareEpsilon || Mathf.Abs(a.m21 - b.m21) > kMatrixCompareEpsilon ||
                   Mathf.Abs(a.m22 - b.m22) > kMatrixCompareEpsilon || Mathf.Abs(a.m23 - b.m23) > kMatrixCompareEpsilon;
        }

        void UpdateDynamicAndMoves(CommandBuffer cmd, SceneSystem scene, SkinnedMeshSystem skinned, int frame)
        {
            if (!UsingNativeDXR)
            {
                ApplyUnityMoves(cmd, scene);
                return;
            }

            m_NativeTransformUpdates.Clear();
            uint batchToken = 0u;

            // 1. Collect moving rigid MeshRenderer transforms for in-place TLAS update.
            if (m_TransformVersion != scene.DistanceFieldTransformVersion)
            {
                m_Moves.Clear();
                if (!scene.TryGetFieldMoves(m_TransformVersion, m_Moves))
                {
                    m_SceneVersion = -1;
                    Rebuild(cmd, scene, skinned, GeometryCatalog.Instance);
                    return;
                }
                m_TransformVersion = scene.DistanceFieldTransformVersion;
                foreach (EntityId id in m_Moves)
                {
                    if (!scene.TryGetFieldTransform(id, out Matrix4x4 matrix))
                        continue;
                    if (m_NativeHandles.TryGetValue(id, out var bindings))
                    {
                        for (int i = 0; i < bindings.Count; i++)
                        {
                            NativeDynamicBinding b = bindings[i];
                            var upd = new NativeRtTlasTransformUpdate
                            {
                                instanceIndex = (uint)b.instanceIndex,
                                mask = b.mask,
                                flags = b.flags,
                                instanceId = b.instanceId
                            };
                            upd.SetTransform(in matrix);
                            m_NativeTransformUpdates.Add(upd);
                            if (b.instanceIndex >= 0 && b.instanceIndex < m_NativeInstances.Count)
                            {
                                NativeRtTlasInstance inst = m_NativeInstances[b.instanceIndex];
                                inst.SetTransform(in matrix);
                                m_NativeInstances[b.instanceIndex] = inst;
                            }
                        }
                    }
                    if (m_Structure != null && m_Handles.TryGetValue(id, out var unityHandles))
                    {
                        foreach (int handle in unityHandles)
                        {
                            m_Structure.UpdateInstanceTransform(handle, matrix);
                            m_StructureDirty = true;
                        }
                    }
                }
            }

            // 2. Automatically GPU-skin and refit all active SkinnedMeshRenderers.
            bool anySkinnedBlasUpdated = false;
            if (skinned != null && m_SkinnedInstances.Count > 0 &&
                m_SkinnedPositions != null && m_Attributes != null && m_Indices != null &&
                skinned.SkinMatrixBuffer != null && skinned.RtSkinKernel >= 0)
            {
                skinned.CollectRayTracing(m_SkinnedSources);
                bool topologyMatched = m_SkinnedSources.Count == m_SkinnedInstances.Count;
                if (topologyMatched)
                {
                    for (int i = 0; i < m_SkinnedSources.Count; i++)
                    {
                        var src = m_SkinnedSources[i];
                        if (!m_SkinnedInstanceById.TryGetValue(src.rendererId, out SkinnedRtInstanceState state) ||
                            state.mesh != src.mesh || state.vertexCount != src.vertexCount ||
                            state.restVertexBuffer != src.restVertexBuffer)
                        {
                            topologyMatched = false;
                            break;
                        }
                    }
                }
                if (!topologyMatched)
                {
                    m_SkinnedTopologyVersion = -1;
                    Rebuild(cmd, scene, skinned, GeometryCatalog.Instance);
                    return;
                }

                IntPtr vbPtr = m_SkinnedPositions.GetNativeBufferPtr();
                IntPtr ibPtr = m_Indices.GetNativeBufferPtr();
                if (vbPtr != IntPtr.Zero && ibPtr != IntPtr.Zero)
                {
                    for (int i = 0; i < m_SkinnedSources.Count; i++)
                    {
                        var src = m_SkinnedSources[i];
                        SkinnedRtInstanceState state = m_SkinnedInstanceById[src.rendererId];
                        bool poseChanged = src.poseVersion != state.lastPoseVersion;
                        bool transformOrMaskChanged = src.castShadows != state.castShadows ||
                            MatricesDiffer(in src.localToWorld, in state.lastLocalToWorld);
                        if (!poseChanged && !transformOrMaskChanged)
                            continue;

                        if (poseChanged)
                        {
                            state.lastPoseVersion = src.poseVersion;
                            skinned.DispatchRayTracingSkin(cmd, src.restVertexBuffer, src.vertexCount,
                                src.boneOffset, src.boneCount, m_SkinnedPositions, state.positionOffset,
                                m_Attributes, state.attributeOffset);
                        }

                        uint newMask = MaskGI | (src.castShadows ? MaskShadow : 0u);
                        if (transformOrMaskChanged)
                        {
                            state.lastLocalToWorld = src.localToWorld;
                            state.castShadows = src.castShadows;
                        }

                        for (int s = 0; s < state.submeshes.Count; s++)
                        {
                            SkinnedRtSubmesh sub = state.submeshes[s];
                            if (sub.blasHandle == 0u)
                                continue;
                            if (transformOrMaskChanged)
                            {
                                sub.tlasMask = newMask;
                                state.submeshes[s] = sub;
                                var upd = new NativeRtTlasTransformUpdate
                                {
                                    instanceIndex = (uint)sub.tlasInstanceIndex,
                                    mask = sub.tlasMask,
                                    flags = sub.tlasFlags,
                                    instanceId = sub.tlasInstanceId
                                };
                                upd.SetTransform(in src.localToWorld);
                                m_NativeTransformUpdates.Add(upd);
                                if (sub.tlasInstanceIndex >= 0 && sub.tlasInstanceIndex < m_NativeInstances.Count)
                                {
                                    NativeRtTlasInstance inst = m_NativeInstances[sub.tlasInstanceIndex];
                                    inst.mask = sub.tlasMask;
                                    inst.SetTransform(in src.localToWorld);
                                    m_NativeInstances[sub.tlasInstanceIndex] = inst;
                                }
                            }

                            if (poseChanged)
                            {
                                m_SingleSubmeshScratch[0] = new NativeRtBlasSubmesh
                                {
                                    vertexBuffer = vbPtr,
                                    vertexByteOffset = (uint)(state.positionOffset * kPositionStrideBytes),
                                    vertexCount = (uint)state.vertexCount,
                                    vertexStride = kPositionStrideBytes,
                                    opaque = sub.masked ? 0u : 1u,
                                    indexBuffer = ibPtr,
                                    indexByteOffset = (uint)sub.indexOffset * kUintStrideBytes,
                                    indexCount = (uint)sub.indexCount,
                                    indexFormat = 0u
                                };
                                uint blasTok = m_Settings.allowRefit
                                    ? NativeRayTracing.StageBlasRefit(sub.blasHandle, m_SingleSubmeshScratch, 1)
                                    : NativeRayTracing.StageBlasBuild(sub.blasHandle, m_SingleSubmeshScratch, 1, NativeRayTracing.BlasFlagPreferFastBuild);
                                if (blasTok != 0u)
                                {
                                    batchToken = blasTok;
                                    anySkinnedBlasUpdated = true;
                                }
                            }
                        }
                    }
                }
            }

            // 3. Submit one batched TLAS refit (or full rebuild if refit is disabled).
            bool hasTransforms = m_NativeTransformUpdates.Count > 0;
            if (hasTransforms || anySkinnedBlasUpdated)
            {
                m_LastDynamicMoveFrame = frame;
                uint tlasTok = 0u;
                if (m_Settings.allowRefit)
                {
                    m_TlasMarkedDynamic = true;
                    if (hasTransforms)
                    {
                        if (m_NativeTransformUpload.Length < m_NativeTransformUpdates.Count)
                            m_NativeTransformUpload = new NativeRtTlasTransformUpdate[Mathf.NextPowerOfTwo(Math.Max(kMinNativeTransformUploadCapacity, m_NativeTransformUpdates.Count))];
                        m_NativeTransformUpdates.CopyTo(m_NativeTransformUpload);
                        tlasTok = NativeRayTracing.StageTlasTransforms(m_NativeTransformUpload, m_NativeTransformUpdates.Count);
                    }
                    else
                    {
                        tlasTok = NativeRayTracing.StageTlasRefit();
                    }
                }
                else if (m_NativeInstances.Count > 0)
                {
                    if (m_NativeInstanceUpload.Length < m_NativeInstances.Count)
                        m_NativeInstanceUpload = new NativeRtTlasInstance[Mathf.NextPowerOfTwo(Math.Max(kMinNativeInstanceUploadCapacity, m_NativeInstances.Count))];
                    m_NativeInstances.CopyTo(m_NativeInstanceUpload);
                    m_TlasMarkedDynamic = false;
                    tlasTok = NativeRayTracing.StageTlasBuild(m_NativeInstanceUpload, m_NativeInstances.Count, allowUpdate: false);
                }
                if (tlasTok != 0u)
                    batchToken = tlasTok;
                if (batchToken != 0u)
                    NativeRayTracing.IssueBuild(cmd, batchToken);
            }
            else if (m_TlasMarkedDynamic && m_UpdatableMeshes.Count == 0 && m_SkinnedInstances.Count == 0 &&
                     m_NativeInstances.Count > 0 && frame - m_LastDynamicMoveFrame >= kStaticTlasReoptimizeFrames)
            {
                if (m_NativeInstanceUpload.Length < m_NativeInstances.Count)
                    m_NativeInstanceUpload = new NativeRtTlasInstance[Mathf.NextPowerOfTwo(Math.Max(kMinNativeInstanceUploadCapacity, m_NativeInstances.Count))];
                m_NativeInstances.CopyTo(m_NativeInstanceUpload);
                uint optTok = NativeRayTracing.StageTlasBuild(m_NativeInstanceUpload, m_NativeInstances.Count, allowUpdate: false);
                if (optTok != 0u)
                    NativeRayTracing.IssueBuild(cmd, optTok);
                m_TlasMarkedDynamic = false;
            }
        }

        void ApplyUnityMoves(CommandBuffer cmd, SceneSystem scene)
        {
            if (m_TransformVersion == scene.DistanceFieldTransformVersion)
                return;
            m_Moves.Clear();
            if (!scene.TryGetFieldMoves(m_TransformVersion, m_Moves))
            {
                m_SceneVersion = -1;
                Rebuild(cmd, scene, null, GeometryCatalog.Instance);
                return;
            }
            m_TransformVersion = scene.DistanceFieldTransformVersion;
            if (m_Structure == null)
                return;
            foreach (EntityId id in m_Moves)
            {
                if (!m_Handles.TryGetValue(id, out var handles) || !scene.TryGetFieldTransform(id, out Matrix4x4 matrix))
                    continue;
                foreach (int handle in handles)
                {
                    m_Structure.UpdateInstanceTransform(handle, matrix);
                    m_StructureDirty = true;
                }
            }
        }

        int GetRecord(RayTracingGeometry geometry, int submesh, Material material, Material bounceFallback)
        {
            var key = (geometry, submesh, material, bounceFallback);
            if (m_RecordIndex.TryGetValue(key, out int index))
                return index;
            PoolRange range = m_Pool[geometry];
            index = AddMaterialRecord((uint)(range.index + geometry.submeshStart[submesh]), (uint)range.vertex, material, bounceFallback);
            if (index >= 0)
                m_RecordIndex.Add(key, index);
            return index;
        }

        int AddMaterialRecord(uint indexOffset, uint vertexOffset, Material material, Material bounceFallback)
        {
            int slot = m_Materials.Acquire(material);
            if (slot < 0)
                return -1;
            m_Acquired.Add(material);
            m_BounceFallbacks.Add(bounceFallback);

            bool foliage = material.HasFloat(ShaderIDs.MatFoliage) && material.GetFloat(ShaderIDs.MatFoliage) > 0.5f;
            bool twoSided = foliage || (material.HasFloat(ShaderIDs.MatCull) && Mathf.Approximately(material.GetFloat(ShaderIDs.MatCull), (float)CullMode.Off));
            bool masked = material.IsKeywordEnabled("_ALPHATEST_ON") || (material.HasFloat(ShaderIDs.MatAlphaClip) && material.GetFloat(ShaderIDs.MatAlphaClip) > 0.5f);
            Color albedo = material.HasColor(ShaderIDs.MatBaseColor) ? material.GetColor(ShaderIDs.MatBaseColor)
                : material.HasColor(ShaderIDs.MatColor) ? material.GetColor(ShaderIDs.MatColor) : Color.white;
            albedo = albedo.linear;
            float metallic = material.HasFloat(ShaderIDs.MatMetallic) ? Mathf.Clamp01(material.GetFloat(ShaderIDs.MatMetallic)) : 0f;
            float roughness = ReadPerceptualRoughness(material);
            float specular = material.HasFloat(ShaderIDs.MatSpecular) ? Mathf.Clamp01(material.GetFloat(ShaderIDs.MatSpecular)) : kDefaultSpecular;
            float diffuseWeight = 1f - metallic;
            Color emission = material.IsKeywordEnabled("_EMISSION") && material.HasColor(ShaderIDs.MatEmissionColor)
                ? material.GetColor(ShaderIDs.MatEmissionColor).linear : Color.black;
            float translucency = foliage && material.HasFloat(ShaderIDs.MatTranslucency)
                ? Mathf.Clamp01(material.GetFloat(ShaderIDs.MatTranslucency)) : 0f;

            int textureId = BaseTexturePropertyId(material);
            Vector4 st = new Vector4(1f, 1f, 0f, 0f);
            if (textureId != 0)
            {
                Vector2 scale = material.GetTextureScale(textureId), offset = material.GetTextureOffset(textureId);
                st = new Vector4(scale.x, scale.y, offset.x, offset.y);
            }

            int index = m_Records.Count;
            var record = new GpuGeometry
            {
                indexOffset = indexOffset,
                vertexOffset = vertexOffset,
                materialSlot = (uint)slot,
                flags = (twoSided ? FlagTwoSided : 0u) | (foliage ? FlagFoliage : 0u) | (masked ? FlagMasked : 0u),
                albedo = new Vector4(SanitizeChannel(albedo.r), SanitizeChannel(albedo.g), SanitizeChannel(albedo.b), AlbedoSlice(material, textureId)),
                emission = new Vector4(SanitizeChannel(emission.r), SanitizeChannel(emission.g), SanitizeChannel(emission.b), translucency),
                albedoST = st,
                pbr = new Vector4(metallic, roughness, specular, 0f),
                giDiffuse = new Vector4(0f, 0f, 0f, diffuseWeight)
            };
            m_Records.Add(record);
            return index;
        }

        static float ReadPerceptualRoughness(Material material)
        {
            if (material.IsKeywordEnabled("_USE_ROUGHNESS") && material.HasFloat(ShaderIDs.MatRoughness))
                return Mathf.Clamp01(material.GetFloat(ShaderIDs.MatRoughness));
            if (material.HasFloat(ShaderIDs.MatSmoothness))
                return 1f - Mathf.Clamp01(material.GetFloat(ShaderIDs.MatSmoothness));
            if (material.HasFloat(ShaderIDs.MatRoughness))
                return Mathf.Clamp01(material.GetFloat(ShaderIDs.MatRoughness));
            return kDefaultRoughness;
        }

        SdfMaterialTable.MaterialData GIBounceMaterial(Material material)
        {
            if (!m_BounceMaterials.TryGetValue(material, out var data))
            {
                data = SdfMaterialTable.ReadMaterial(material, m_Colors, sampleBaseMap: false);
                m_BounceMaterials.Add(material, data);
            }
            return data;
        }

        void SetGIBounceMaterial(ref GpuGeometry record, Material material, Material fallback)
        {
            var data = GIBounceMaterial(material);
            Vector4 tint = data.bounceAlbedo.w > 0.5f || fallback == null
                ? data.bounceAlbedo : GIBounceMaterial(fallback).bounceAlbedo;
            record.giDiffuse.x = SanitizeChannel(tint.x);
            record.giDiffuse.y = SanitizeChannel(tint.y);
            record.giDiffuse.z = SanitizeChannel(tint.z);
            record.giEmission = new Vector4(
                SanitizeChannel(data.emission.x),
                SanitizeChannel(data.emission.y),
                SanitizeChannel(data.emission.z),
                Mathf.Clamp01(!float.IsNaN(data.emission.w) && !float.IsInfinity(data.emission.w) ? data.emission.w : 0f));
            record.flags &= ~FlagGITwoSided;
            if (data.albedo.w > 0.5f)
                record.flags |= FlagGITwoSided;
        }

        internal void PrepareGIBounceMaterials(CommandBuffer cmd)
        {
            if (m_GIMaterialRevision == m_Colors.Revision)
                return;
            m_GIMaterialRevision = m_Colors.Revision;
            m_BounceMaterials.Clear();
            for (int i = 0; i < m_Records.Count; i++)
            {
                Material material = m_Acquired[i];
                if (material == null)
                    continue;
                var record = m_Records[i];
                SetGIBounceMaterial(ref record, material, m_BounceFallbacks[i]);
                m_Records[i] = record;
            }
            UploadRecords(cmd);
        }

        static int BaseTexturePropertyId(Material material)
        {
            for (int i = 0; i < s_BaseTextureIds.Length; i++)
            {
                int id = s_BaseTextureIds[i];
                if (material.HasTexture(id) && material.GetTexture(id) != null)
                    return id;
            }
            return 0;
        }

        float AlbedoSlice(Material material, int propertyId)
        {
            if (propertyId == 0)
                return -1f;
            if (m_AlbedoSlices.TryGetValue(material, out int slice))
                return slice;
            slice = m_AlbedoSlices.Count;
            m_AlbedoSlices.Add(material, slice);
            m_PendingAlbedo.Add((material, slice));
            return slice;
        }

        void UploadAlbedo(CommandBuffer cmd)
        {
            int atlasSize = RayTracingSettings.DefaultAlbedoAtlasResolution;
            int slices = Mathf.NextPowerOfTwo(Math.Max(1, m_AlbedoSlices.Count));
            if (m_AlbedoAtlas == null || m_AlbedoAtlas.volumeDepth < slices)
            {
                CameraRenderer.Release(ref m_AlbedoAtlas);
                int mipCount = (int)Mathf.Log(atlasSize, 2f) + 1;
                var desc = new RenderTextureDescriptor(atlasSize, atlasSize, GraphicsFormat.R8G8B8A8_SRGB, GraphicsFormat.None, mipCount)
                {
                    dimension = TextureDimension.Tex2DArray,
                    volumeDepth = slices,
                    useMipMap = true,
                    autoGenerateMips = false,
                    msaaSamples = 1
                };
                m_AlbedoAtlas = new RenderTexture(desc) { name = "GRRP Ray Tracing Albedo", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, hideFlags = HideFlags.HideAndDontSave };
                m_AlbedoAtlas.Create();
                m_PendingAlbedo.Clear();
                foreach (var pair in m_AlbedoSlices)
                    m_PendingAlbedo.Add((pair.Key, pair.Value));
            }
            if (m_PendingAlbedo.Count == 0)
                return;
            if (m_Utility == null)
                m_Utility = CoreUtils.CreateEngineMaterial(GRRPResources.Utility);
            int pass = m_Utility.FindPass("AlbedoExtract");
            foreach (var (material, slice) in m_PendingAlbedo)
            {
                cmd.SetRenderTarget(m_AlbedoAtlas, 0, CubemapFace.Unknown, slice);
                int propertyId = material != null ? BaseTexturePropertyId(material) : 0;
                Texture tex = propertyId != 0 ? material.GetTexture(propertyId) : null;
                cmd.SetGlobalTexture(ShaderIDs.SourceTexture, tex is Texture2D ? tex : Texture2D.whiteTexture);
                cmd.DrawProcedural(Matrix4x4.identity, m_Utility, pass, MeshTopology.Triangles, 3);
            }
            cmd.GenerateMips(m_AlbedoAtlas);
            m_PendingAlbedo.Clear();
        }

        void EnsurePool(CommandBuffer cmd)
        {
            bool needPositions = UsingNativeDXR;
            // If we switched into NativeDXR after pooling geometries in Unity mode, repopulate positions cleanly.
            if (needPositions && m_Pool.Count > 0 && m_Positions == null)
                ResetPool(cmd);
            else if (m_Pool.Count > kPoolResetMultiplier * m_Used.Count + kPoolResetSlack)
                ResetPool(cmd);

            int firstIndex = m_IndexEnd, firstAttribute = m_AttributeEnd, firstPosition = m_PositionEnd;
            foreach (var geometry in m_Used)
            {
                if (m_Pool.ContainsKey(geometry))
                    continue;
                int attributes = geometry.attributes.Length;
                int vertexCount = geometry.VertexCount;
                Grow(ref m_IndexData, m_IndexEnd + geometry.indices.Length);
                Grow(ref m_AttributeData, m_AttributeEnd + attributes);
                int vertexOffset = m_AttributeEnd / RayTracingGeometry.AttributeStride;

                if (needPositions)
                {
                    GrowPositions(ref m_PositionData, vertexOffset + vertexCount);
                    if (RayTracingGeometry.ExtractPositions(geometry.mesh, out Vector3[] verts) && verts != null)
                    {
                        int copyCount = Math.Min(vertexCount, verts.Length);
                        Array.Copy(verts, 0, m_PositionData, vertexOffset, copyCount);
                        if (copyCount < vertexCount)
                            Array.Clear(m_PositionData, vertexOffset + copyCount, vertexCount - copyCount);
                    }
                    else
                    {
                        Array.Clear(m_PositionData, vertexOffset, vertexCount);
                    }
                    m_PositionEnd = Math.Max(m_PositionEnd, vertexOffset + vertexCount);
                }

                m_Pool.Add(geometry, new PoolRange { index = m_IndexEnd, vertex = vertexOffset, vertexCount = vertexCount });
                Array.Copy(geometry.indices, 0, m_IndexData, m_IndexEnd, geometry.indices.Length);
                Array.Copy(geometry.attributes, 0, m_AttributeData, m_AttributeEnd, attributes);
                m_IndexEnd += geometry.indices.Length;
                m_AttributeEnd += attributes;
            }
            Upload(cmd, ref m_Indices, m_IndexData, firstIndex, m_IndexEnd, "GRRP Ray Tracing Indices");
            Upload(cmd, ref m_Attributes, m_AttributeData, firstAttribute, m_AttributeEnd, "GRRP Ray Tracing Attributes");
            if (needPositions)
                UploadPositions(cmd, ref m_Positions, m_PositionData, firstPosition, m_PositionEnd, "GRRP Ray Tracing Positions");
        }

        static void Grow(ref uint[] data, int count)
        {
            if (data.Length >= count)
                return;
            Array.Resize(ref data, Mathf.NextPowerOfTwo(Math.Max(count, kMinPoolArrayCapacity)));
        }

        static void GrowPositions(ref Vector3[] data, int count)
        {
            if (data.Length >= count)
                return;
            Array.Resize(ref data, Mathf.NextPowerOfTwo(Math.Max(count, kMinPoolArrayCapacity)));
        }

        static void Upload(CommandBuffer cmd, ref GraphicsBuffer buffer, uint[] data, int first, int end, string name)
        {
            if (buffer == null || buffer.count < Math.Max(kMinGpuBufferElements, end))
            {
                buffer?.Dispose();
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, Math.Max(kMinGpuBufferElements, data.Length), (int)kUintStrideBytes) { name = name };
                first = 0;
            }
            if (end > first)
                cmd.SetBufferData(buffer, data, first, first, end - first);
        }

        static void UploadPositions(CommandBuffer cmd, ref GraphicsBuffer buffer, Vector3[] data, int first, int end, string name)
        {
            if (buffer == null || buffer.count < Math.Max(kMinGpuBufferElements, end))
            {
                buffer?.Dispose();
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Math.Max(kMinGpuBufferElements, data.Length), kPositionStrideBytes) { name = name };
                first = 0;
            }
            if (end > first)
                cmd.SetBufferData(buffer, data, first, first, end - first);
        }

        static float SanitizeChannel(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && value > 0f ? value : 0f;

        void UploadRecords(CommandBuffer cmd)
        {
            int count = Math.Max(1, m_Records.Count);
            if (m_Geometries == null || m_Geometries.count < count)
            {
                m_Geometries?.Dispose();
                int capacity = Mathf.NextPowerOfTwo(count);
                m_Geometries = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, Marshal.SizeOf<GpuGeometry>()) { name = "GRRP Ray Tracing Geometries" };
                cmd.SetBufferData(m_Geometries, new GpuGeometry[capacity]);
            }
            if (m_Records.Count > 0)
                cmd.SetBufferData(m_Geometries, m_Records);
        }

        void UploadInstanceRecords(CommandBuffer cmd)
        {
            int count = Math.Max(1, m_InstanceToRecord.Count);
            if (m_InstanceRecords == null || m_InstanceRecords.count < count)
            {
                m_InstanceRecords?.Dispose();
                int capacity = Mathf.NextPowerOfTwo(count);
                m_InstanceRecords = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, (int)kUintStrideBytes) { name = "GRRP Ray Tracing Instance Records" };
                cmd.SetBufferData(m_InstanceRecords, new uint[capacity]);
            }
            if (m_InstanceToRecord.Count > 0)
                cmd.SetBufferData(m_InstanceRecords, m_InstanceToRecord);
        }

        // ---- Inline-Compute Binding (Unity DXR 1.1 & Lazy Bridge for Inline Effects) ----

        public bool TryBind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            if (!m_Ready || shader == null || kernel < 0)
                return false;
            if (UsingNativeDXR)
                EnsureUnityStructureSynced(cmd);
            if (m_Structure == null)
                return false;
            Bind(cmd, shader, kernel);
            return true;
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            if (UsingNativeDXR)
                EnsureUnityStructureSynced(cmd);
            if (m_Structure == null)
                return;
            m_Settings.GetRayStartBias(out float minRayStart, out float rayStartPixels, out float secondaryRayStart);
            cmd.SetRayTracingAccelerationStructure(shader, kernel, ShaderIDs.RtScene, m_Structure);
            cmd.SetComputeVectorParam(shader, ShaderIDs.RtParams, new Vector4(minRayStart, rayStartPixels, secondaryRayStart, m_HasMasked ? 1f : 0f));
            cmd.SetComputeVectorParam(shader, ShaderIDs.RtCounts, new Vector4(m_Records.Count, m_InstanceToRecord.Count, UsesSourceMeshes ? 1f : 0f, 0f));
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.RtGeometries, m_Geometries);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.RtInstanceRecords, m_InstanceRecords);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.RtIndices, m_Indices);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.RtAttributes, m_Attributes);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.RtMaterials, m_Materials.Buffer);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.RtAlphaAtlas, m_Materials.AlphaAtlas);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.RtAlbedoAtlas, m_AlbedoAtlas);
        }

        // ---- Native Packet Helpers ----

        static IntPtr TexPtr(Texture tex) => tex != null ? tex.GetNativeTexturePtr() : IntPtr.Zero;
        static IntPtr BufPtr(GraphicsBuffer buf) => buf != null ? buf.GetNativeBufferPtr() : IntPtr.Zero;

        void FillCommonNativePacket(ref NativeRtDispatchPacket packet, CameraRenderer renderer, uint rayGenIndex, uint width, uint height)
        {
            packet = default;
            packet.rayGenIndex = rayGenIndex;
            packet.width = width;
            packet.height = height;
            packet.depth = 1u;
            packet.flags = (m_Settings.shaderExecutionReordering ? NativeRayTracing.DispatchFlagUseSer : 0u) |
                NativeRayTracing.DispatchFlagDepthIsRenderBuffer |
                (!m_HasMasked ? NativeRayTracing.DispatchFlagSceneOpaqueOnly : 0u);

            packet.SetSrv(NativeRayTracing.SrvGeometries, BufPtr(m_Geometries), (uint)(m_Geometries != null ? m_Geometries.count : 0), kGpuGeometryStrideBytes);
            packet.SetSrv(NativeRayTracing.SrvInstanceRecords, BufPtr(m_InstanceRecords), (uint)(m_InstanceRecords != null ? m_InstanceRecords.count : 0), kUintStrideBytes);
            packet.SetSrv(NativeRayTracing.SrvIndices, BufPtr(m_Indices), (uint)(m_Indices != null ? m_Indices.count : 0), 0u);
            packet.SetSrv(NativeRayTracing.SrvAttributes, BufPtr(m_Attributes), (uint)(m_Attributes != null ? m_Attributes.count : 0), 0u);
            packet.SetSrv(NativeRayTracing.SrvMaterials, BufPtr(m_Materials.Buffer), (uint)(m_Materials.Buffer != null ? m_Materials.Buffer.count : 0), kMaterialSlotStrideBytes);
            packet.SetSrv(NativeRayTracing.SrvAlphaAtlas, TexPtr(m_Materials.AlphaAtlas));
            packet.SetSrv(NativeRayTracing.SrvAlbedoAtlas, TexPtr(m_AlbedoAtlas));

            m_Settings.GetRayStartBias(out float minRayStart, out float rayStartPixels, out float secondaryRayStart);
            packet.constants.rtParams = new Vector4(minRayStart, rayStartPixels, secondaryRayStart, m_HasMasked ? 1f : 0f);
            packet.constants.rtCounts = new Vector4(m_Records.Count, m_InstanceToRecord.Count, UsesSourceMeshes ? 1f : 0f,
                m_Settings.shaderExecutionReordering ? 1f : 0f);

            if (renderer != null)
            {
                Camera cam = renderer.Camera;
                Matrix4x4 relInvVP = renderer.RelativeInvViewProj;
                Matrix4x4 relVP = renderer.RelativeViewProj;
                packet.constants.SetMatrices(in relInvVP, in relVP);
                Vector3 origin = renderer.CameraOrigin;
                Vector3 worldPos = cam.transform.position;
                Vector3 forward = cam.transform.forward;
                float nearClip = SystemInfo.usesReversedZBuffer ? 1f : 0f;
                float uvTop = SystemInfo.graphicsUVStartsAtTop ? 1f : 0f;
                packet.constants.cameraOrigin = new Vector4(origin.x, origin.y, origin.z, nearClip);
                packet.constants.worldCameraPos = new Vector4(worldPos.x, worldPos.y, worldPos.z, uvTop);
                packet.constants.cameraForward = new Vector4(forward.x, forward.y, forward.z, renderer.FrameIndex % kFrameIndexCycle);
                packet.constants.screenSize = new Vector4(renderer.Width, renderer.Height, 1f / Mathf.Max(1, renderer.Width), 1f / Mathf.Max(1, renderer.Height));
                packet.constants.dispatchSize = new Vector4(width, height, 1f / Mathf.Max(1u, width), 1f / Mathf.Max(1u, height));
                Vector2 fp = renderer.SceneTracing.PixelFootprint;
                float projScale = 2f / (Mathf.Max(MinProjectionScale, Mathf.Abs(cam.projectionMatrix.m11)) * Mathf.Max(1, renderer.Height));
                packet.constants.pixelFootprint = new Vector4(fp.x, fp.y, cam.orthographic ? 1f : 0f, projScale);
            }
            else
            {
                packet.constants.dispatchSize = new Vector4(width, height, 1f / Mathf.Max(1u, width), 1f / Mathf.Max(1u, height));
            }
        }

        // ---- Seamless Unified Dispatch API (Zero Call-Site Backend Branching) ----

        public bool DispatchBVHDebug(CommandBuffer cmd, CameraRenderer renderer, RenderTexture output, float farPlane, bool normals)
        {
            if (!m_Ready || output == null || renderer == null)
                return false;

            if (UsingNativeDXR)
            {
                var packet = default(NativeRtDispatchPacket);
                FillCommonNativePacket(ref packet, renderer, NativeRayTracing.RayGenDebugBVH, (uint)renderer.Width, (uint)renderer.Height);
                packet.constants.softShadowRt = new Vector4(0f, 0f, farPlane, normals ? 1f : 0f);
                packet.SetUav(NativeRayTracing.UavColor, TexPtr(output));
                return NativeRayTracing.Dispatch(cmd, ref packet);
            }

            if (m_BVHDebugShader == null && UnitySupported)
            {
                m_BVHDebugShader = GRRPResources.GlobalIlluminationRayTraced;
                TryFindKernel(m_BVHDebugShader, "DebugBVH", out m_BVHDebugKernel);
            }
            if (m_BVHDebugKernel < 0 || !TryBind(cmd, m_BVHDebugShader, m_BVHDebugKernel))
                return false;
            cmd.SetComputeVectorParam(m_BVHDebugShader, s_BVHDebugParams, new Vector4(farPlane, normals ? 1f : 0f, 0f, 0f));
            cmd.SetComputeTextureParam(m_BVHDebugShader, m_BVHDebugKernel, s_BVHDebugOutput, output);
            cmd.DispatchCompute(m_BVHDebugShader, m_BVHDebugKernel, (renderer.Width + kComputeGroupSize - 1) / kComputeGroupSize, (renderer.Height + kComputeGroupSize - 1) / kComputeGroupSize, 1);
            return true;
        }

        public bool DispatchSoftShadows(CommandBuffer cmd, CameraRenderer renderer, GRRPWorld world,
            in Vector4 shadowParams, in Vector4 size, in Vector4 projection, in Vector4 rtParams,
            RenderTexture guideOutput, RenderTexture rawOutput)
        {
            if (!m_Ready || renderer == null || world == null || guideOutput == null || rawOutput == null)
                return false;

            int width = Mathf.Max(1, Mathf.RoundToInt(size.x));
            int height = Mathf.Max(1, Mathf.RoundToInt(size.y));

            if (UsingNativeDXR)
            {
                var packet = default(NativeRtDispatchPacket);
                FillCommonNativePacket(ref packet, renderer, NativeRayTracing.RayGenSoftShadows, (uint)width, (uint)height);
                Vector3 sunDir = world.Lighting.MainLightDirection;
                packet.constants.mainLightDir = new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f);
                packet.constants.pixelFootprint.z = projection.y;
                packet.constants.pixelFootprint.w = projection.x;
                packet.constants.softShadowParams = shadowParams;
                packet.constants.softShadowRt = rtParams;

                packet.SetSrv(NativeRayTracing.SrvGBuffer1, TexPtr(renderer.GBuffer1));
                packet.SetSrv(NativeRayTracing.SrvGBuffer2, TexPtr(renderer.GBuffer2));
                packet.SetSrv(NativeRayTracing.SrvDepth, renderer.DepthTarget.depthBuffer.GetNativeRenderBufferPtr());
                packet.SetUav(NativeRayTracing.UavColor, TexPtr(rawOutput));
                packet.SetUav(NativeRayTracing.UavAux0, TexPtr(guideOutput));
                return NativeRayTracing.Dispatch(cmd, ref packet);
            }

            if (m_SoftShadowsRtShader == null && UnitySupported)
            {
                m_SoftShadowsRtShader = GRRPResources.SoftShadowsRayTraced;
                TryFindKernel(m_SoftShadowsRtShader, "SampleShadows", out m_SoftShadowsRtKernel);
            }
            if (m_SoftShadowsRtKernel < 0 || !TryBind(cmd, m_SoftShadowsRtShader, m_SoftShadowsRtKernel))
                return false;

            cmd.SetComputeVectorParam(m_SoftShadowsRtShader, s_SoftShadowParams, shadowParams);
            cmd.SetComputeVectorParam(m_SoftShadowsRtShader, s_SoftShadowSize, size);
            cmd.SetComputeVectorParam(m_SoftShadowsRtShader, s_SoftShadowProjection, projection);
            cmd.SetComputeVectorParam(m_SoftShadowsRtShader, s_SoftShadowRayTracing, rtParams);
            cmd.SetComputeTextureParam(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, ShaderIDs.GBuffer1, renderer.GBuffer1);
            cmd.SetComputeTextureParam(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, ShaderIDs.GBuffer2, renderer.GBuffer2);
            cmd.SetComputeTextureParam(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, s_SoftShadowGuideOutput, guideOutput);
            cmd.SetComputeTextureParam(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, s_SoftShadowOutput, rawOutput);
            cmd.DispatchCompute(m_SoftShadowsRtShader, m_SoftShadowsRtKernel, (width + kComputeGroupSize - 1) / kComputeGroupSize, (height + kComputeGroupSize - 1) / kComputeGroupSize, 1);
            return true;
        }

        public bool DispatchPathTracing(CommandBuffer cmd, GRRPWorld world, CameraRenderer camera,
            CloudsEffect clouds, VolumetricFog volumetricFog, ComputeShader fallbackShader, int fallbackKernel,
            in PathTracingDispatchArgs args)
        {
            if (!m_Ready || world == null || camera == null)
                return false;

            int width = camera.Width;
            int height = camera.Height;

            if (UsingNativeDXR)
            {
                uint rayGen = args.writeRR ? NativeRayTracing.RayGenPathTraceRR : NativeRayTracing.RayGenPathTrace;
                var packet = default(NativeRtDispatchPacket);
                FillCommonNativePacket(ref packet, camera, rayGen, (uint)width, (uint)height);

                Vector3 sunDir = world.Lighting.MainLightDirection;
                Vector3 sunCol = world.Lighting.MainLightColor;
                packet.constants.mainLightDir = new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f);
                packet.constants.mainLightColor = new Vector4(sunCol.x, sunCol.y, sunCol.z, 1f);
                Sky skySettings = VolumeManager.instance.stack.GetComponent<Sky>();
                float sunSize = skySettings != null ? skySettings.sunSize.value : 1f;
                packet.constants.skyParams = new Vector4(world.Sky.Procedural ? 1f : 0f, sunSize, RenderSettings.reflectionIntensity, 0f);
                packet.constants.envDecode = Vector4.zero;

                packet.constants.ptParams0 = args.params0;
                packet.constants.ptParams1 = args.params1;
                packet.constants.ptConfig = new NativeRtUint4(args.spp, args.maxBounces, args.rrStartBounce, args.flags);
                packet.constants.ptMisc = new NativeRtUint4(args.frameIndex, args.debugView, args.punctualCount, args.hasSun);
                packet.constants.ptShadowParams = args.shadowParams;
                packet.constants.ptPreTraceParams = args.preTraceParams;

                // Screen depth hierarchy
                Texture screenHier = args.preTraceActive ? camera.SceneTracing.ScreenDepthTexture : null;
                int screenLevels = args.preTraceActive ? camera.SceneTracing.ScreenDepthLevels : 0;
                packet.constants.screenDepthConfig = screenHier != null
                    ? new NativeRtInt4(screenHier.width, screenHier.height, screenLevels, 0)
                    : new NativeRtInt4(1, 1, 0, 0);

                // Terrain tracing resources
                world.Terrain.GetTracingResources(enabled: true, out int terrainCount, out GraphicsBuffer terrainBuf,
                    out GraphicsBuffer terrainLayers, out Texture heightAtlas, out Texture terrainBounds, out Texture terrainAlbedo);
                packet.constants.terrainConfig = new NativeRtUint4((uint)terrainCount, (uint)camera.Camera.cullingMask, 0u, 0u);

                // Clouds resources
                clouds.GetLightingResources(out Vector4 cloudLayer, out Vector4 cloudFlags, out Vector4 cloudShadowParams,
                    out Texture cloudTexture, out Texture cloudShadow);
                packet.constants.cloudLayer = cloudLayer;
                packet.constants.cloudFlags = cloudFlags;
                packet.constants.cloudShadowParams = cloudShadowParams;

                // Fog resources
                packet.constants.fogParams = camera.FogParams;
                packet.constants.fogColor = camera.FogColor;
                packet.constants.fogSunParams = camera.FogSunParams;
                packet.constants.fogVolumeParams = volumetricFog.VolumeParams;

                // Bind SRVs (t8..t24)
                packet.SetSrv(NativeRayTracing.SrvGBuffer0, TexPtr(camera.GBuffer0));
                packet.SetSrv(NativeRayTracing.SrvGBuffer1, TexPtr(camera.GBuffer1));
                packet.SetSrv(NativeRayTracing.SrvGBuffer2, TexPtr(camera.GBuffer2));
                packet.SetSrv(NativeRayTracing.SrvDepth, camera.DepthTarget.depthBuffer.GetNativeRenderBufferPtr());
                packet.SetSrv(NativeRayTracing.SrvSkyRadiance, TexPtr(world.Sky.SkyRadiance));
                packet.SetSrv(NativeRayTracing.SrvAmbientSH, BufPtr(world.Sky.AmbientSH), (uint)(world.Sky.AmbientSH != null ? world.Sky.AmbientSH.count : 0), kFloat4StrideBytes);
                packet.SetSrv(NativeRayTracing.SrvPunctualLights, BufPtr(world.Lighting.LightBuffer), (uint)(world.Lighting.LightBuffer != null ? world.Lighting.LightBuffer.count : 0), kPunctualLightStrideBytes);
                packet.SetSrv(NativeRayTracing.SrvTerrains, BufPtr(terrainBuf), (uint)(terrainBuf != null ? terrainBuf.count : 0), kTerrainStrideBytes);
                packet.SetSrv(NativeRayTracing.SrvTerrainLayers, BufPtr(terrainLayers), (uint)(terrainLayers != null ? terrainLayers.count : 0), kUintStrideBytes);
                packet.SetSrv(NativeRayTracing.SrvHeightAtlas, TexPtr(heightAtlas));
                packet.SetSrv(NativeRayTracing.SrvTerrainBounds, TexPtr(terrainBounds));
                packet.SetSrv(NativeRayTracing.SrvTerrainAlbedo, TexPtr(terrainAlbedo));
                packet.SetSrv(NativeRayTracing.SrvCloudShadow, TexPtr(cloudShadow));
                packet.SetSrv(NativeRayTracing.SrvCloudTexture, TexPtr(cloudTexture));
                packet.SetSrv(NativeRayTracing.SrvFogVolume, TexPtr(volumetricFog.VolumeTexture));
                packet.SetSrv(NativeRayTracing.SrvScreenDepthHierarchy, TexPtr(screenHier));

                // Bind UAVs (u0..u7)
                packet.SetUav(NativeRayTracing.UavColor, TexPtr(args.colorTarget));
                if (args.writeRR)
                {
                    packet.SetUav(NativeRayTracing.UavAux0, TexPtr(args.rrDiffuseAlbedo));
                    packet.SetUav(NativeRayTracing.UavAux1, TexPtr(args.rrSpecularAlbedo));
                    packet.SetUav(NativeRayTracing.UavAux3, TexPtr(args.rrNormalRoughness));
                    packet.SetUav(NativeRayTracing.UavAuxScalar, TexPtr(args.rrSpecularHitDist));
                }
                else if (args.denoiseActive)
                {
                    packet.SetUav(NativeRayTracing.UavAux0, TexPtr(args.rawDiff));
                    packet.SetUav(NativeRayTracing.UavAux1, TexPtr(args.rawSpec));
                    packet.SetUav(NativeRayTracing.UavAux2, args.sunShadowActive ? TexPtr(args.rawShadow) : IntPtr.Zero);
                    packet.SetUav(NativeRayTracing.UavAux3, TexPtr(args.temporalGuide));
                    packet.SetUav(NativeRayTracing.UavAux4, args.needPrimaryBuffers ? TexPtr(args.primaryDiff) : IntPtr.Zero);
                    packet.SetUav(NativeRayTracing.UavAux5, args.needPrimaryBuffers ? TexPtr(args.primarySpec) : IntPtr.Zero);
                }

                return NativeRayTracing.Dispatch(cmd, ref packet);
            }

            if (fallbackShader == null || fallbackKernel < 0 || !TryBind(cmd, fallbackShader, fallbackKernel))
                return false;

            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.GBuffer0, camera.GBuffer0);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.GBuffer1, camera.GBuffer1);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.GBuffer2, camera.GBuffer2);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.Depth, camera.DepthTarget, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.Color, args.colorTarget);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, ShaderIDs.SkyRadiance, world.Sky.SkyRadiance);
            cmd.SetComputeBufferParam(fallbackShader, fallbackKernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
            cmd.SetComputeBufferParam(fallbackShader, fallbackKernel, ShaderIDs.PunctualLights, world.Lighting.LightBuffer);

            camera.SceneTracing.BindScreenDepth(cmd, fallbackShader, fallbackKernel, args.preTraceActive);
            world.Terrain.BindTracing(cmd, fallbackShader, fallbackKernel, camera.Camera.cullingMask, enabled: true, albedo: true);
            clouds.BindLighting(cmd, fallbackShader, fallbackKernel);
            volumetricFog.Bind(cmd, fallbackShader, fallbackKernel);

            if (args.writeRR)
            {
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtDiffuseAlbedo, args.rrDiffuseAlbedo);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtSpecularAlbedo, args.rrSpecularAlbedo);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtNormalRoughness, args.rrNormalRoughness);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtSpecularHitDist, args.rrSpecularHitDist);
            }
            else
            {
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtDiffOut, args.denoiseActive ? args.rawDiff : args.dummyRGBA);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtSpecOut, args.denoiseActive ? args.rawSpec : args.dummyRGBA);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtShadowOut, args.sunShadowActive ? args.rawShadow : args.dummyRG);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtGuideOut, args.denoiseActive ? args.temporalGuide : args.dummyRGBA);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtPrimaryDiffOut, args.needPrimaryBuffers ? args.primaryDiff : args.dummyRGBA);
                cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_PtPrimarySpecOut, args.needPrimaryBuffers ? args.primarySpec : args.dummyRGBA);
            }

            cmd.DispatchCompute(fallbackShader, fallbackKernel, (width + kComputeGroupSize - 1) / kComputeGroupSize, (height + kComputeGroupSize - 1) / kComputeGroupSize, 1);
            return true;
        }

        public bool DispatchVolumetricFog(CommandBuffer cmd, CameraRenderer renderer, GRRPWorld world,
            RenderTexture fogVolumeOut, in Vector4 volumeParams, in Vector4 gridParams, float maxShadowDistance,
            ComputeShader fallbackShader, int fallbackKernel)
        {
            if (!m_Ready || cmd == null || renderer == null || world == null || fogVolumeOut == null)
                return false;

            int width = Mathf.Max(1, Mathf.RoundToInt(gridParams.x));
            int height = Mathf.Max(1, Mathf.RoundToInt(gridParams.y));

            if (UsingNativeDXR)
            {
                var packet = default(NativeRtDispatchPacket);
                FillCommonNativePacket(ref packet, renderer, NativeRayTracing.RayGenVolumetricFog, (uint)width, (uint)height);

                Vector3 sunDir = world.Lighting.MainLightDirection;
                Vector3 sunCol = world.Lighting.MainLightColor;
                packet.constants.mainLightDir = new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f);
                packet.constants.mainLightColor = new Vector4(sunCol.x, sunCol.y, sunCol.z, 1f);
                packet.constants.fogParams = renderer.FogParams;
                packet.constants.fogColor = renderer.FogColor;
                packet.constants.fogSunParams = new Vector4(
                    renderer.FogSunParams.x,
                    renderer.FogSunParams.y,
                    maxShadowDistance,
                    renderer.FrameIndex % kFrameIndexCycle);
                packet.constants.fogVolumeParams = volumeParams;

                world.Terrain.GetTracingResources(enabled: true, out int terrainCount, out GraphicsBuffer terrainBuf,
                    out GraphicsBuffer terrainLayers, out Texture heightAtlas, out Texture terrainBounds, out _);
                packet.constants.terrainConfig = new NativeRtUint4((uint)terrainCount, (uint)renderer.Camera.cullingMask, 0u, 0u);

                packet.SetSrv(NativeRayTracing.SrvAmbientSH, BufPtr(world.Sky.AmbientSH),
                    (uint)(world.Sky.AmbientSH != null ? world.Sky.AmbientSH.count : 0), kFloat4StrideBytes);
                packet.SetSrv(NativeRayTracing.SrvTerrains, BufPtr(terrainBuf),
                    (uint)(terrainBuf != null ? terrainBuf.count : 0), kTerrainStrideBytes);
                packet.SetSrv(NativeRayTracing.SrvTerrainLayers, BufPtr(terrainLayers),
                    (uint)(terrainLayers != null ? terrainLayers.count : 0), kUintStrideBytes);
                packet.SetSrv(NativeRayTracing.SrvHeightAtlas, TexPtr(heightAtlas));
                packet.SetSrv(NativeRayTracing.SrvTerrainBounds, TexPtr(terrainBounds));
                packet.SetUav(NativeRayTracing.UavFogVolume, TexPtr(fogVolumeOut));
                return NativeRayTracing.Dispatch(cmd, ref packet);
            }

            if (fallbackShader == null || fallbackKernel < 0 || !TryBind(cmd, fallbackShader, fallbackKernel))
                return false;

            cmd.SetComputeVectorParam(fallbackShader, s_FogVolumeParams, volumeParams);
            cmd.SetComputeVectorParam(fallbackShader, s_FogGrid, gridParams);
            cmd.SetComputeVectorParam(fallbackShader, s_FogRtParams, new Vector4(maxShadowDistance, renderer.FrameIndex % kFrameIndexCycle, 0f, 0f));
            cmd.SetComputeBufferParam(fallbackShader, fallbackKernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
            world.Terrain.BindTracing(cmd, fallbackShader, fallbackKernel, renderer.Camera.cullingMask, enabled: true, albedo: false);
            cmd.SetComputeTextureParam(fallbackShader, fallbackKernel, s_FogVolumeOut, fogVolumeOut);
            cmd.DispatchCompute(fallbackShader, fallbackKernel, (width + kComputeGroupSize - 1) / kComputeGroupSize, (height + kComputeGroupSize - 1) / kComputeGroupSize, 1);
            return true;
        }

        // Native DXR 1.2 inline-RayQuery batch ray-tracing primitives for general-purpose GPU passes.
        public bool TraceRayBatchClosest(CommandBuffer cmd, GraphicsBuffer rays, GraphicsBuffer outHits, int rayCount)
        {
            if (!UsingNativeDXR || !m_Ready || cmd == null || rays == null || outHits == null || rayCount <= 0)
                return false;
            var packet = default(NativeRtDispatchPacket);
            FillCommonNativePacket(ref packet, null, NativeRayTracing.RayGenTraceClosestBatch, (uint)rayCount, 1u);
            packet.SetSrv(NativeRayTracing.SrvNativeRays, BufPtr(rays), (uint)rayCount, kNativeRayStrideBytes);
            packet.SetUav(NativeRayTracing.UavRayHits, BufPtr(outHits), (uint)rayCount, kNativeHitStrideBytes);
            return NativeRayTracing.Dispatch(cmd, ref packet);
        }

        public bool TraceRayBatchOcclusion(CommandBuffer cmd, GraphicsBuffer rays, GraphicsBuffer outOcclusion, int rayCount)
        {
            if (!UsingNativeDXR || !m_Ready || cmd == null || rays == null || outOcclusion == null || rayCount <= 0)
                return false;
            var packet = default(NativeRtDispatchPacket);
            FillCommonNativePacket(ref packet, null, NativeRayTracing.RayGenTraceOcclusionBatch, (uint)rayCount, 1u);
            packet.SetSrv(NativeRayTracing.SrvNativeRays, BufPtr(rays), (uint)rayCount, kNativeRayStrideBytes);
            packet.SetUav(NativeRayTracing.UavOcclusion, BufPtr(outOcclusion), (uint)rayCount, kUintStrideBytes);
            return NativeRayTracing.Dispatch(cmd, ref packet);
        }

        public void Dispose()
        {
            ReleaseNativeScene(null);
            foreach (Material material in m_Acquired)
                m_Materials.Release(material);
            m_Acquired.Clear();
            ReleaseRuntimeGeometries();
            ReleaseUnityStructure();
            m_Geometries?.Dispose();
            m_Geometries = null;
            m_InstanceRecords?.Dispose();
            m_InstanceRecords = null;
            ResetPool();
            CameraRenderer.Release(ref m_AlbedoAtlas);
            CoreUtils.Destroy(m_HitMaterial);
            CoreUtils.Destroy(m_Utility);
        }
    }
}
