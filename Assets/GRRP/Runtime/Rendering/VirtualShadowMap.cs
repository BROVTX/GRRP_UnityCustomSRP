using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    struct VirtualShadowInputs
    {
        public RenderTexture depth;
        public Matrix4x4 invViewProj;
        public Matrix4x4 viewProj;
        public Vector2 pixelFootprint;
        public int width;
        public int height;
    }

    sealed class VirtualShadowMap : IDisposable
    {
        public const int MaxLevels = 16;
        public const int PageSize = 128;
        const int kPagesPerAxis = 128;
        const int kVirtualSize = PageSize * kPagesPerAxis;
        const int kLevelPages = kPagesPerAxis * kPagesPerAxis;
        internal const int RasterPageWords = MaxLevels * kLevelPages / 32;
        const int kMaskStride = 21848;
        const int kListCount = 5;
        const int kCounterCount = 16;
        internal const int DirtyPagesCounter = 6, FailedAllocationsCounter = 7, RequestedPagesCounter = 8, IncompletePagesCounter = 11;
        const int kMaxBounds = 4096;
        const float kFirstLevelHalfWidth = 16f;
        const int kRefreshInterval = 8;

        readonly GRRPAsset m_Asset;
        readonly ComputeShader m_Compute;
        readonly int kResetCounters, kUpdateTable, kInvalidateBounds, kInvalidateWpoInstances, kMarkPages, kBuildFreeLists, kAllocateFallback, kAllocatePages;
        readonly int kCollectDirtyPages, kBuildMasks, kPrepareClear, kClearPages, kFinishPages;
        readonly int[] m_Kernels;

        readonly GraphicsBuffer m_PageTable;
        readonly GraphicsBuffer m_PageMask;
        readonly GraphicsBuffer m_Counters;
        readonly GraphicsBuffer m_ClearArgs;
        readonly GraphicsBuffer m_Bounds;
        readonly GraphicsBuffer m_Views;
        readonly GpuVirtualShadowView[] m_ViewData = new GpuVirtualShadowView[MaxLevels];
        GraphicsBuffer m_Physical;
        GraphicsBuffer m_Lists;
        RenderTexture m_Pool;
        int m_PoolPages;
        int m_PoolPagesX;

        readonly Matrix4x4[] m_Matrices = new Matrix4x4[MaxLevels];
        readonly Matrix4x4[] m_CullingMatrices = new Matrix4x4[MaxLevels];
        readonly Vector4[] m_Origins = new Vector4[MaxLevels];
        readonly Vector4[] m_LevelData = new Vector4[MaxLevels];
        readonly Vector4[] m_Levels = new Vector4[MaxLevels];
        readonly float[] m_LodScales = new float[MaxLevels];
        readonly Vector2Int[] m_Origin = new Vector2Int[MaxLevels];
        readonly float[] m_DepthReference = new float[MaxLevels];
        readonly List<Vector4> m_BoundsScratch = new List<Vector4>();
        bool m_Valid;
        int m_LevelCount;
        Vector3 m_LightForward;
        int m_SettingsHash;
        long m_InvalidationSequence = -1;
        int m_TerrainVersion = -1;
        uint m_Frame;
        Matrix4x4 m_LastViewProj;
        Vector4 m_LastSelect;
        Vector2Int m_LastScreen;
        float m_LastDistance;
        int m_IdleFrames;

        static class IDs
        {
            public static readonly int PageTable = Shader.PropertyToID("_VsmPageTable");
            public static readonly int Physical = Shader.PropertyToID("_VsmPhysical");
            public static readonly int Lists = Shader.PropertyToID("_VsmLists");
            public static readonly int PageMask = Shader.PropertyToID("_VsmPageMask");
            public static readonly int Counters = Shader.PropertyToID("_VsmCounters");
            public static readonly int RasterCounters = Shader.PropertyToID("_VsmRasterCounters");
            public static readonly int ClearArgs = Shader.PropertyToID("_VsmClearArgs");
            public static readonly int Pool = Shader.PropertyToID("_VsmPool");
            public static readonly int Bounds = Shader.PropertyToID("_VsmBounds");
            public static readonly int Depth = Shader.PropertyToID("_VsmDepth");
            public static readonly int Matrices = Shader.PropertyToID("_VsmMatrices");
            public static readonly int Origins = Shader.PropertyToID("_VsmOrigins");
            public static readonly int LevelData = Shader.PropertyToID("_VsmLevelData");
            public static readonly int InvViewProj = Shader.PropertyToID("_VsmInvViewProj");
            public static readonly int Camera = Shader.PropertyToID("_VsmCamera");
            public static readonly int Select = Shader.PropertyToID("_VsmSelect");
            public static readonly int Screen = Shader.PropertyToID("_VsmScreen");
            public static readonly int LevelCount = Shader.PropertyToID("_VsmLevelCount");
            public static readonly int FallbackLevel = Shader.PropertyToID("_VsmFallbackLevel");
            public static readonly int PoolPages = Shader.PropertyToID("_VsmPoolPages");
            public static readonly int PoolPagesX = Shader.PropertyToID("_VsmPoolPagesX");
            public static readonly int Frame = Shader.PropertyToID("_VsmFrame");
            public static readonly int BoundsCount = Shader.PropertyToID("_VsmBoundsCount");
            public static readonly int Instances = Shader.PropertyToID("_GRRPInstances");
            public static readonly int InstanceCount = Shader.PropertyToID("_VsmInstanceCount");
            public static readonly int WpoDistance = Shader.PropertyToID("_VsmWpoDistance");
            public static readonly int WpoInterval = Shader.PropertyToID("_VsmWpoInterval");
        }

        public VirtualShadowMap(GRRPAsset asset)
        {
            m_Asset = asset;
            m_Compute = GRRPResources.VirtualShadows;
            kResetCounters = m_Compute.FindKernel("ResetCounters");
            kUpdateTable = m_Compute.FindKernel("UpdateTable");
            kInvalidateBounds = m_Compute.FindKernel("InvalidateBounds");
            kInvalidateWpoInstances = m_Compute.FindKernel("InvalidateWpoInstances");
            kMarkPages = m_Compute.FindKernel("MarkPages");
            kBuildFreeLists = m_Compute.FindKernel("BuildFreeLists");
            kAllocateFallback = m_Compute.FindKernel("AllocateFallback");
            kAllocatePages = m_Compute.FindKernel("AllocatePages");
            kCollectDirtyPages = m_Compute.FindKernel("CollectDirtyPages");
            kBuildMasks = m_Compute.FindKernel("BuildMasks");
            kPrepareClear = m_Compute.FindKernel("PrepareClear");
            kClearPages = m_Compute.FindKernel("ClearPages");
            kFinishPages = m_Compute.FindKernel("FinishPages");
            m_Kernels = new[] { kResetCounters, kUpdateTable, kInvalidateBounds, kInvalidateWpoInstances, kMarkPages, kBuildFreeLists, kAllocateFallback,
                kAllocatePages, kCollectDirtyPages, kBuildMasks, kPrepareClear, kClearPages, kFinishPages };

            m_PageTable = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLevels * kLevelPages, 4) { name = "GRRP VSM Page Table" };
            m_PageTable.SetData(new uint[MaxLevels * kLevelPages]);
            m_PageMask = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLevels * kMaskStride, 4) { name = "GRRP VSM Page Mask" };
            m_Counters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, kCounterCount, 4) { name = "GRRP VSM Counters" };
            m_ClearArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 3, 4) { name = "GRRP VSM Clear Args" };
            m_Bounds = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kMaxBounds, 16) { name = "GRRP VSM Invalidation Bounds" };
            m_Views = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLevels, System.Runtime.InteropServices.Marshal.SizeOf<GpuVirtualShadowView>()) { name = "GRRP VSM Level Views" };
        }

        public GraphicsBuffer Counters => m_Counters;
        public RenderTexture Pool => m_Pool;
        public GraphicsBuffer PageTable => m_PageTable;
        public int PoolPages => m_PoolPages;
        public int LevelCount => m_LevelCount;
        public bool UpdatedThisFrame { get; private set; }
        public int LastInvalidations { get; private set; }

        internal bool EnsurePool(int pages)
        {
            if (m_Pool != null && m_PoolPages == pages && m_Pool.IsCreated())
                return true;
            ReleasePool();
            m_PoolPages = pages;
            m_PoolPagesX = Mathf.CeilToInt(Mathf.Sqrt(pages));
            while (pages % m_PoolPagesX != 0)
                m_PoolPagesX++;
            int pagesY = pages / m_PoolPagesX;
            var desc = new RenderTextureDescriptor(m_PoolPagesX * PageSize, pagesY * PageSize, GraphicsFormat.R32_UInt, GraphicsFormat.None, 1)
            {
                enableRandomWrite = true,
                msaaSamples = 1
            };
            m_Pool = new RenderTexture(desc) { name = "GRRP VSM Physical Pool", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            m_Valid = false;
            if (!m_Pool.Create())
                return false;
            m_Physical = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pages, 8) { name = "GRRP VSM Physical Pages" };
            m_Physical.SetData(new uint[pages * 2]);
            m_Lists = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pages * kListCount, 4) { name = "GRRP VSM Page Lists" };
            m_PageTable.SetData(new uint[MaxLevels * kLevelPages]);
            return true;
        }

        void ReleasePool()
        {
            if (m_Pool != null)
            {
                m_Pool.Release();
                UnityEngine.Object.DestroyImmediate(m_Pool);
                m_Pool = null;
            }
            m_Physical?.Release();
            m_Physical = null;
            m_Lists?.Release();
            m_Lists = null;
        }

        void Bind(CommandBuffer cmd)
        {
            foreach (int kernel in m_Kernels)
            {
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.PageTable, m_PageTable);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.Physical, m_Physical);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.Lists, m_Lists);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.PageMask, m_PageMask);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.Counters, m_Counters);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.ClearArgs, m_ClearArgs);
                cmd.SetComputeBufferParam(m_Compute, kernel, IDs.Bounds, m_Bounds);
                cmd.SetComputeTextureParam(m_Compute, kernel, IDs.Pool, m_Pool);
            }
        }

        public void Render(CommandBuffer cmd, GRRPWorld world, Camera camera, Vector3 lightDirection, in VirtualShadowInputs inputs,
            uint frameIndex, float windingSign, RectInt mainViewport, bool excludeDisplacedCasters)
        {
            ShadowSettings settings = m_Asset.shadows;
            Vector3 lightForward = -lightDirection.normalized;
            Quaternion rotation = Quaternion.LookRotation(lightForward, Mathf.Abs(lightForward.y) > 0.99f ? Vector3.forward : Vector3.up);
            float maxDistance = Mathf.Min(settings.maxDistance, camera.farClipPlane);
            float bias = settings.virtualResolutionBias;
            float footprintAtMax = inputs.pixelFootprint.x * maxDistance + inputs.pixelFootprint.y;
            float levelOffset = Mathf.Log(kVirtualSize / (2f * kFirstLevelHalfWidth), 2f) + bias;
            int levelCount = Mathf.FloorToInt(Mathf.Log(Mathf.Max(footprintAtMax, 1e-6f), 2f) + levelOffset) + 1;
            levelCount = Mathf.Max(levelCount, Mathf.CeilToInt(Mathf.Log(maxDistance / kFirstLevelHalfWidth, 2f)) + 1);
            int fallbackLevel = Mathf.Clamp(levelCount, 1, MaxLevels - 1);
            levelCount = fallbackLevel + 1;
            // Bound the full receiver footprint and its page halo with a fraction of the pool.
            float fallbackSide = Mathf.Max(2f, Mathf.Floor(Mathf.Sqrt(m_PoolPages * 0.25f)) - 3f);
            float fallbackHalfWidth = Mathf.Max(kFirstLevelHalfWidth * (1 << fallbackLevel),
                Mathf.Pow(2f, Mathf.Ceil(Mathf.Log(maxDistance * kPagesPerAxis / fallbackSide, 2f))));

            int settingsHash = HashCode.Combine(settings.casterExtent, settings.lodBias, settings.normalBias, m_Asset.geometry.TrianglePixelError,
                m_Asset.foliage.VoxelPixelError, m_Asset.foliage.voxelFoliage, m_Asset.foliage.PackedCoverage,
                HashCode.Combine(camera.cullingMask, excludeDisplacedCasters,
                    excludeDisplacedCasters ? world.Materials.Tessellation.MembershipVersion : 0));
            bool invalidateAll = !m_Valid || lightForward != m_LightForward || settingsHash != m_SettingsHash || world.Terrain.ContentVersion != m_TerrainVersion;
            m_LightForward = lightForward;
            m_SettingsHash = settingsHash;
            m_TerrainVersion = world.Terrain.ContentVersion;

            m_BoundsScratch.Clear();
            if (!world.Scene.GetShadowInvalidations(m_InvalidationSequence, m_BoundsScratch, kMaxBounds))
                invalidateAll = true;
            m_InvalidationSequence = world.Scene.ShadowInvalidationSequence;

            float filterMargin = settings.filter == ShadowFilter.PCF ? 0f :
                Mathf.Max(Mathf.Clamp(settings.blockerSearchRadius, 1f, 24f), Mathf.Clamp(settings.maxPenumbra, 1f, 32f));
            float margin = 3.5f + settings.normalBias + filterMargin;
            var screen = new Vector2Int(inputs.width, inputs.height);
            bool changed = invalidateAll || m_BoundsScratch.Count > 0 || levelCount != m_LevelCount ||
                inputs.viewProj != m_LastViewProj || m_LevelData[0].w != margin ||
                screen != m_LastScreen || maxDistance != m_LastDistance;
            m_LastScreen = screen;
            m_LastDistance = maxDistance;
            Vector3 cameraPosition = camera.transform.position;
            Vector3 local = Quaternion.Inverse(rotation) * cameraPosition;
            for (int i = 0; i < MaxLevels; i++)
            {
                if (i >= levelCount)
                {
                    m_LevelData[i] = Vector4.zero;
                    m_Origins[i] = Vector4.zero;
                    continue;
                }
                float halfWidth = i == fallbackLevel ? fallbackHalfWidth : kFirstLevelHalfWidth * (1 << i);
                float texel = 2f * halfWidth / kVirtualSize;
                float pageWorld = texel * PageSize;
                int centerX = Mathf.RoundToInt(local.x / pageWorld);
                int centerY = Mathf.RoundToInt(local.y / pageWorld);
                float depthReference = Mathf.Round(local.z / halfWidth) * halfWidth;
                bool invalidate = invalidateAll || i >= m_LevelCount || depthReference != m_DepthReference[i] || texel != m_LevelData[i].x;
                changed |= invalidate;

                Vector3 center = rotation * new Vector3(centerX * pageWorld, centerY * pageWorld, depthReference);
                float depthHalf = 2f * halfWidth + settings.casterExtent;
                Vector3 eye = center - lightForward * depthHalf;
                Matrix4x4 view = Matrix4x4.TRS(eye, rotation, new Vector3(1f, 1f, -1f)).inverse;
                Matrix4x4 proj = Matrix4x4.Ortho(-halfWidth, halfWidth, -halfWidth, halfWidth, 0.01f, depthHalf + 2f * halfWidth);
                Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(proj, true) * view;

                Vector4 clip = viewProj * new Vector4(0f, 0f, 0f, 1f);
                double originTexelX = (clip.x * 0.5 + 0.5) * kVirtualSize;
                double originTexelY = (-clip.y * 0.5 + 0.5) * kVirtualSize;
                var origin = new Vector2Int(-(int)Math.Round(originTexelX / PageSize), -(int)Math.Round(originTexelY / PageSize));
                Vector2Int previous = invalidate ? origin : m_Origin[i];
                changed |= origin != previous;

                m_Matrices[i] = viewProj;
                m_CullingMatrices[i] = proj * view;
                m_LodScales[i] = kVirtualSize * 0.5f * proj.m11;
                m_Origin[i] = origin;
                m_DepthReference[i] = depthReference;
                m_Origins[i] = new Vector4(origin.x, origin.y, previous.x, previous.y);
                m_LevelData[i] = new Vector4(texel, 1f / texel, invalidate ? 1f : 0f, margin);
                m_Levels[i] = new Vector4(origin.x, origin.y, texel, margin);
            }
            int tableLevels = Math.Max(levelCount, m_LevelCount);
            m_LevelCount = levelCount;
            m_Valid = true;

            const float kMinWindActivity = 1e-4f;
            Wind wind = VolumeManager.instance.stack.GetComponent<Wind>();
            bool windActive = wind == null || (wind.enabled.value && wind.strength.value > kMinWindActivity && wind.speed.value > kMinWindActivity);
            float wpoDistance = windActive ? Mathf.Max(0f, settings.virtualWpoDistance) : 0f;
            if (wind != null && wind.maxDistance.value > 0f && wpoDistance > 0f)
                wpoDistance = Mathf.Min(wpoDistance, wind.maxDistance.value);
            bool activeWpoShadows = wpoDistance > 0.01f && world.Materials.HasWpoMaterials && world.Scene.InstanceCount > 0;
            var select = new Vector4(inputs.pixelFootprint.x, inputs.pixelFootprint.y, levelOffset, levelCount);
            changed |= select != m_LastSelect || activeWpoShadows;
            m_LastSelect = select;
            m_LastViewProj = inputs.viewProj;
            UpdatedThisFrame = changed || ++m_IdleFrames >= kRefreshInterval;
            if (!UpdatedThisFrame)
            {
                BindGlobals(cmd, select, cameraPosition, maxDistance);
                return;
            }
            m_IdleFrames = 0;
            m_Frame++;
            LastInvalidations = invalidateAll ? -1 : m_BoundsScratch.Count;

            using (new ProfilingScope(cmd, Profiling.VirtualShadowPages))
            {
                Bind(cmd);
                var cs = m_Compute;
                cmd.SetComputeMatrixArrayParam(cs, IDs.Matrices, m_Matrices);
                cmd.SetComputeVectorArrayParam(cs, IDs.Origins, m_Origins);
                cmd.SetComputeVectorArrayParam(cs, IDs.LevelData, m_LevelData);
                cmd.SetComputeMatrixParam(cs, IDs.InvViewProj, inputs.invViewProj);
                cmd.SetComputeVectorParam(cs, IDs.Camera, new Vector4(cameraPosition.x, cameraPosition.y, cameraPosition.z, maxDistance));
                cmd.SetComputeVectorParam(cs, IDs.Select, select);
                cmd.SetComputeVectorParam(cs, IDs.Screen, new Vector4(inputs.width, inputs.height, 1f / inputs.width, 1f / inputs.height));
                cmd.SetComputeIntParam(cs, IDs.LevelCount, levelCount);
                cmd.SetComputeIntParam(cs, IDs.FallbackLevel, fallbackLevel);
                cmd.SetComputeIntParam(cs, IDs.PoolPages, m_PoolPages);
                cmd.SetComputeIntParam(cs, IDs.PoolPagesX, m_PoolPagesX);
                cmd.SetComputeIntParam(cs, IDs.Frame, (int)m_Frame);

                cmd.DispatchCompute(cs, kResetCounters, 1, 1, 1);
                cmd.DispatchCompute(cs, kUpdateTable, tableLevels * kLevelPages / 64, 1, 1);
                if (!invalidateAll && m_BoundsScratch.Count > 0)
                {
                    cmd.SetBufferData(m_Bounds, m_BoundsScratch, 0, 0, m_BoundsScratch.Count);
                    cmd.SetComputeIntParam(cs, IDs.BoundsCount, m_BoundsScratch.Count);
                    cmd.DispatchCompute(cs, kInvalidateBounds, (m_BoundsScratch.Count + 63) / 64, levelCount, 1);
                }
                if (!invalidateAll && activeWpoShadows && fallbackLevel > 0)
                {
                    int instanceCount = world.Scene.InstanceCount;
                    int wpoInterval = Math.Max(1, settings.virtualWpoInterval);
                    cmd.SetComputeBufferParam(cs, kInvalidateWpoInstances, IDs.Instances, world.Scene.Instances);
                    cmd.SetComputeIntParam(cs, IDs.InstanceCount, instanceCount);
                    cmd.SetComputeFloatParam(cs, IDs.WpoDistance, wpoDistance);
                    cmd.SetComputeIntParam(cs, IDs.WpoInterval, wpoInterval);
                    cmd.DispatchCompute(cs, kInvalidateWpoInstances, (instanceCount + 63) / 64, fallbackLevel, 1);
                }
                cmd.SetComputeTextureParam(cs, kMarkPages, IDs.Depth, inputs.depth, 0, RenderTextureSubElement.Depth);
                cmd.DispatchCompute(cs, kMarkPages, (inputs.width + 7) / 8, (inputs.height + 7) / 8, 1);
                cmd.DispatchCompute(cs, kBuildFreeLists, (m_PoolPages + 63) / 64, 1, 1);
                cmd.DispatchCompute(cs, kAllocateFallback, kLevelPages / 64, 1, 1);
                cmd.DispatchCompute(cs, kAllocatePages, fallbackLevel * kLevelPages / 64, 1, 1);
                cmd.DispatchCompute(cs, kCollectDirtyPages, (m_PoolPages + 63) / 64, 1, 1);
                cmd.SetComputeBufferParam(cs, kBuildMasks, IDs.RasterCounters, world.Clusters.Counters);
                cmd.DispatchCompute(cs, kBuildMasks, levelCount, 1, 1);
                cmd.DispatchCompute(cs, kPrepareClear, 1, 1, 1);
                cmd.DispatchCompute(cs, kClearPages, m_ClearArgs, 0);
            }

            using (new ProfilingScope(cmd, Profiling.VirtualShadowRaster))
            {
                FoliageSettings foliage = m_Asset.foliage;
                float triangleError = m_Asset.geometry.TrianglePixelError * settings.lodBias;
                float voxelError = foliage.VoxelPixelError * settings.lodBias;
                for (int i = 0; i < levelCount; i++)
                {
                    float texel = m_LevelData[i].x;
                    Plane[] planes = GeometryUtility.CalculateFrustumPlanes(m_CullingMatrices[i]);
                    m_ViewData[i] = new GpuVirtualShadowView
                    {
                        viewProj = m_Matrices[i],
                        plane0 = ClusterRenderer.PlaneVector(planes[0]),
                        plane1 = ClusterRenderer.PlaneVector(planes[1]),
                        plane2 = ClusterRenderer.PlaneVector(planes[2]),
                        plane3 = ClusterRenderer.PlaneVector(planes[3]),
                        plane4 = ClusterRenderer.PlaneVector(planes[4]),
                        plane5 = ClusterRenderer.PlaneVector(planes[5]),
                        lodParams = new Vector4(m_LodScales[i] / triangleError, 0.01f,
                            m_LodScales[i] / voxelError, 0f),
                        cull = new Vector4(1f / texel, settings.normalBias * texel, 0f, 0f),
                        level = i,
                        originX = m_Origin[i].x,
                        originY = m_Origin[i].y,
                        poolPagesX = m_PoolPagesX
                    };
                }
                cmd.SetBufferData(m_Views, m_ViewData, 0, 0, levelCount);

                var view = new ClusterView
                {
                    viewProj = m_Matrices[0],
                    prevViewProj = m_Matrices[0],
                    cullingViewProj = m_CullingMatrices[0],
                    position = lightDirection,
                    lodOrigin = cameraPosition,
                    cameraLodScale = 0f,
                    ortho = true,
                    shadow = true,
                    width = kVirtualSize,
                    height = kVirtualSize,
                    lodScale = m_ViewData[0].lodParams.x,
                    voxelScale = m_ViewData[0].lodParams.z,
                    voxelCoverage = foliage.PackedCoverage,
                    nearPlane = 0.01f,
                    normalBias = 0f,
                    cullingMask = (uint)camera.cullingMask,
                    frameIndex = frameIndex,
                    windingSign = windingSign,
                    virtualLevelCount = levelCount,
                    wpoShadowDistance = wpoDistance
                };
                var targets = new VirtualShadowTargets { pageTable = m_PageTable, pageMask = m_PageMask, views = m_Views, pool = m_Pool };
                world.Clusters.RenderVirtualShadowViews(cmd, view, targets, kVirtualSize, mainViewport, excludeDisplacedCasters);
                cmd.SetComputeBufferParam(m_Compute, kFinishPages, IDs.RasterCounters, world.Clusters.Counters);
                cmd.DispatchCompute(m_Compute, kFinishPages, (m_PoolPages + 63) / 64, 1, 1);
            }

            BindGlobals(cmd, select, cameraPosition, maxDistance);
        }

        void BindGlobals(CommandBuffer cmd, Vector4 select, Vector3 cameraPosition, float maxDistance)
        {
            ShadowSettings settings = m_Asset.shadows;
            cmd.SetGlobalBuffer(ShaderIDs.VsmPageTable, m_PageTable);
            cmd.SetGlobalTexture(ShaderIDs.VsmPool, m_Pool);
            cmd.SetGlobalMatrixArray(ShaderIDs.VsmMatrices, m_Matrices);
            cmd.SetGlobalVectorArray(ShaderIDs.VsmLevels, m_Levels);
            cmd.SetGlobalVector(ShaderIDs.VsmSelect, select);
            cmd.SetGlobalVector(ShaderIDs.VsmCamera, new Vector4(cameraPosition.x, cameraPosition.y, cameraPosition.z, maxDistance));
            cmd.SetGlobalVector(ShaderIDs.VsmParams, new Vector4(1f, m_PoolPagesX, settings.depthBias, settings.normalBias));
        }

        public void Dispose()
        {
            ReleasePool();
            m_PageTable.Release();
            m_PageMask.Release();
            m_Counters.Release();
            m_ClearArgs.Release();
            m_Bounds.Release();
            m_Views.Release();
        }
    }
}
