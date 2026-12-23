using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeSoftwareRasterPacket
    {
        public const int SrvCount = 17;
        public const int UavCount = 9;

        public uint magic;
        public uint listMask;
        public uint useBricks;
        public uint useDepthBins;
        public IntPtr sceneDepth;
        public IntPtr viewConstants;
        public IntPtr packed;
        public uint viewOffset;
        public uint reserved;
        public fixed int viewport[4];
        public uint pass, countOverdraw, listCapacity, retestCapacity;
        public uint occlusion, brickRangeCount, depthBin, padding;
        public Matrix4x4 inverseViewProjection;
        public fixed byte bindings[(SrvCount + UavCount) * 16];
    }

    sealed unsafe class NativeSoftwareRasterizer : IDisposable
    {
        static readonly ProfilingSampler s_Raster = new ProfilingSampler("Software Raster + Merge (Native SM 6.6)");
        const int kRasterArgsSrv = 12;
        const int kHiZSrv = 14;
        const int kBrickRangesSrv = 15;
        const int kBricksSrv = 16;

        // Table UAV entries start at u1; the packed buffer is the root UAV u0.
        const int kOverdraw = 0;
        const int kFallbackArgs = 1;
        const int kCounters = 2;
        const int kRetestCount = 3;
        const int kRetests = 4;
        const int kBinState = 5;
        const int kIndirect = 6;
        const int kBinList = 7;
        const int kVisibleOut = 8;

        GraphicsBuffer m_RetestCount, m_Retests, m_Indirect, m_BinState, m_BinList;
        GraphicsBuffer m_BrickRanges, m_Bricks;
        NativeBindingSource m_RetestCountBinding, m_RetestsBinding, m_IndirectBinding, m_BinStateBinding, m_BinListBinding;
        NativeBindingSource m_BrickRangesBinding, m_BricksBinding, m_CountersBinding;

        public void Raster(CommandBuffer cmd, in ClusterTargets targets, in NativeRasterCall call,
            NativeBindingSource[] hardwareBindings, uint mask, int pass, int argsWords,
            GraphicsBuffer counters, int listCapacity, GeometryRegistry geometry, FoliageSettings foliage,
            Matrix4x4 viewProjection)
        {
            bool voxels = (mask & (1u << ClusterRenderer.ListVoxel)) != 0;
            bool triangles = (mask & ClusterRenderer.SoftwareTriangleMask) != 0;
            bool bricks = voxels && foliage.voxelBrickRaster && geometry.VoxelBricks.RangeCount > 0;
            bool ordered = voxels && foliage.frontToBackVoxelRaster;
            bool indirect = ordered || (voxels && pass != 0);

            if (m_RetestCount == null)
            {
                m_RetestCount = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 1, sizeof(uint))
                    { name = "GRRP Native Voxel Retest Count" };
                m_RetestCountBinding = NativeBindingSource.Raw(m_RetestCount);
            }
            if (voxels && m_Retests == null)
            {
                m_Retests = new GraphicsBuffer(GraphicsBuffer.Target.Structured, listCapacity, 2 * sizeof(uint))
                    { name = "GRRP Native Voxel Retests" };
                m_RetestsBinding = NativeBindingSource.Buffer(m_Retests);
            }
            if (indirect && m_Indirect == null)
            {
                // Bin / near / far / retest, each a uint3 dispatch record.
                m_Indirect = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 12, sizeof(uint))
                    { name = "GRRP Native Software Raster Dispatches" };
                m_IndirectBinding = NativeBindingSource.Raw(m_Indirect);
            }
            if (ordered && m_BinState == null)
            {
                m_BinState = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 5, sizeof(uint))
                    { name = "GRRP Native Voxel Depth Order State" };
                m_BinList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, listCapacity, sizeof(uint))
                    { name = "GRRP Native Voxel Depth Order List" };
                m_BinStateBinding = NativeBindingSource.Raw(m_BinState);
                m_BinListBinding = NativeBindingSource.Buffer(m_BinList);
            }
            if (triangles && m_CountersBinding.NativePointer == IntPtr.Zero)
                m_CountersBinding = NativeBindingSource.Raw(counters);
            if (bricks)
            {
                if (m_BrickRanges != geometry.VoxelBricks.Ranges)
                {
                    m_BrickRanges = geometry.VoxelBricks.Ranges;
                    m_BrickRangesBinding = NativeBindingSource.Buffer(m_BrickRanges);
                }
                if (m_Bricks != geometry.VoxelBricks.Bricks)
                {
                    m_Bricks = geometry.VoxelBricks.Bricks;
                    m_BricksBinding = NativeBindingSource.Buffer(m_Bricks);
                }
            }

            NativePackedRasterPacket* renderPacket = NativeRaster.AllocateSoftwarePacket();
            NativeSoftwareRasterPacket* packet = &renderPacket->compute;
            packet->listMask = mask;
            packet->useBricks = bricks ? 1u : 0u;
            packet->useDepthBins = ordered ? 1u : 0u;
            packet->sceneDepth = call.depthTarget;
            packet->viewConstants = call.constants;
            packet->viewOffset = (uint)call.constantsOffset;
            packet->packed = targets.softwarePacked.NativePointer;
            packet->viewport[0] = targets.viewport.x;
            packet->viewport[1] = targets.viewport.y;
            packet->viewport[2] = targets.viewport.width;
            packet->viewport[3] = targets.viewport.height;
            packet->pass = (uint)pass;
            packet->countOverdraw = targets.overdraw != null ? 1u : 0u;
            packet->listCapacity = (uint)listCapacity;
            packet->retestCapacity = voxels ? (uint)listCapacity : 0u;
            packet->occlusion = foliage.voxelOcclusionCulling ? 1u : 0u;
            packet->brickRangeCount = bricks ? (uint)geometry.VoxelBricks.RangeCount : 0u;
            if (bricks)
                packet->inverseViewProjection = viewProjection.inverse;

            var srvs = (NativeResourceBinding*)packet->bindings;
            var uavs = srvs + NativeSoftwareRasterPacket.SrvCount;
            for (int i = 0; i <= 8; i++)
                Set(srvs, i, hardwareBindings[i]);
            var args = new NativeBindingSource { NativePointer = call.args, count = (uint)argsWords };
            Set(srvs, kRasterArgsSrv, args);
            if (voxels)
            {
                Set(srvs, kHiZSrv, targets.softwareHiZ);
                Set(uavs, kRetests, m_RetestsBinding);
            }
            if (bricks)
            {
                Set(srvs, kBrickRangesSrv, m_BrickRangesBinding);
                Set(srvs, kBricksSrv, m_BricksBinding);
            }
            if (triangles)
            {
                Set(uavs, kFallbackArgs, args);
                Set(uavs, kCounters, m_CountersBinding);
                Set(uavs, kVisibleOut, hardwareBindings[0]);
            }
            if (indirect)
                Set(uavs, kIndirect, m_IndirectBinding);
            if (ordered)
            {
                Set(uavs, kBinState, m_BinStateBinding);
                Set(uavs, kBinList, m_BinListBinding);
            }
            Set(uavs, kOverdraw, hardwareBindings[NativeRaster.OverdrawSlot]);
            Set(uavs, kRetestCount, m_RetestCountBinding);

            using (new ProfilingScope(cmd, SoftwareRasterizer.RasterSampler))
            using (new ProfilingScope(cmd, s_Raster))
                NativeRaster.IssueSoftwareRaster(cmd, renderPacket, call, hardwareBindings);
        }

        static void Set(NativeResourceBinding* bindings, int index, NativeBindingSource source)
        {
            bindings[index].resource = source.NativePointer;
            bindings[index].count = source.count;
            bindings[index].stride = source.stride;
        }

        public void Dispose()
        {
            m_RetestCount?.Release();
            m_Retests?.Release();
            m_Indirect?.Release();
            m_BinState?.Release();
            m_BinList?.Release();
        }
    }
}
