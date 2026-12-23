using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class SoftwareRasterizer : IDisposable
    {
        static readonly int s_SceneDepth = Shader.PropertyToID("_SoftwareSceneDepth");
        static readonly int s_Depth = Shader.PropertyToID("_SoftwareDepth");
        static readonly int s_Visibility = Shader.PropertyToID("_SoftwareVisibility");
        static readonly int s_Overdraw = Shader.PropertyToID("_SoftwareOverdraw");
        static readonly int s_Retest = Shader.PropertyToID("_VoxelRetest");
        static readonly int s_RetestArgs = Shader.PropertyToID("_VoxelRetestArgs");
        static readonly int s_RetestCapacity = Shader.PropertyToID("_VoxelRetestCapacity");
        static readonly int s_Pass = Shader.PropertyToID("_SoftwareRasterPass");
        static readonly int s_CountOverdraw = Shader.PropertyToID("_SoftwareCountOverdraw");
        static readonly int s_OcclusionCulling = Shader.PropertyToID("_VoxelOcclusionCulling");
        static readonly int s_Viewport = Shader.PropertyToID("_SoftwareViewport");
        static readonly int s_ListCapacity = Shader.PropertyToID("_SoftwareListCapacity");
        static readonly int s_RasterArgsOut = Shader.PropertyToID("_SoftwareRasterArgsOut");
        static readonly int s_VoxelOrderState = Shader.PropertyToID("_VoxelOrderState");
        static readonly int s_VoxelOrderStateRead = Shader.PropertyToID("_VoxelOrderStateRead");
        static readonly int s_VoxelOrderArgs = Shader.PropertyToID("_VoxelOrderArgs");
        static readonly int s_VoxelOrderOut = Shader.PropertyToID("_VoxelOrderOut");
        static readonly int s_VoxelOrderRead = Shader.PropertyToID("_VoxelOrderRead");
        static readonly int s_VoxelDepthBin = Shader.PropertyToID("_VoxelDepthBin");
        static readonly int s_VoxelBrickRanges = Shader.PropertyToID("_VoxelBrickRanges");
        static readonly int s_VoxelBricks = Shader.PropertyToID("_VoxelBricks");
        static readonly int s_VoxelBrickRangeCount = Shader.PropertyToID("_VoxelBrickRangeCount");
        static readonly int s_VoxelBrickInverseViewProjection = Shader.PropertyToID("_VoxelBrickInverseViewProjection");
        static readonly int s_BrickVisibilityArgs = Shader.PropertyToID("_BrickVisibilityArgs");
        static readonly int s_BrickVisibilityArgsRead = Shader.PropertyToID("_BrickVisibilityArgsRead");
        static readonly int s_BrickVisibilityOut = Shader.PropertyToID("_BrickVisibilityOut");
        static readonly int s_BrickVisibilityRead = Shader.PropertyToID("_BrickVisibilityRead");
        internal static readonly ProfilingSampler RasterSampler = new ProfilingSampler("Software Raster");
        internal static readonly ProfilingSampler ClearSampler = new ProfilingSampler("Software Raster Clear");
        internal static readonly ProfilingSampler VoxelBrickSampler = new ProfilingSampler("Voxel Brick Raster");
        internal static readonly ProfilingSampler VoxelBrickDepthSampler = new ProfilingSampler("Voxel Brick Depth");
        internal static readonly ProfilingSampler VoxelBrickVisibilitySampler = new ProfilingSampler("Voxel Brick Visibility");
        internal static readonly ProfilingSampler VoxelOrderSampler = new ProfilingSampler("Voxel Depth Binning");
        internal static readonly ProfilingSampler VoxelDepthSampler = new ProfilingSampler("Voxel Splat Depth");
        internal static readonly ProfilingSampler VoxelVisibilitySampler = new ProfilingSampler("Voxel Splat Visibility");
        internal static readonly ProfilingSampler VoxelRetestSampler = new ProfilingSampler("Voxel Retests");
        internal static readonly ProfilingSampler ImpostorSampler = new ProfilingSampler("Software Impostors");
        const int kRetestArgsOffset = 4;
        const int kBrickVisibilityArgsOffset = 4;
        // Three uint3 dispatch records, matching the offsets in SoftwareRaster.compute.
        const int kVoxelOrderNearArgsOffset = 12;
        const int kVoxelOrderFarArgsOffset = 24;

        struct RasterKernels
        {
            public int list, depth, visibility;
            public uint mask;
        }

        readonly RasterKernels[] m_Kernels = new RasterKernels[4];
        ComputeShader m_Shader;
        int m_Clear, m_PrepareRetest, m_RetestDepth, m_RetestVisibility, m_BuildFallback;
        int m_PrepareVoxelOrder, m_BinVoxelDepth, m_FinishVoxelOrder, m_OrderedSplatDepth;
        int m_ClearBricks, m_PrepareBrickVisibility, m_BrickDepth, m_BrickRetestDepth, m_BrickVisibility, m_OrderedBrickDepth;
        bool m_VoxelOrderSupported;
        bool m_Checked;
        uint m_SupportedLists;
        RenderTexture m_EmptyOverdraw;
        GraphicsBuffer m_Retest;
        GraphicsBuffer m_RetestArgs;
        GraphicsBuffer m_VoxelOrderState;
        GraphicsBuffer m_VoxelOrderArgs;
        GraphicsBuffer m_VoxelOrderList;
        GraphicsBuffer m_BrickVisibilityArgs;
        GraphicsBuffer m_BrickVisibilityList;

        public uint SupportedLists
        {
            get
            {
                if (m_Checked)
                    return m_SupportedLists;

                m_Checked = true;
                m_Shader = GRRPResources.SoftwareRaster;
                if (m_Shader == null)
                    return 0;

                m_Clear = FindSupported("Clear");
                if (m_Clear < 0)
                    return 0;

                m_PrepareRetest = FindSupported("PrepareRetest");
                m_RetestDepth = FindSupported("RetestDepth");
                m_RetestVisibility = FindSupported("RetestVisibility");
                m_BuildFallback = FindSupported("BuildFallback");
                if (m_PrepareRetest >= 0 && m_RetestDepth >= 0 && m_RetestVisibility >= 0)
                {
                    Register(0, ClusterRenderer.ListVoxel, "SplatDepth", "SplatVisibility");
                    m_PrepareVoxelOrder = FindSupported("PrepareVoxelOrder");
                    m_BinVoxelDepth = FindSupported("BinVoxelDepth");
                    m_FinishVoxelOrder = FindSupported("FinishVoxelOrder");
                    m_OrderedSplatDepth = FindSupported("OrderedSplatDepth");
                    m_ClearBricks = FindSupported("ClearBricks");
                    m_PrepareBrickVisibility = FindSupported("PrepareBrickVisibility");
                    m_BrickDepth = FindSupported("BrickDepth");
                    m_BrickRetestDepth = FindSupported("BrickRetestDepth");
                    m_BrickVisibility = FindSupported("BrickVisibility");
                    m_OrderedBrickDepth = FindSupported("OrderedBrickDepth");
                    m_VoxelOrderSupported = m_PrepareVoxelOrder >= 0 && m_BinVoxelDepth >= 0 &&
                        m_FinishVoxelOrder >= 0 && m_OrderedSplatDepth >= 0;
                }
                if (m_BuildFallback >= 0)
                {
                    Register(1, ClusterRenderer.ListSoftwareOpaque, "OpaqueDepth", "OpaqueVisibility");
                    Register(2, ClusterRenderer.ListSoftwareMasked, "MaskedDepth", "MaskedVisibility");
                }
                Register(3, ClusterRenderer.ListImpostor, "ImpostorDepth", "ImpostorVisibility");
                return m_SupportedLists;
            }
        }

        int FindSupported(string name)
        {
            if (!m_Shader.HasKernel(name))
                return -1;
            int kernel = m_Shader.FindKernel(name);
            return m_Shader.IsSupported(kernel) ? kernel : -1;
        }

        void Register(int index, int list, string depthName, string visibilityName)
        {
            int depth = FindSupported(depthName);
            int visibility = FindSupported(visibilityName);
            if (depth < 0 || visibility < 0)
                return;
            m_Kernels[index] = new RasterKernels { list = list, depth = depth, visibility = visibility, mask = 1u << list };
            m_SupportedLists |= 1u << list;
        }

        public void Raster(CommandBuffer cmd, in ClusterTargets targets, int viewSlot, int pass, uint mask,
            GraphicsBuffer viewConstants, GraphicsBuffer rasterArgs, GraphicsBuffer visible, GraphicsBuffer counters,
            int listCapacity, GeometryRegistry geometry, SceneSystem scene, MaterialRegistry materials,
            FoliageSettings foliage, Matrix4x4 viewProjection)
        {
            var sceneDepth = targets.depth;
            var depthTarget = targets.softwareDepth;
            var visibilityTarget = targets.softwareVisibility;
            Texture hiZ = targets.hiZ != null ? (Texture)targets.hiZ : Texture2D.blackTexture;
            using (new ProfilingScope(cmd, RasterSampler))
            {
                var cs = m_Shader;
                RectInt viewport = targets.viewport;
                bool voxels = (mask & (1u << ClusterRenderer.ListVoxel)) != 0;
                bool retest = voxels && pass > 0;
                bool useBricks = voxels && foliage.voxelBrickRaster && geometry.VoxelBricks.RangeCount != 0 &&
                    m_ClearBricks >= 0 && m_PrepareBrickVisibility >= 0 && m_BrickDepth >= 0 &&
                    m_BrickRetestDepth >= 0 && m_BrickVisibility >= 0;
                bool orderedVoxelDepth = voxels && foliage.frontToBackVoxelRaster && m_VoxelOrderSupported &&
                    (!useBricks || m_OrderedBrickDepth >= 0);
                m_RetestArgs ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 4, 4)
                    { name = "GRRP Voxel Retest Args" };
                // The renderer's per-list capacity is fixed for its entire lifetime.
                if (voxels && m_Retest == null)
                    m_Retest = new GraphicsBuffer(GraphicsBuffer.Target.Structured, listCapacity, 8) { name = "GRRP Voxel Retest" };

                cmd.SetComputeConstantBufferParam(cs, ShaderIDs.GRRPView, viewConstants, viewSlot * 512, 512);
                cmd.SetComputeIntParams(cs, s_Viewport, viewport.x, viewport.y, viewport.width, viewport.height);
                cmd.SetComputeIntParam(cs, s_Pass, pass);
                cmd.SetComputeIntParam(cs, s_ListCapacity, listCapacity);
                cmd.SetComputeIntParam(cs, s_CountOverdraw, targets.overdraw != null ? 1 : 0);
                if (voxels)
                {
                    cmd.SetComputeIntParam(cs, s_OcclusionCulling, foliage.voxelOcclusionCulling ? 1 : 0);
                    cmd.SetComputeIntParam(cs, s_RetestCapacity, m_Retest.count);
                }

                if (useBricks)
                {
                    m_BrickVisibilityArgs ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 4, sizeof(uint))
                        { name = "GRRP Voxel Brick Visibility Args" };
                    m_BrickVisibilityList ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, listCapacity, 2 * sizeof(uint))
                        { name = "GRRP Voxel Brick Visibility Work" };
                    cmd.SetComputeIntParam(cs, s_VoxelBrickRangeCount, geometry.VoxelBricks.RangeCount);
                    cmd.SetComputeMatrixParam(cs, s_VoxelBrickInverseViewProjection, viewProjection.inverse);
                }

                int clearKernel = useBricks ? m_ClearBricks : m_Clear;
                cmd.SetComputeTextureParam(cs, clearKernel, s_Depth, targets.softwareDepth);
                cmd.SetComputeTextureParam(cs, clearKernel, s_Visibility, targets.softwareVisibility);
                cmd.SetComputeBufferParam(cs, clearKernel, s_RetestArgs, m_RetestArgs);
                if (useBricks)
                    cmd.SetComputeBufferParam(cs, clearKernel, s_BrickVisibilityArgs, m_BrickVisibilityArgs);
                using (new ProfilingScope(cmd, ClearSampler))
                    cmd.DispatchCompute(cs, clearKernel, (viewport.width + 7) / 8, (viewport.height + 7) / 8, 1);
                if (retest && (!useBricks || !orderedVoxelDepth))
                {
                    cmd.SetComputeBufferParam(cs, m_PrepareRetest, s_RetestArgs, m_RetestArgs);
                    using (new ProfilingScope(cmd, VoxelRetestSampler))
                        cmd.DispatchCompute(cs, m_PrepareRetest, 1, 1, 1);
                }

                RenderTexture overdraw = targets.overdraw != null ? targets.overdraw : EmptyOverdraw();
                // All lists resolve depth before any list elects the winner's visibility.
                for (int phase = 0; phase < 2; phase++)
                {
                    bool depth = phase == 0;
                    foreach (var kernels in m_Kernels)
                    {
                        if ((mask & kernels.mask) == 0)
                            continue;
                        if (orderedVoxelDepth && depth && kernels.list == ClusterRenderer.ListVoxel)
                        {
                            RasterOrderedVoxelDepth();
                            continue;
                        }

                        bool brickKernel = useBricks && kernels.list == ClusterRenderer.ListVoxel;
                        int kernel = depth ? kernels.depth : kernels.visibility;
                        if (brickKernel)
                            kernel = depth ? m_BrickDepth : m_BrickVisibility;
                        Bind(kernel, kernels.list, depth);
                        uint offset = (uint)(ClusterRenderer.RasterArgsOffset(pass, kernels.list) + 8);
                        if (brickKernel)
                        {
                            BindVoxelBricks(kernel);
                            if (depth)
                            {
                                BindBrickVisibilityOutput(kernel);
                                using (new ProfilingScope(cmd, VoxelBrickSampler))
                                using (new ProfilingScope(cmd, VoxelBrickDepthSampler))
                                    cmd.DispatchCompute(cs, kernel, rasterArgs, offset);
                            }
                            else
                                RasterBrickVisibility(kernel);
                            continue;
                        }
                        ProfilingSampler sampler = kernels.list switch
                        {
                            ClusterRenderer.ListVoxel => depth ? VoxelDepthSampler : VoxelVisibilitySampler,
                            ClusterRenderer.ListImpostor => ImpostorSampler,
                            _ => null
                        };
                        if (sampler == null)
                        {
                            cmd.DispatchCompute(cs, kernel, rasterArgs, offset);
                            continue;
                        }

                        using (new ProfilingScope(cmd, sampler))
                            cmd.DispatchCompute(cs, kernel, rasterArgs, offset);
                    }
                    if (retest && (depth ? !orderedVoxelDepth : !useBricks))
                    {
                        int kernel = depth ? (useBricks ? m_BrickRetestDepth : m_RetestDepth) : m_RetestVisibility;
                        Bind(kernel, ClusterRenderer.ListVoxel, depth);
                        if (useBricks)
                        {
                            BindVoxelBricks(kernel);
                            BindBrickVisibilityOutput(kernel);
                        }
                        using (new ProfilingScope(cmd, VoxelRetestSampler))
                            cmd.DispatchCompute(cs, kernel, m_RetestArgs, kRetestArgsOffset);
                    }
                }

                if ((mask & ClusterRenderer.SoftwareTriangleMask) != 0)
                {
                    cmd.SetComputeBufferParam(cs, m_BuildFallback, s_RasterArgsOut, rasterArgs);
                    cmd.SetComputeBufferParam(cs, m_BuildFallback, ShaderIDs.Counters, counters);
                    cmd.DispatchCompute(cs, m_BuildFallback, 1, 1, 1);
                }

                void RasterOrderedVoxelDepth()
                {
                    m_VoxelOrderState ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw, 5, sizeof(uint))
                        { name = "GRRP Voxel Depth Order State" };
                    m_VoxelOrderArgs ??= new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 9, sizeof(uint))
                        { name = "GRRP Voxel Depth Order Args" };
                    m_VoxelOrderList ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, listCapacity, sizeof(uint))
                        { name = "GRRP Voxel Depth Order List" };

                    using (new ProfilingScope(cmd, VoxelOrderSampler))
                    {
                        BindVoxelOrderInput(m_PrepareVoxelOrder);
                        cmd.SetComputeBufferParam(cs, m_PrepareVoxelOrder, s_RetestArgs, m_RetestArgs);
                        cmd.SetComputeBufferParam(cs, m_PrepareVoxelOrder, s_VoxelOrderArgs, m_VoxelOrderArgs);
                        cmd.DispatchCompute(cs, m_PrepareVoxelOrder, 1, 1, 1);

                        BindVoxelOrderInput(m_BinVoxelDepth);
                        cmd.SetComputeBufferParam(cs, m_BinVoxelDepth, s_VoxelOrderOut, m_VoxelOrderList);
                        cmd.DispatchCompute(cs, m_BinVoxelDepth, m_VoxelOrderArgs, 0);

                        cmd.SetComputeBufferParam(cs, m_FinishVoxelOrder, s_VoxelOrderStateRead, m_VoxelOrderState);
                        cmd.SetComputeBufferParam(cs, m_FinishVoxelOrder, s_VoxelOrderArgs, m_VoxelOrderArgs);
                        cmd.DispatchCompute(cs, m_FinishVoxelOrder, 1, 1, 1);
                    }

                    int kernel = useBricks ? m_OrderedBrickDepth : m_OrderedSplatDepth;
                    Bind(kernel, ClusterRenderer.ListVoxel, true);
                    if (useBricks)
                    {
                        BindVoxelBricks(kernel);
                        BindBrickVisibilityOutput(kernel);
                    }
                    cmd.SetComputeBufferParam(cs, kernel, s_VoxelOrderStateRead, m_VoxelOrderState);
                    cmd.SetComputeBufferParam(cs, kernel, s_VoxelOrderRead, m_VoxelOrderList);
                    using (new ProfilingScope(cmd, useBricks ? VoxelBrickSampler : VoxelDepthSampler))
                    {
                        if (useBricks)
                        {
                            using (new ProfilingScope(cmd, VoxelBrickDepthSampler))
                                DispatchDepthBins();
                        }
                        else
                            DispatchDepthBins();
                    }

                    void DispatchDepthBins()
                    {
                        cmd.SetComputeIntParam(cs, s_VoxelDepthBin, 0);
                        cmd.DispatchCompute(cs, kernel, m_VoxelOrderArgs, kVoxelOrderNearArgsOffset);
                        cmd.SetComputeIntParam(cs, s_VoxelDepthBin, 1);
                        cmd.DispatchCompute(cs, kernel, m_VoxelOrderArgs, kVoxelOrderFarArgsOffset);
                    }
                }

                void BindVoxelBricks(int kernel)
                {
                    cmd.SetComputeBufferParam(cs, kernel, s_VoxelBrickRanges, geometry.VoxelBricks.Ranges);
                    cmd.SetComputeBufferParam(cs, kernel, s_VoxelBricks, geometry.VoxelBricks.Bricks);
                }

                void RasterBrickVisibility(int kernel)
                {
                    using (new ProfilingScope(cmd, VoxelBrickSampler))
                    using (new ProfilingScope(cmd, VoxelBrickVisibilitySampler))
                    {
                        cmd.SetComputeBufferParam(cs, m_PrepareBrickVisibility, s_BrickVisibilityArgs, m_BrickVisibilityArgs);
                        cmd.DispatchCompute(cs, m_PrepareBrickVisibility, 1, 1, 1);
                        cmd.SetComputeBufferParam(cs, kernel, s_BrickVisibilityArgsRead, m_BrickVisibilityArgs);
                        cmd.SetComputeBufferParam(cs, kernel, s_BrickVisibilityRead, m_BrickVisibilityList);
                        cmd.DispatchCompute(cs, kernel, m_BrickVisibilityArgs, kBrickVisibilityArgsOffset);
                    }
                }

                void BindBrickVisibilityOutput(int kernel)
                {
                    cmd.SetComputeBufferParam(cs, kernel, s_BrickVisibilityArgs, m_BrickVisibilityArgs);
                    cmd.SetComputeBufferParam(cs, kernel, s_BrickVisibilityOut, m_BrickVisibilityList);
                }

                void BindVoxelOrderInput(int kernel)
                {
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.RasterArgs, rasterArgs);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Visible, visible);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Instances, scene.Instances);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Clusters, geometry.Clusters);
                    cmd.SetComputeBufferParam(cs, kernel, s_Retest, m_Retest);
                    cmd.SetComputeBufferParam(cs, kernel, s_VoxelOrderState, m_VoxelOrderState);
                }

                void Bind(int kernel, int list, bool depth)
                {
                    bool voxelList = list == ClusterRenderer.ListVoxel;
                    bool triangleList = list == ClusterRenderer.ListSoftwareOpaque || list == ClusterRenderer.ListSoftwareMasked;
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.RasterArgs, rasterArgs);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Instances, scene.Instances);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Clusters, geometry.Clusters);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Meshes, geometry.Meshes);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PageTable, geometry.PageTable);
                    cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.PagePool, geometry.PagePool);
                    cmd.SetComputeBufferParam(cs, kernel, depth && triangleList ? ShaderIDs.VisibleOut : ShaderIDs.Visible, visible);
                    if (depth || !triangleList)
                        cmd.SetComputeTextureParam(cs, kernel, s_SceneDepth, sceneDepth, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeTextureParam(cs, kernel, s_Depth, depthTarget);
                    if (depth)
                        cmd.SetComputeTextureParam(cs, kernel, s_Overdraw, overdraw);
                    else
                        cmd.SetComputeTextureParam(cs, kernel, s_Visibility, visibilityTarget);

                    if (voxelList)
                    {
                        cmd.SetComputeBufferParam(cs, kernel, s_Retest, m_Retest);
                        cmd.SetComputeBufferParam(cs, kernel, s_RetestArgs, m_RetestArgs);
                        cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.HiZ, hiZ);
                    }
                    else if (triangleList)
                    {
                        if (depth)
                            cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Counters, counters);
                        cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.Materials, materials.Buffer);
                        cmd.SetComputeBufferParam(cs, kernel, ShaderIDs.InstanceMaterials, scene.InstanceMaterials);
                        if (list == ClusterRenderer.ListSoftwareMasked)
                            cmd.SetComputeTextureParam(cs, kernel, ShaderIDs.AlphaAtlas, materials.AlphaAtlas);
                    }
                }
            }
        }

        RenderTexture EmptyOverdraw()
        {
            if (m_EmptyOverdraw == null)
                m_EmptyOverdraw = CameraRenderer.Create("GRRP Software Overdraw Placeholder", 1, 1, GraphicsFormat.R32_UInt, true);
            return m_EmptyOverdraw;
        }

        public void Dispose()
        {
            CameraRenderer.Release(ref m_EmptyOverdraw);
            m_Retest?.Release();
            m_RetestArgs?.Release();
            m_VoxelOrderState?.Release();
            m_VoxelOrderArgs?.Release();
            m_VoxelOrderList?.Release();
            m_BrickVisibilityArgs?.Release();
            m_BrickVisibilityList?.Release();
            m_Retest = null;
            m_RetestArgs = null;
            m_VoxelOrderState = null;
            m_VoxelOrderArgs = null;
            m_VoxelOrderList = null;
            m_BrickVisibilityArgs = null;
            m_BrickVisibilityList = null;
        }
    }
}
