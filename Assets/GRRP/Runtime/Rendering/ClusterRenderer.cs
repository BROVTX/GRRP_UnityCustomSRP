using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [StructLayout(LayoutKind.Sequential, Size = 512)]
    struct ViewConstants
    {
        public Matrix4x4 viewProj;
        public Vector4 viewPosition;
        public Vector4 viewportSize;
        public Vector4 rasterParams;
        public Matrix4x4 prevViewProj;
        public Vector4 plane0;
        public Vector4 plane1;
        public Vector4 plane2;
        public Vector4 plane3;
        public Vector4 plane4;
        public Vector4 plane5;
        public Vector4 lodParams;
        public Vector4 hizParams;
        public uint flags;
        public uint cullingMask;
        public uint cullPass;
        public uint viewIndex;
        public Vector4 lodOrigin;
        public Vector4 virtualView;
        public Vector4 virtualCull;
        public Vector4 rasterOrigin;
        public Vector4 prevRasterOrigin;
        public Vector4 orthographicDirection;
        public Vector4 voxelJitter;
        public Vector4 windParams0;
        public Vector4 windParams1;
    }

    struct ClusterView
    {
        public Matrix4x4 viewProj;
        public Matrix4x4 prevViewProj;
        public Matrix4x4 cullingViewProj;
        public Vector3 position;
        public Vector3 lodOrigin;
        public Vector3 rasterOrigin;
        public Vector3 prevRasterOrigin;
        public Vector3 orthographicDirection;
        public bool ortho;
        public bool shadow;
        public int width;
        public int height;
        public float lodScale;
        public float voxelScale;
        public float voxelCoverage;
        public Vector2 voxelJitter;
        public float cameraLodScale;
        public float nearPlane;
        public float normalBias;
        public uint cullingMask;
        public uint frameIndex;
        public float windingSign;
        public int virtualLevelCount;
        public float wpoShadowDistance;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuVirtualShadowView
    {
        public Matrix4x4 viewProj;
        public Vector4 plane0;
        public Vector4 plane1;
        public Vector4 plane2;
        public Vector4 plane3;
        public Vector4 plane4;
        public Vector4 plane5;
        public Vector4 lodParams;
        public Vector4 cull;
        public int level;
        public int originX;
        public int originY;
        public int poolPagesX;
    }

    struct VirtualShadowTargets
    {
        public GraphicsBuffer pageTable;
        public GraphicsBuffer pageMask;
        public GraphicsBuffer views;
        public RenderTexture pool;
    }

    struct ClusterTargets
    {
        public RenderTexture visibility;
        public RenderTexture depth;
        public RenderTexture hiZ;
        public bool hiZValid;
        public RectInt viewport;
        public RectInt boundTarget;
        // Full resolution fragment counter of the overdraw debug view, or null.
        public RenderTexture overdraw;
        // R32_UInt depth bits and visibility shared by the software raster lists.
        public RenderTexture softwareDepth;
        public RenderTexture softwareVisibility;
        public NativeBindingSource softwarePacked, softwareHiZ;
        public RenderTexture tessellation;
        public GRRPDebugView tessellationDebug;
    }

    // Clusters that passed culling in one camera view, over both culling passes and all lists.
    struct VisibleClusterCounts
    {
        public bool valid;
        public int total;
        public int voxels;
        public int softwareCandidates;
        public int softwareFallbacks;
    }

    sealed class ClusterRenderer : IDisposable
    {
        public const int ListCount = 8;
        const int kHardwareListCount = 4;
        const int kTriangleListCount = 2;
        const int kRasterArgsStride = 20;
        // Raster lists, matching GRRP_LIST_* in GeometryData.hlsl.
        public const int ListOpaque = 0, ListMasked = 1, ListVoxel = 2, ListTerrain = 3;
        // Profiling: raster lists of the camera view (bit per GRRP_LIST_*).
        public const int ListSoftwareOpaque = 4, ListSoftwareMasked = 5, ListImpostor = 6;
        internal const uint HardwareListMask = (1u << kHardwareListCount) - 1u;
        internal const uint SoftwareTriangleMask = (1u << ListSoftwareOpaque) | (1u << ListSoftwareMasked);
        const uint kHardwareTriangles = (1u << ListOpaque) | (1u << ListMasked);
        const uint kImpostorListMask = 1u << ListImpostor;
        const uint kVoxelListMask = 1u << ListVoxel;
        internal static uint DebugListMask = HardwareListMask;

        internal static int RasterArgsOffset(int pass, int list) => (pass * ListCount + list) * kRasterArgsStride;
        internal static int FallbackArgsOffset(int pass, int list) => (2 * ListCount + pass * kTriangleListCount + list) * kRasterArgsStride;
        const int kViewSlots = 32;
        const int kCounterWords = 32;
        // Virtual shadow counters start after the per-view counters. The transient cursor
        // follows them and survives ClearCounters between views of the same camera.
        const int kTransientCounterWord = kCounterWords + VirtualShadowMap.RasterPageWords;

        readonly GRRPAsset m_Asset;
        readonly GeometryRegistry m_Geometry;
        readonly SceneSystem m_Scene;
        readonly MaterialRegistry m_Materials;
        readonly SoftwareRasterizer m_SoftwareRasterizer = new SoftwareRasterizer();
        readonly NativeSoftwareRasterizer m_NativeSoftwareRasterizer = new NativeSoftwareRasterizer();
        readonly TessellationRasterizer m_TessellationRasterizer = new TessellationRasterizer();
        static readonly int s_TessListMask = Shader.PropertyToID("_GRRPTessListMask");
        static readonly int s_TessShadowPartition = Shader.PropertyToID("_GRRPTessShadowPartition");
        const int kTessellationCasters = 1;
        const int kOtherCasters = 2;
        Matrix4x4 m_TessLodViewProj;
        Vector4 m_TessLodOrigin, m_TessLodScreen;
        bool m_TessellateShadows;
        internal bool TessellateShadows => m_TessellateShadows;
        internal int TessVisibleBase => (ListCount - 1) * m_ListCapacity;
        int ShadowTessVisibleBase => TessVisibleBase + TessellationRasterizer.ClusterCapacity;
        readonly TerrainSystem m_Terrain;

        readonly GraphicsBuffer m_ViewConstants;
        readonly GraphicsBuffer m_Counters;
        readonly GraphicsBuffer m_DispatchArgs;
        readonly GraphicsBuffer m_RasterArgs;
        readonly GraphicsBuffer m_NodeQueue;
        readonly GraphicsBuffer m_GroupList;
        readonly GraphicsBuffer m_PostClusters;
        readonly GraphicsBuffer m_Visible;
        readonly GraphicsBuffer m_VisiblePages;
        readonly GpuBuffer m_PostInstances;
        readonly GpuBuffer m_VisibleChunks;
        readonly GraphicsBuffer m_TileCounts;
        readonly GraphicsBuffer m_TileCursors;
        readonly GraphicsBuffer m_MaterialTiles;
        readonly GraphicsBuffer m_ResolveArgs;
        const int kAssemblyWorkCapacity = 1 << 15;
        readonly GraphicsBuffer m_AssemblyWork;
        static readonly uint[] s_TransientZero = { 0u };
        readonly GraphicsBuffer m_EmptyPageMask;
        readonly GraphicsBuffer m_EmptyViews;
        GraphicsBuffer m_PageMask;
        GraphicsBuffer m_VirtualViews;
        GraphicsBuffer m_TileList;
        NativeArray<ViewConstants> m_ViewData;
        int m_ViewSlot;
        readonly int m_ListCapacity;
        readonly int m_NodeCapacity;
        readonly int m_GroupCapacity;
        readonly int m_PostClusterCapacity;
        readonly NativeBindingSource[] m_NativeBindings = new NativeBindingSource[NativeRaster.BindingCount];
        int m_BindingsVersion = -1;
        IntPtr m_ViewConstantsPointer;
        IntPtr m_RasterArgsPointer;

        readonly ComputeShader m_Culling;
        readonly ComputeShader m_HiZ;
        static readonly int s_VoxelOcclusion = Shader.PropertyToID("_VoxelOcclusion");
        static readonly int s_FoliageTriangleErrorScale = Shader.PropertyToID("_FoliageTriangleErrorScale");
        static readonly int s_ImpostorPixels = Shader.PropertyToID("_ImpostorPixels");
        static readonly int s_SoftwareTrianglePixels = Shader.PropertyToID("_SoftwareTrianglePixels");
        static readonly int s_WindParams0 = Shader.PropertyToID("_GRRPWindParams0");
        static readonly int s_WindParams1 = Shader.PropertyToID("_GRRPWindParams1");
        Vector4 m_WindParams0;
        Vector4 m_WindParams1;
        float m_WpoTime;
        float m_PrevWpoTime;
        bool m_WpoTimeInitialized;
        static readonly int s_SourceVisibility = Shader.PropertyToID("_SourceVisibility");
        static readonly int s_RasterArgs = Shader.PropertyToID("_GRRPRasterArgs");
        readonly ComputeShader m_Classify;
        readonly int kClearCounters, kClearRequestBits, kCullInstances, kAdvanceNodes, kCullNodes, kPrepareGroups, kCullClusters, kPreparePostPass, kCullPostClusters, kBuildRasterArgs;
        readonly int kPrepareAssemblies, kExpandAssemblies, kCullChunks, kPrepareChunks;
        readonly int kCopyDepth, kDownsample, kFoliageDownsample;
        readonly int kClearCounts, kCountTiles, kCountVoxelTiles, kPrefixSum, kWriteTiles;

        public ClusterRenderer(GRRPAsset asset, GeometryRegistry geometry, SceneSystem scene, MaterialRegistry materials, TerrainSystem terrain)
        {
            m_Asset = asset;
            m_Geometry = geometry;
            m_Scene = scene;
            m_Materials = materials;
            m_Terrain = terrain;

            m_ListCapacity = Mathf.Clamp(asset.geometry.maxVisibleClusters, 1 << 14, 1 << 22);
            m_NodeCapacity = m_ListCapacity;
            m_GroupCapacity = m_ListCapacity / 2;
            m_PostClusterCapacity = m_ListCapacity / 2;

            m_ViewConstants = new GraphicsBuffer(GraphicsBuffer.Target.Constant, kViewSlots, 512) { name = "GRRP View Constants" };
            m_ViewData = new NativeArray<ViewConstants>(kViewSlots, Allocator.Persistent);
            // VSM records dropped cluster-page pairs after the regular view counters.
            m_Counters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, kTransientCounterWord + 1, sizeof(uint)) { name = "GRRP Cull Counters" };
            m_DispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 48, 4) { name = "GRRP Dispatch Args" };
            m_RasterArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 2 * (ListCount + kTriangleListCount) * kRasterArgsStride / 4, 4) { name = "GRRP Raster Args" };
            m_NodeQueue = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_NodeCapacity, 8) { name = "GRRP Node Queue" };
            m_GroupList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_GroupCapacity, 8) { name = "GRRP Group List" };
            m_PostClusters = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_PostClusterCapacity, 8) { name = "GRRP Post Clusters" };
            m_Visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, ShadowTessVisibleBase + TessellationRasterizer.ClusterCapacity, 8) { name = "GRRP Visible Clusters" };
            m_VisiblePages = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_ListCapacity * kHardwareListCount, 4) { name = "GRRP Visible Shadow Pages" };
            m_PostInstances = new GpuBuffer("GRRP Post Instances", GraphicsBuffer.Target.Structured, 4, 1024);
            m_VisibleChunks = new GpuBuffer("GRRP Visible Instance Chunks", GraphicsBuffer.Target.Structured, 4, 1024);
            m_TileCounts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, materials.SlotCapacity, 4) { name = "GRRP Tile Counts" };
            m_TileCursors = new GraphicsBuffer(GraphicsBuffer.Target.Structured, materials.SlotCapacity, 4) { name = "GRRP Tile Cursors" };
            m_MaterialTiles = new GraphicsBuffer(GraphicsBuffer.Target.Structured, materials.SlotCapacity, 8) { name = "GRRP Material Tiles" };
            m_ResolveArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, materials.SlotCapacity * 4, 4) { name = "GRRP Resolve Args" };
            m_EmptyPageMask = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "GRRP Empty Page Mask" };
            m_AssemblyWork = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kAssemblyWorkCapacity, 16) { name = "GRRP Assembly Work" };
            m_EmptyViews = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, Marshal.SizeOf<GpuVirtualShadowView>()) { name = "GRRP Empty Shadow Views" };

            m_Culling = GRRPResources.Culling;
            m_HiZ = GRRPResources.HiZ;
            m_Classify = GRRPResources.Classify;
            kClearCounters = m_Culling.FindKernel("ClearCounters");
            kClearRequestBits = m_Culling.FindKernel("ClearRequestBits");
            kCullInstances = m_Culling.FindKernel("CullInstances");
            kAdvanceNodes = m_Culling.FindKernel("AdvanceNodes");
            kCullNodes = m_Culling.FindKernel("CullNodes");
            kPrepareGroups = m_Culling.FindKernel("PrepareGroups");
            kCullClusters = m_Culling.FindKernel("CullClusters");
            kPreparePostPass = m_Culling.FindKernel("PreparePostPass");
            kCullPostClusters = m_Culling.FindKernel("CullPostClusters");
            kBuildRasterArgs = m_Culling.FindKernel("BuildRasterArgs");
            kPrepareAssemblies = m_Culling.FindKernel("PrepareAssemblies");
            kExpandAssemblies = m_Culling.FindKernel("ExpandAssemblies");
            kCullChunks = m_Culling.FindKernel("CullChunks");
            kPrepareChunks = m_Culling.FindKernel("PrepareChunks");
            kCopyDepth = m_HiZ.FindKernel("CopyDepth");
            kDownsample = m_HiZ.FindKernel("Downsample");
            kFoliageDownsample = m_HiZ.FindKernel("FoliageDownsample");
            kClearCounts = m_Classify.FindKernel("ClearCounts");
            kCountTiles = m_Classify.FindKernel("CountTiles");
            kCountVoxelTiles = m_Classify.FindKernel("CountVoxelTiles");
            kPrefixSum = m_Classify.FindKernel("PrefixSum");
            kWriteTiles = m_Classify.FindKernel("WriteTiles");
        }

        public GraphicsBuffer Visible => m_Visible;
        public GraphicsBuffer Counters => m_Counters;
        internal GraphicsBuffer RasterArgs => m_RasterArgs;

        VisibleClusterCounts m_VisibleCounts;
        bool m_VisibleCountsPending;
        int m_VisibilityPassCount;
        int m_ReadbackPassCount;

        // Latest result of RequestVisibleCounts; it lags the frame by the readback latency.
        internal VisibleClusterCounts VisibleCounts => m_VisibleCounts;

        // Reads back the cluster counts of the view culled last in cmd. At most one readback is in flight.
        internal void RequestVisibleCounts(CommandBuffer cmd)
        {
            if (m_VisibilityPassCount == 0 || m_VisibleCountsPending || !SystemInfo.supportsAsyncGPUReadback)
                return;
            m_VisibleCountsPending = true;
            m_ReadbackPassCount = m_VisibilityPassCount;
            int byteCount = FallbackArgsOffset(m_ReadbackPassCount, 0);
            cmd.RequestAsyncReadback(m_RasterArgs, byteCount, 0, OnVisibleCounts);
        }

        void OnVisibleCounts(AsyncGPUReadbackRequest request)
        {
            m_VisibleCountsPending = false;
            if (request.hasError)
                return;
            var data = request.GetData<uint>();
            var counts = new VisibleClusterCounts { valid = true };
            for (int pass = 0; pass < m_ReadbackPassCount; pass++)
            {
                for (int list = 0; list < ListCount; list++)
                {
                    int count = (int)data[RasterArgsOffset(pass, list) / sizeof(uint) + 1];
                    counts.total += count;
                    if (list == ListVoxel)
                        counts.voxels += count;
                    if ((SoftwareTriangleMask & (1u << list)) != 0)
                        counts.softwareCandidates += count;
                }
                for (int list = 0; list < kTriangleListCount; list++)
                    counts.softwareFallbacks += (int)data[FallbackArgsOffset(pass, list) / sizeof(uint) + 1];
            }
            m_VisibleCounts = counts;
        }
        public int ListCapacity => m_ListCapacity;
        public bool UseNative => NativeRaster.IsReady && m_Asset.geometry.rasterBackend != RasterBackend.Compute;

        public bool UsePackedSoftwareRaster => NativeRaster.PackedSoftwareReady &&
            m_Asset.geometry.softwareComputeBackend == SoftwareComputeBackend.Automatic;

        uint AvailableSoftwareLists(bool packedSoftware)
        {
            if (!UseNative || !SystemInfo.usesReversedZBuffer)
                return 0;

            uint mask = 0;
            if (m_Asset.foliage.voxelFoliage && !m_Asset.foliage.cameraTriangleFoliageOnly && m_Asset.foliage.softwareVoxelRaster)
                mask |= kVoxelListMask;
            if (m_Asset.geometry.softwareRaster == SoftwareRasterMode.Auto)
                mask |= SoftwareTriangleMask;
            if (m_Asset.geometry.impostorPixelSize > 0f && m_Geometry.HasImpostors)
                mask |= kImpostorListMask;
            if (packedSoftware || mask == 0)
                return mask;
            uint supported = m_SoftwareRasterizer.SupportedLists;
            // Both triangle lists share the capacity reservation and native fallback ranges.
            if ((supported & SoftwareTriangleMask) != SoftwareTriangleMask)
                supported &= ~SoftwareTriangleMask;
            return mask & supported;
        }

        public bool NeedsSoftwareTargets(bool packedSoftware) => AvailableSoftwareLists(packedSoftware) != 0;
        public bool NeedsTessellationTarget => m_Asset.geometry.tessellation && UseNative && m_Materials.Tessellation.HasMaterials &&
            (DebugListMask & kHardwareTriangles) != 0 && m_TessellationRasterizer.Supported;

        void UpdateWindGlobals(CommandBuffer cmd)
        {
            Wind wind = VolumeManager.instance.stack.GetComponent<Wind>();
            bool windOn = wind == null || wind.enabled.value;
            float gStrength = windOn ? (wind != null ? Mathf.Max(0f, wind.strength.value) : 1f) : 0f;
            float gSpeed = wind != null ? Mathf.Max(0f, wind.speed.value) : 1f;
            float gTurbulence = wind != null ? Mathf.Max(0f, wind.turbulence.value) : 1f;
            float gMaxDist = wind != null ? Mathf.Max(0f, wind.maxDistance.value) : 60f;
            Vector2 gDir = wind != null ? wind.WorldDirectionXZ : new Vector2(0.9271839f, 0.3746066f);
            m_WindParams0 = new Vector4(gStrength, gSpeed, gTurbulence, gMaxDist);
            m_WindParams1 = new Vector4(gDir.x, gDir.y, m_WpoTime, m_PrevWpoTime);
            cmd.SetGlobalVector(s_WindParams0, m_WindParams0);
            cmd.SetGlobalVector(s_WindParams1, m_WindParams1);
        }

        public void BeginCamera(CommandBuffer cmd)
        {
            m_TessellateShadows = false;
            UpdateWindGlobals(cmd);
            cmd.SetBufferData(m_Counters, s_TransientZero, 0, kTransientCounterWord, 1);
        }

        static float CurrentWpoTime()
        {
#if UNITY_EDITOR
            return Application.isPlaying ? Time.time : (float)UnityEditor.EditorApplication.timeSinceStartup;
#else
            return Time.time;
#endif
        }

        public void BeginFrame(CommandBuffer cmd)
        {
            m_ViewSlot = 0;
            float now = CurrentWpoTime();
            m_PrevWpoTime = m_WpoTimeInitialized ? m_WpoTime : now;
            m_WpoTime = now;
            m_WpoTimeInitialized = true;
            UpdateWindGlobals(cmd);
            int words = m_Geometry.RequestWordCount;
            cmd.SetComputeIntParam(m_Culling, ShaderIDs.RequestWords, words);
            cmd.SetComputeIntParam(m_Culling, ShaderIDs.RequestBitsOffset, m_Geometry.RequestBitsOffset);
            cmd.SetComputeBufferParam(m_Culling, kClearRequestBits, ShaderIDs.Feedback, m_Geometry.Feedback);
            cmd.DispatchCompute(m_Culling, kClearRequestBits, (words + 63) / 64, 1, 1);
        }

        int AllocateViewSlot(CommandBuffer cmd, in ClusterView view, uint flags, uint pass, in ClusterTargets targets)
        {
            int slot = m_ViewSlot;
            m_ViewSlot = (m_ViewSlot + 1) % kViewSlots;

            var planes = GeometryUtility.CalculateFrustumPlanes(view.cullingViewProj);
            var data = new ViewConstants
            {
                viewProj = view.viewProj,
                viewPosition = new Vector4(view.position.x, view.position.y, view.position.z, view.ortho ? 1f : 0f),
                viewportSize = new Vector4(view.width, view.height, view.lodOrigin.x, view.lodOrigin.z),
                rasterParams = new Vector4(view.voxelCoverage, view.normalBias, BitConverter.Int32BitsToSingle((int)view.frameIndex), view.windingSign),
                prevViewProj = view.prevViewProj,
                plane0 = PlaneVector(planes[0]),
                plane1 = PlaneVector(planes[1]),
                plane2 = PlaneVector(planes[2]),
                plane3 = PlaneVector(planes[3]),
                plane4 = PlaneVector(planes[4]),
                plane5 = PlaneVector(planes[5]),
                lodParams = new Vector4(view.lodScale, view.nearPlane, view.voxelScale, view.wpoShadowDistance),
                hizParams = targets.hiZ != null && targets.hiZValid ? new Vector4(targets.hiZ.width, targets.hiZ.height, targets.hiZ.mipmapCount, 0f) : Vector4.zero,
                flags = flags,
                cullingMask = view.cullingMask,
                cullPass = pass,
                viewIndex = (uint)slot,
                lodOrigin = new Vector4(view.lodOrigin.x, view.lodOrigin.y, view.lodOrigin.z, view.cameraLodScale),
                virtualView = new Vector4(IntBits(view.virtualLevelCount), 0f, 0f, 0f),
                virtualCull = Vector4.zero,
                rasterOrigin = view.rasterOrigin,
                prevRasterOrigin = view.prevRasterOrigin,
                orthographicDirection = view.shadow ? view.position : view.orthographicDirection,
                voxelJitter = new Vector4(view.voxelJitter.x, view.voxelJitter.y, 0f, 0f),
                windParams0 = m_WindParams0,
                windParams1 = m_WindParams1
            };
            m_ViewData[slot] = data;
            cmd.SetBufferData(m_ViewConstants, m_ViewData, slot, slot, 1);
            return slot;
        }

        static float IntBits(int value) => BitConverter.Int32BitsToSingle(value);

        public static Vector4 PlaneVector(Plane plane) => new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);

        void BindCulling(CommandBuffer cmd, int kernel)
        {
            var cs = m_Culling;
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Instances, m_Scene.Instances);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Meshes, m_Geometry.Meshes);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Nodes, m_Geometry.Nodes);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Groups, m_Geometry.Groups);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Clusters, m_Geometry.Clusters);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VoxelLevels, m_Geometry.VoxelLevels);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PageTable, m_Geometry.PageTable);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PagePool, m_Geometry.PagePool);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Materials, m_Materials.Buffer);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.InstanceMaterials, m_Scene.InstanceMaterials);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Counters, m_Counters);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.DispatchArgs, m_DispatchArgs);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.RasterArgs, m_RasterArgs);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.NodeQueue, m_NodeQueue);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.GroupList, m_GroupList);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PostInstances, m_PostInstances.Buffer);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.InstanceChunks, m_Scene.InstanceChunks);
            if (kernel == kCullChunks)
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisibleChunks, m_VisibleChunks.Buffer);
            else if (kernel == kCullInstances)
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisibleChunksRead, m_VisibleChunks.Buffer);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PostClusters, m_PostClusters);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisibleOut, m_Visible);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VisiblePagesOut, m_VisiblePages);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Feedback, m_Geometry.Feedback);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PageUsage, m_Geometry.Usage);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VsmPageMask, m_PageMask ?? m_EmptyPageMask);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.VsmViews, m_VirtualViews ?? m_EmptyViews);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.AssemblyTypes, m_Scene.AssemblyTypes);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.AssemblyPlacements, m_Scene.AssemblyPlacements);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.AssemblyParts, m_Scene.AssemblyParts);
            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.AssemblyWork, m_AssemblyWork);
            if (kernel == kExpandAssemblies)
                cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.InstancesOut, m_Scene.Instances);
        }

        void SetCullingParams(CommandBuffer cmd, int viewSlot, ComputeShader cs, float softwareTrianglePixels = 0f, float impostorPixels = 0f, bool shadow = false, uint tessListMask = 0u, int tessShadowPartition = 0)
        {
            cmd.SetComputeConstantBufferParam(cs, ShaderIDs.GRRPView, m_ViewConstants, viewSlot * 512, 512);
            cmd.SetComputeFloatParam(cs, s_SoftwareTrianglePixels, softwareTrianglePixels);
            cmd.SetComputeFloatParam(cs, s_ImpostorPixels, impostorPixels);
            cmd.SetComputeIntParam(cs, s_TessListMask, (int)tessListMask);
            cmd.SetComputeIntParam(cs, s_TessShadowPartition, tessShadowPartition);
            if (tessListMask != 0u)
            {
                cmd.SetComputeIntParam(cs, TessellationRasterizer.VisibleBaseID, shadow ? ShadowTessVisibleBase : TessVisibleBase);
                TessellationRasterizer.BindLod(cmd, cs, m_TessLodViewProj, m_TessLodOrigin, m_TessLodScreen);
            }
            cmd.SetComputeFloatParam(cs, s_FoliageTriangleErrorScale, shadow ? 1f : m_Asset.foliage.TriangleErrorScale);
            cmd.SetComputeIntParam(cs, ShaderIDs.InstanceCount, m_Scene.InstanceCount);
            cmd.SetComputeIntParam(cs, ShaderIDs.ChunkCount, m_Scene.ChunkCount);
            cmd.SetComputeIntParam(cs, ShaderIDs.NodeCapacity, m_NodeCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.GroupCapacity, m_GroupCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.PostInstanceCapacity, m_PostInstances.Count);
            cmd.SetComputeIntParam(cs, ShaderIDs.PostClusterCapacity, m_PostClusterCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.ListCapacity, m_ListCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.FeedbackCapacity, m_Geometry.FeedbackCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.PageSlotCount, m_Geometry.SlotCount);
            cmd.SetComputeIntParam(cs, ShaderIDs.TransientCounterAddress, kTransientCounterWord * sizeof(uint));
            cmd.SetComputeIntParam(cs, ShaderIDs.TransientBase, m_Scene.TransientBase);
            cmd.SetComputeIntParam(cs, ShaderIDs.TransientCapacity, SceneSystem.TransientCapacity);
            cmd.SetComputeIntParam(cs, ShaderIDs.AssemblyWorkCapacity, kAssemblyWorkCapacity);
        }

        void RunCullPass(CommandBuffer cmd, int pass, bool hiZ, RenderTexture hiZTexture)
        {
            if (pass == 0)
                m_VisibleChunks.EnsureCapacity(Math.Max(1, m_Scene.ChunkCount));

            var cs = m_Culling;
            int[] kernels = { kCullChunks, kPrepareChunks, kCullInstances, kAdvanceNodes, kCullNodes, kPrepareGroups, kCullClusters, kPreparePostPass, kCullPostClusters, kBuildRasterArgs, kClearCounters, kPrepareAssemblies, kExpandAssemblies };
            foreach (int kernel in kernels)
            {
                BindCulling(cmd, kernel);
                cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.HiZ, hiZ && hiZTexture != null ? (Texture)hiZTexture : Texture2D.blackTexture);
            }

            if (pass == 0)
            {
                // Chunks first, then the instances of visible chunks.
                cmd.DispatchCompute(cs, kCullChunks, Math.Max(1, (m_Scene.ChunkCount + 63) / 64), 1, 1);
                cmd.DispatchCompute(cs, kPrepareChunks, 1, 1, 1);
                cmd.DispatchCompute(cs, kCullInstances, m_DispatchArgs, 60);
            }
            else
            {
                cmd.DispatchCompute(cs, kPreparePostPass, 1, 1, 1);
                cmd.DispatchCompute(cs, kCullInstances, m_DispatchArgs, 24);
            }
            cmd.DispatchCompute(cs, kPrepareAssemblies, 1, 1, 1);
            cmd.DispatchCompute(cs, kExpandAssemblies, m_DispatchArgs, 48);

            int depth = Math.Max(1, m_Geometry.MaxBvhDepth);
            for (int level = 0; level < depth; level++)
            {
                cmd.DispatchCompute(cs, kAdvanceNodes, 1, 1, 1);
                cmd.DispatchCompute(cs, kCullNodes, m_DispatchArgs, 0);
            }
            cmd.DispatchCompute(cs, kPrepareGroups, 1, 1, 1);
            cmd.DispatchCompute(cs, kCullClusters, m_DispatchArgs, 12);
            if (pass == 1)
                cmd.DispatchCompute(cs, kCullPostClusters, m_DispatchArgs, 36);

            cmd.SetComputeIntParam(cs, ShaderIDs.RasterPass, pass);
            cmd.DispatchCompute(cs, kBuildRasterArgs, 1, 1, 1);
        }

        public bool HasWork => m_Scene.ActiveCount > 0 || (m_Terrain != null && m_Terrain.ActiveCount > 0);

        public void RenderVisibility(CommandBuffer cmd, in ClusterView view, ref ClusterTargets targets, bool twoPass, Matrix4x4 tessLodProjection)
        {
            m_PostInstances.EnsureCapacity(Math.Max(1024, m_Scene.InstanceCount));
            bool packedSoftware = targets.softwarePacked.NativePointer != IntPtr.Zero;
            bool haveSoftwareTargets = packedSoftware || (targets.softwareDepth != null && targets.softwareVisibility != null);
            uint softwareLists = !view.shadow && haveSoftwareTargets ? AvailableSoftwareLists(packedSoftware) : 0;
            float softwareTrianglePixels = (softwareLists & SoftwareTriangleMask) != 0
                ? Mathf.Clamp(m_Asset.geometry.softwareTrianglePixels, 0.5f, 8f) : 0f;
            float impostorPixels = (softwareLists & kImpostorListMask) != 0 && (DebugListMask & kHardwareTriangles) == kHardwareTriangles
                ? Mathf.Clamp(m_Asset.geometry.impostorPixelSize, 0f, 48f) : 0f;
            bool occlusion = twoPass && m_Asset.geometry.occlusionCulling && targets.hiZ != null;
            m_VisibilityPassCount = occlusion ? 2 : 1;
            uint flags = (view.ortho ? GpuFlags.ViewOrtho : 0u) | (view.shadow ? GpuFlags.ViewShadow : 0u);

            if (!view.shadow && m_Asset.foliage.cameraTriangleFoliageOnly)
                flags |= GpuFlags.ViewNoVoxels;

            bool tessellate = targets.tessellation != null;
            uint tessMask = tessellate ? DebugListMask & kHardwareTriangles : 0u;
            if (tessellate)
            {
                SetTessLod(view, tessLodProjection, m_Asset.geometry.TessellationEdgePixels);
                m_TessellateShadows = m_Asset.geometry.tessellationShadows;
            }

            using (new ProfilingScope(cmd, Profiling.ClusterCulling))
            {
                int slot0;
                using (new ProfilingScope(cmd, Profiling.VisibilityCull))
                {
                    slot0 = AllocateViewSlot(cmd, view, flags | (occlusion && targets.hiZValid ? GpuFlags.ViewHiZ : 0u), 0, targets);
                    SetCullingParams(cmd, slot0, m_Culling, softwareTrianglePixels, impostorPixels, tessListMask: tessMask);
                    BindCulling(cmd, kClearCounters);
                    cmd.DispatchCompute(m_Culling, kClearCounters, 1, 1, 1);
                    m_Terrain?.Cull(cmd, slot0, m_ViewConstants, m_Counters, m_Visible, m_VisiblePages, m_ListCapacity, view, m_EmptyPageMask, m_EmptyViews);
                    RunCullPass(cmd, 0, occlusion && targets.hiZValid, targets.hiZ);
                }
                Raster(cmd, view, targets, slot0, 0, true, softwareLists: softwareLists);

                int tessViewSlot = slot0;
                if (occlusion)
                {
                    // Patch rejection needs exact depth coverage. The foliage variant
                    // can treat holes as occluders, so use it only without tessellation.
                    using (new ProfilingScope(cmd, Profiling.VisibilityHiZ))
                        BuildHiZ(cmd, targets.depth, tessellate ? null : targets.visibility, targets.hiZ, 1);
                    targets.hiZValid = true;
                    int slot1;
                    using (new ProfilingScope(cmd, Profiling.VisibilityCull))
                    {
                        slot1 = AllocateViewSlot(cmd, view, flags | GpuFlags.ViewHiZ | GpuFlags.ViewPostPass, 1, targets);
                        tessViewSlot = slot1;
                        SetCullingParams(cmd, slot1, m_Culling, softwareTrianglePixels, impostorPixels, tessListMask: tessMask);
                        RunCullPass(cmd, 1, true, targets.hiZ);
                    }
                    Raster(cmd, view, targets, slot1, 1, false, softwareLists: softwareLists);
                }
                // Both passes have finished appending. The displaced fragments compete
                // against native/software depth before classification and the final HiZ.
                if (tessellate)
                {
                    using (new ProfilingScope(cmd, Profiling.VisibilityTessellation))
                        RasterTessellation(cmd, targets, tessViewSlot, false, occlusion);
                }
            }
        }

        void SetTessLod(in ClusterView view, Matrix4x4 projection, float edgePixels)
        {
            m_TessLodViewProj = projection;
            m_TessLodOrigin = new Vector4(view.rasterOrigin.x, view.rasterOrigin.y, view.rasterOrigin.z,
                view.ortho ? 1e-4f : Mathf.Max(1e-4f, view.nearPlane));
            float focalX = new Vector3(projection.m00, projection.m01, projection.m02).magnitude;
            float focalY = new Vector3(projection.m10, projection.m11, projection.m12).magnitude;
            m_TessLodScreen = new Vector4(view.width, view.height, edgePixels,
                0.5f * Mathf.Max(view.width * focalX, view.height * focalY));
        }

        void RasterTessellation(CommandBuffer cmd, in ClusterTargets targets, int slot, bool shadow, bool useCurrentHiZ = false)
        {
            int visibleBase = shadow ? ShadowTessVisibleBase : TessVisibleBase;
            m_TessellationRasterizer.Raster(cmd, targets, slot, visibleBase, m_ViewConstants, m_Visible, m_Counters,
                m_Geometry, m_Scene, m_Materials, m_TessLodViewProj, m_TessLodOrigin, m_TessLodScreen, shadow, useCurrentHiZ);
        }

        public void RenderShadowView(CommandBuffer cmd, in ClusterView view, RenderTexture atlas, RectInt viewport, RectInt restoreViewport, bool clear, bool tessellationOnly = false)
        {
            var targets = new ClusterTargets { depth = atlas, viewport = viewport, boundTarget = restoreViewport };
            int slot = AllocateViewSlot(cmd, view, GpuFlags.ViewShadow | (view.ortho ? GpuFlags.ViewOrtho : 0u), 0, targets);
            if (m_TessellateShadows)
                SetTessLod(view, view.viewProj, Mathf.Max(2f, m_Asset.geometry.TessellationEdgePixels));
            SetCullingParams(cmd, slot, m_Culling, shadow: true, tessListMask: m_TessellateShadows ? kHardwareTriangles : 0u,
                tessShadowPartition: tessellationOnly ? kTessellationCasters : 0);
            BindCulling(cmd, kClearCounters);
            cmd.DispatchCompute(m_Culling, kClearCounters, 1, 1, 1);
            if (!tessellationOnly)
                m_Terrain?.Cull(cmd, slot, m_ViewConstants, m_Counters, m_Visible, m_VisiblePages, m_ListCapacity, view, m_EmptyPageMask, m_EmptyViews);
            RunCullPass(cmd, 0, false, null);
            Raster(cmd, view, targets, slot, 0, clear, true);
            if (m_TessellateShadows)
                RasterTessellation(cmd, targets, slot, true);
        }

        public void RenderVirtualShadowViews(CommandBuffer cmd, in ClusterView view, in VirtualShadowTargets virtualTargets,
            int virtualSize, RectInt restoreViewport, bool excludeDisplacedCasters)
        {
            if (!UseNative)
                return;
            var targets = new ClusterTargets { viewport = new RectInt(0, 0, virtualSize, virtualSize), boundTarget = restoreViewport };
            int slot = AllocateViewSlot(cmd, view, GpuFlags.ViewOrtho | GpuFlags.ViewShadow | GpuFlags.ViewVirtual, 0, targets);
            m_PageMask = virtualTargets.pageMask;
            m_VirtualViews = virtualTargets.views;
            SetCullingParams(cmd, slot, m_Culling, shadow: true,
                tessShadowPartition: excludeDisplacedCasters ? kOtherCasters : 0);
            BindCulling(cmd, kClearCounters);
            cmd.DispatchCompute(m_Culling, kClearCounters, 1, 1, 1);
            m_Terrain?.Cull(cmd, slot, m_ViewConstants, m_Counters, m_Visible, m_VisiblePages, m_ListCapacity, view, virtualTargets.pageMask, virtualTargets.views);
            RunCullPass(cmd, 0, false, null);
            m_PageMask = null;
            m_VirtualViews = null;

            RefreshBindings();
            m_NativeBindings[NativeRaster.VirtualPageTableSlot] = NativeBindingSource.Buffer(virtualTargets.pageTable);
            m_NativeBindings[NativeRaster.VisiblePagesSlot] = NativeBindingSource.Buffer(m_VisiblePages);
            m_NativeBindings[NativeRaster.VirtualViewsSlot] = NativeBindingSource.Buffer(virtualTargets.views);
            m_NativeBindings[NativeRaster.VirtualPoolSlot] = NativeBindingSource.Texture(virtualTargets.pool);
            var call = new NativeRasterCall
            {
                constants = m_ViewConstantsPointer,
                constantsOffset = slot * 512,
                constantsSize = 512,
                args = m_RasterArgsPointer,
                argsOffset = 0,
                listMask = HardwareListMask,
                viewport = targets.viewport,
                restoreViewport = targets.boundTarget,
                depthOnly = true,
                virtualShadow = true
            };
            NativeRaster.IssueRaster(cmd, call, m_NativeBindings);
            m_NativeBindings[NativeRaster.VirtualPageTableSlot] = default;
            m_NativeBindings[NativeRaster.VisiblePagesSlot] = default;
            m_NativeBindings[NativeRaster.VirtualViewsSlot] = default;
            m_NativeBindings[NativeRaster.VirtualPoolSlot] = default;
        }

        void RefreshBindings()
        {
            int version = m_Geometry.Version + m_Scene.InstanceBuffer.Version + m_Scene.InstanceMaterialBuffer.Version + m_Materials.GpuBuffer.Version + m_Materials.AtlasVersion
                + (m_Terrain != null ? m_Terrain.Version : 0);
            if (version == m_BindingsVersion)
                return;
            m_BindingsVersion = version;
            m_NativeBindings[0] = NativeBindingSource.Buffer(m_Visible);
            m_NativeBindings[1] = NativeBindingSource.Buffer(m_Geometry.Clusters);
            m_NativeBindings[2] = NativeBindingSource.Buffer(m_Geometry.Meshes);
            m_NativeBindings[3] = NativeBindingSource.Buffer(m_Scene.Instances);
            m_NativeBindings[4] = NativeBindingSource.Buffer(m_Geometry.PageTable);
            m_NativeBindings[5] = m_Geometry.PagePoolBinding;
            m_NativeBindings[6] = NativeBindingSource.Buffer(m_Materials.Buffer);
            m_NativeBindings[7] = NativeBindingSource.Buffer(m_Scene.InstanceMaterials);
            m_NativeBindings[8] = NativeBindingSource.Texture(m_Materials.AlphaAtlas);
            m_NativeBindings[9] = m_Terrain != null ? NativeBindingSource.Buffer(m_Terrain.Terrains) : default;
            m_NativeBindings[10] = m_Terrain != null ? NativeBindingSource.Texture(m_Terrain.HeightAtlas) : default;
            m_NativeBindings[11] = m_Terrain != null ? NativeBindingSource.Buffer(m_Terrain.LodRanges) : default;
            if (m_ViewConstantsPointer == IntPtr.Zero)
                m_ViewConstantsPointer = m_ViewConstants.GetNativeBufferPtr();
            if (m_RasterArgsPointer == IntPtr.Zero)
                m_RasterArgsPointer = m_RasterArgs.GetNativeBufferPtr();
        }

        void Raster(CommandBuffer cmd, in ClusterView view, in ClusterTargets targets, int viewSlot, int pass, bool clear, bool depthOnly = false, uint softwareLists = 0)
        {
            if (UseNative)
            {
                RefreshBindings();
                uint listMask = depthOnly ? HardwareListMask : DebugListMask & HardwareListMask;
                uint softwareMask = softwareLists & ((listMask & kVoxelListMask) | ((listMask & kHardwareTriangles) << ListSoftwareOpaque) |
                    ((listMask & kHardwareTriangles) == kHardwareTriangles ? kImpostorListMask : 0u));
                if (targets.overdraw != null)
                    m_NativeBindings[NativeRaster.OverdrawSlot] = NativeBindingSource.Texture(targets.overdraw);
                var call = new NativeRasterCall
                {
                    colorTarget = depthOnly ? IntPtr.Zero : RenderTargetCache.ColorPointer(targets.visibility),
                    depthTarget = RenderTargetCache.DepthPointer(targets.depth),
                    constants = m_ViewConstantsPointer,
                    constantsOffset = viewSlot * 512,
                    constantsSize = 512,
                    args = m_RasterArgsPointer,
                    argsOffset = RasterArgsOffset(pass, 0),
                    listMask = listMask & ~(softwareMask & kVoxelListMask),
                    viewport = targets.viewport,
                    restoreViewport = targets.boundTarget,
                    clearColor = clear && !depthOnly,
                    clearDepth = clear,
                    depthOnly = depthOnly,
                    overdraw = targets.overdraw != null
                };
                if (depthOnly)
                    NativeRaster.IssueRaster(cmd, call, m_NativeBindings);
                else
                {
                    using (new ProfilingScope(cmd, Profiling.MeshVisibilityRaster))
                        NativeRaster.IssueRaster(cmd, call, m_NativeBindings);
                }

                if (softwareMask != 0)
                {
                    // The plugin draws the hardware fallbacks and then merges before HiZ.
                    call.listMask = (softwareMask & SoftwareTriangleMask) >> ListSoftwareOpaque;
                    call.argsOffset = FallbackArgsOffset(pass, 0);
                    call.clearColor = false;
                    call.clearDepth = false;
                    call.softwareMerge = true;
                    if (targets.softwarePacked.NativePointer != IntPtr.Zero)
                    {
                        call.packedSoftwareMerge = true;
                        m_NativeBindings[NativeRaster.SoftwareDepthSlot] = targets.softwarePacked;
                        // Native compute, triangle fallbacks and merge share one plugin event.
                        m_NativeSoftwareRasterizer.Raster(cmd, targets, call, m_NativeBindings, softwareMask,
                            pass, m_RasterArgs.count, m_Counters, m_ListCapacity, m_Geometry, m_Asset.foliage, view.viewProj);
                    }
                    else
                    {
                        m_SoftwareRasterizer.Raster(cmd, targets, viewSlot, pass, softwareMask, m_ViewConstants, m_RasterArgs,
                            m_Visible, m_Counters, m_ListCapacity, m_Geometry, m_Scene, m_Materials, m_Asset.foliage, view.viewProj);
                        m_NativeBindings[NativeRaster.SoftwareDepthSlot] = NativeBindingSource.Texture(targets.softwareDepth);
                        m_NativeBindings[NativeRaster.SoftwareVisibilitySlot] = NativeBindingSource.Texture(targets.softwareVisibility);
                        using (new ProfilingScope(cmd, Profiling.SoftwareRasterMerge))
                            NativeRaster.IssueRaster(cmd, call, m_NativeBindings);
                    }
                    m_NativeBindings[NativeRaster.SoftwareDepthSlot] = default;
                    m_NativeBindings[NativeRaster.SoftwareVisibilitySlot] = default;
                }
                m_NativeBindings[NativeRaster.OverdrawSlot] = default;
            }
            else
            {
                ComputeRasterizer.Raster(cmd, this, view, targets, viewSlot, pass, clear, depthOnly, m_ViewConstants, m_RasterArgs,
                    m_Geometry, m_Scene, m_Materials, m_Terrain);
            }
        }

        // Builds the HiZ from depth. visibility identifies voxel pixels of the first rasterPasses raster
        // passes, which the foliage aware occlusion treats as solid where they mostly cover.
        public void BuildHiZ(CommandBuffer cmd, RenderTexture depth, RenderTexture visibility, RenderTexture hiZ, int rasterPasses)
        {
            using (new ProfilingScope(cmd, Profiling.HiZ))
            {
                int width = hiZ.width;
                int height = hiZ.height;
                uint samples = visibility != null ? m_Asset.foliage.VoxelOcclusionSamples : 0u;
                cmd.SetComputeTextureParam(m_HiZ, kCopyDepth, ShaderIDs.SourceDepth, depth, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_HiZ, kCopyDepth, ShaderIDs.Destination, hiZ, 0);
                cmd.SetComputeIntParams(m_HiZ, ShaderIDs.Sizes, width, height, width, height);
                cmd.DispatchCompute(m_HiZ, kCopyDepth, (width + 7) / 8, (height + 7) / 8, 1);
                for (int mip = 1; mip < hiZ.mipmapCount; mip++)
                {
                    int sw = Math.Max(1, width >> (mip - 1));
                    int sh = Math.Max(1, height >> (mip - 1));
                    int dw = Math.Max(1, width >> mip);
                    int dh = Math.Max(1, height >> mip);
                    // Mip 0 stays exact for per-voxel tests; the foliage fill starts at mip 1.
                    int kernel = mip == 1 && samples != 0 ? kFoliageDownsample : kDownsample;
                    if (kernel == kFoliageDownsample)
                    {
                        cmd.SetComputeIntParams(m_HiZ, s_VoxelOcclusion, rasterPasses, (int)samples);
                        cmd.SetComputeTextureParam(m_HiZ, kernel, s_SourceVisibility, visibility);
                        cmd.SetComputeBufferParam(m_HiZ, kernel, s_RasterArgs, m_RasterArgs);
                        cmd.SetComputeTextureParam(m_HiZ, kernel, ShaderIDs.SourceDepth, depth, 0, RenderTextureSubElement.Depth);
                    }
                    else
                    {
                        cmd.SetComputeTextureParam(m_HiZ, kernel, ShaderIDs.SourceMip, hiZ, mip - 1);
                    }
                    cmd.SetComputeTextureParam(m_HiZ, kernel, ShaderIDs.Destination, hiZ, mip);
                    cmd.SetComputeIntParams(m_HiZ, ShaderIDs.Sizes, sw, sh, dw, dh);
                    cmd.DispatchCompute(m_HiZ, kernel, (dw + 7) / 8, (dh + 7) / 8, 1);
                }
            }
        }

        public void Classify(CommandBuffer cmd, RenderTexture visibility, RenderTexture materialMap, RenderTexture instanceMap, int width, int height,
            RenderTexture voxelOwners = null, RenderTexture voxelTiles = null)
        {
            using (new ProfilingScope(cmd, Profiling.Classify))
            {
                int tilesX = (width + 7) / 8;
                int tilesY = (height + 7) / 8;
                int capacity = tilesX * tilesY * 8;
                if (m_TileList == null || m_TileList.count < capacity)
                {
                    m_TileList?.Release();
                    m_TileList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 4) { name = "GRRP Tile List" };
                }

                var cs = m_Classify;
                int materialCount = m_Materials.SlotCapacity;
                cmd.SetComputeIntParams(cs, ShaderIDs.ScreenTiles, tilesX, tilesY, width, height);
                cmd.SetComputeIntParam(cs, ShaderIDs.MaterialCount, materialCount);
                cmd.SetComputeIntParam(cs, ShaderIDs.TileCapacity, capacity);
                cmd.SetComputeIntParam(cs, ShaderIDs.WriteInstanceMap, instanceMap != null ? 1 : 0);

                int countTiles = voxelOwners != null && voxelTiles != null ? kCountVoxelTiles : kCountTiles;
                if (countTiles == kCountVoxelTiles)
                {
                    cmd.SetComputeTextureParam(cs, countTiles, ShaderIDs.VoxelOwnersOut, voxelOwners);
                    cmd.SetComputeTextureParam(cs, countTiles, ShaderIDs.VoxelTilesOut, voxelTiles);
                }

                foreach (int kernel in new[] { kClearCounts, countTiles, kPrefixSum, kWriteTiles })
                {
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Visible, m_Visible);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Instances, m_Scene.Instances);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Clusters, m_Geometry.Clusters);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.InstanceMaterials, m_Scene.InstanceMaterials);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Terrains, m_Terrain != null ? m_Terrain.Terrains : m_Scene.Instances);
                    cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.Visibility, visibility);
                    cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.MaterialMapOut, materialMap);
                    cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.InstanceMapOut, instanceMap != null ? instanceMap : materialMap);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.TileCounts, m_TileCounts);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.TileCursors, m_TileCursors);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.MaterialTilesOut, m_MaterialTiles);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.TileListOut, m_TileList);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.ResolveArgs, m_ResolveArgs);
                }
                cmd.DispatchCompute(cs, kClearCounts, (materialCount + 63) / 64, 1, 1);
                cmd.DispatchCompute(cs, countTiles, tilesX, tilesY, 1);
                cmd.DispatchCompute(cs, kPrefixSum, 1, 1, 1);
                cmd.DispatchCompute(cs, kWriteTiles, tilesX, tilesY, 1);
            }
        }

        public void BindResolveGlobals(CommandBuffer cmd, in ClusterTargets targets)
        {
            TessellationRasterizer.BindResolve(cmd, targets, TessVisibleBase);
            cmd.SetGlobalBuffer(ShaderIDs.Visible, m_Visible);
            cmd.SetGlobalBuffer(ShaderIDs.Clusters, m_Geometry.Clusters);
            cmd.SetGlobalBuffer(ShaderIDs.Meshes, m_Geometry.Meshes);
            cmd.SetGlobalBuffer(ShaderIDs.Instances, m_Scene.Instances);
            cmd.SetGlobalBuffer(ShaderIDs.PageTable, m_Geometry.PageTable);
            cmd.SetGlobalBuffer(ShaderIDs.PagePool, m_Geometry.PagePool);
            cmd.SetGlobalBuffer(ShaderIDs.Materials, m_Materials.Buffer);
            cmd.SetGlobalBuffer(ShaderIDs.InstanceMaterials, m_Scene.InstanceMaterials);
            cmd.SetGlobalTexture(ShaderIDs.AlphaAtlas, m_Materials.AlphaAtlas);
            cmd.SetGlobalBuffer(ShaderIDs.TileList, m_TileList);
            cmd.SetGlobalBuffer(ShaderIDs.MaterialTiles, m_MaterialTiles);
            if (m_Terrain != null)
                m_Terrain.BindGlobals(cmd);
        }

        public void Resolve(CommandBuffer cmd)
        {
            using (new ProfilingScope(cmd, Profiling.Resolve))
            {
                var slots = m_Materials.ActiveSlots;
                for (int i = 0; i < slots.Count; i++)
                {
                    int slot = slots[i];
                    Material material = m_Materials.GetMaterial(slot);
                    int pass = m_Materials.GetResolvePass(slot);
                    if (material == null || pass < 0)
                        continue;
                    cmd.SetGlobalInteger(ShaderIDs.MaterialIndex, slot);
                    cmd.DrawProceduralIndirect(Matrix4x4.identity, material, pass, MeshTopology.Triangles, m_ResolveArgs, slot * 16);
                }
            }
        }

        public void Dispose()
        {
            m_SoftwareRasterizer.Dispose();
            m_NativeSoftwareRasterizer.Dispose();
            m_TessellationRasterizer.Dispose();
            m_ViewConstants.Release();
            m_ViewData.Dispose();
            m_Counters.Release();
            m_DispatchArgs.Release();
            m_RasterArgs.Release();
            m_NodeQueue.Release();
            m_GroupList.Release();
            m_PostClusters.Release();
            m_Visible.Release();
            m_VisiblePages.Release();
            m_PostInstances.Dispose();
            m_VisibleChunks.Dispose();
            m_TileCounts.Release();
            m_TileCursors.Release();
            m_MaterialTiles.Release();
            m_ResolveArgs.Release();
            m_EmptyPageMask.Release();
            m_AssemblyWork.Release();
            m_EmptyViews.Release();
            m_TileList?.Release();
        }
    }

    static class RenderTargetCache
    {
        public static IntPtr ColorPointer(RenderTexture rt) => rt != null ? rt.colorBuffer.GetNativeRenderBufferPtr() : IntPtr.Zero;
        public static IntPtr DepthPointer(RenderTexture rt) => rt != null ? rt.depthBuffer.GetNativeRenderBufferPtr() : IntPtr.Zero;
    }
}
