using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Derived camera raster data. The streamed voxel records still own material data and stable IDs.
    sealed unsafe class VoxelBrickCache : IDisposable
    {
        const int BrickEdge = 4;
        const int CoordinateBits = 8;
        const uint CoordinateMask = (1u << CoordinateBits) - 1u;
        const uint CoordinatesMask = (1u << (3 * CoordinateBits)) - 1u;
        const uint VoxelClusterFlag = 1u << 24;
        const int MaxClusterVoxels = 32;
        const int VoxelHeaderBytes = 4 * sizeof(uint);
        const int VoxelStrideBytes = 4 * sizeof(uint);

        internal readonly struct Source
        {
            public readonly int cluster;
            public readonly uint offset;
            public readonly int count;

            public Source(int cluster, uint offset, int count)
            {
                this.cluster = cluster;
                this.offset = offset;
                this.count = count;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Brick
        {
            public uint originAndFirst;
            public uint occupancyLow;
            public uint occupancyHigh;
            public uint bounds;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BrickRange
        {
            public uint start;
            public uint count;
        }

        internal sealed class EncodedPage
        {
            public Source[] sources;
            public BrickRange[] ranges;
            public Brick[] bricks;
            public int UploadBytes => bricks.Length * sizeof(Brick) + sources.Length * sizeof(BrickRange);
        }

        struct Slot
        {
            public Source[] sources;
            public int start;
            public int count;
        }

        readonly Slot[] m_Slots;
        readonly RangeAllocator m_Allocator = new RangeAllocator();
        readonly GpuBuffer m_BrickBuffer = new GpuBuffer("GRRP Voxel Bricks", GraphicsBuffer.Target.Structured, sizeof(Brick));
        readonly GpuBuffer m_RangeBuffer = new GpuBuffer("GRRP Voxel Brick Ranges", GraphicsBuffer.Target.Structured, sizeof(BrickRange));
        NativeList<Brick> m_Bricks = new NativeList<Brick>(64, Allocator.Persistent);
        NativeList<BrickRange> m_Ranges = new NativeList<BrickRange>(64, Allocator.Persistent);
        int2Range m_DirtyBricks, m_DirtyRanges;

        public VoxelBrickCache(int slotCount) => m_Slots = new Slot[slotCount];

        public GraphicsBuffer Bricks => m_BrickBuffer.Buffer;
        public GraphicsBuffer Ranges => m_RangeBuffer.Buffer;
        public int RangeCount => m_Ranges.Length;

        public static Source[][] Index(NativeList<GpuCluster> clusters, int first, int count, int pageCount)
        {
            var byPage = new List<Source>[pageCount];
            for (int i = first; i < first + count; i++)
            {
                GpuCluster cluster = clusters[i];
                if ((cluster.counts & VoxelClusterFlag) == 0u || cluster.page >= pageCount)
                    continue;
                int voxelCount = (int)(cluster.counts & 0xFFu);
                if (voxelCount > 0 && voxelCount <= MaxClusterVoxels)
                {
                    var list = byPage[cluster.page] ??= new List<Source>();
                    list.Add(new Source(i, cluster.dataOffset, voxelCount));
                }
            }

            var result = new Source[pageCount][];
            for (int page = 0; page < pageCount; page++)
                result[page] = byPage[page]?.ToArray();
            return result;
        }

        public static EncodedPage Encode(Source[] sources, IntPtr address, int byteCount)
        {
            if (sources == null)
                return null;
            var bricks = new List<Brick>(sources.Length);
            var ranges = new BrickRange[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                Source source = sources[i];
                if ((long)source.offset + VoxelHeaderBytes + source.count * VoxelStrideBytes > byteCount)
                    continue;
                var records = (byte*)address + (int)source.offset + VoxelHeaderBytes;
                int start = bricks.Count;
                if (!EncodeCluster(records, source.count, bricks))
                {
                    bricks.RemoveRange(start, bricks.Count - start);
                    continue;
                }
                ranges[i] = new BrickRange { start = (uint)start, count = (uint)(bricks.Count - start) };
            }
            return bricks.Count == 0 ? null : new EncodedPage { sources = sources, ranges = ranges, bricks = bricks.ToArray() };
        }

        static bool EncodeCluster(byte* records, int count, List<Brick> bricks)
        {
            uint origin = uint.MaxValue;
            uint originMask = CoordinatesMask & ~(uint)((BrickEdge - 1) |
                ((BrickEdge - 1) << CoordinateBits) | ((BrickEdge - 1) << (2 * CoordinateBits)));
            Brick brick = default;
            int lastCell = -1;
            int minX = 0, minY = 0, minZ = 0, maxX = 0, maxY = 0, maxZ = 0;
            for (int i = 0; i < count; i++)
            {
                uint packed = *(uint*)(records + i * VoxelStrideBytes);
                uint cellOrigin = packed & originMask;
                int x = (int)(packed & (BrickEdge - 1));
                int y = (int)((packed >> CoordinateBits) & (BrickEdge - 1));
                int z = (int)((packed >> (2 * CoordinateBits)) & (BrickEdge - 1));
                if (origin != cellOrigin)
                {
                    if (lastCell >= 0)
                        FinishBrick();
                    origin = cellOrigin;
                    brick = new Brick { originAndFirst = origin | ((uint)i << (3 * CoordinateBits)) };
                    minX = maxX = x;
                    minY = maxY = y;
                    minZ = maxZ = z;
                    lastCell = -1;
                }

                int morton = (x & 1) | ((y & 1) << 1) | ((z & 1) << 2) |
                    ((x & 2) << 2) | ((y & 2) << 3) | ((z & 2) << 4);
                // Rank in the mask must map back to the original, Morton-ordered voxel record.
                if (morton <= lastCell)
                    return false;
                lastCell = morton;
                if (morton < 32)
                    brick.occupancyLow |= 1u << morton;
                else
                    brick.occupancyHigh |= 1u << (morton - 32);
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                minZ = Math.Min(minZ, z);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                maxZ = Math.Max(maxZ, z);
            }
            FinishBrick();
            return true;

            void FinishBrick()
            {
                brick.bounds = (uint)(minX | (minY << 2) | (minZ << 4) |
                    (maxX << 6) | (maxY << 8) | (maxZ << 10));
                bricks.Add(brick);
            }
        }

        public void SetPage(int slot, EncodedPage page)
        {
            if (page == null)
                return;
            int count = page.bricks.Length;
            int start = m_Allocator.Allocate(count);
            if (m_Bricks.Length < start + count)
                m_Bricks.Resize(start + count, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < count; i++)
                m_Bricks[start + i] = page.bricks[i];
            m_DirtyBricks.Add(start, count);

            for (int i = 0; i < page.sources.Length; i++)
            {
                int cluster = page.sources[i].cluster;
                if (m_Ranges.Length <= cluster)
                    m_Ranges.Resize(cluster + 1, NativeArrayOptions.ClearMemory);
                BrickRange range = page.ranges[i];
                if (range.count != 0u)
                    range.start += (uint)start;
                m_Ranges[cluster] = range;
                m_DirtyRanges.Add(cluster, 1);
            }
            m_Slots[slot] = new Slot { sources = page.sources, start = start, count = count };
        }

        public void FreePage(int slot)
        {
            Slot page = m_Slots[slot];
            if (page.sources == null)
                return;
            foreach (Source source in page.sources)
            {
                m_Ranges[source.cluster] = default;
                m_DirtyRanges.Add(source.cluster, 1);
            }
            m_Allocator.Free(page.start, page.count);
            m_Slots[slot] = default;
        }

        public void Upload(CommandBuffer cmd)
        {
            Upload(cmd, m_BrickBuffer, m_Bricks, ref m_DirtyBricks);
            Upload(cmd, m_RangeBuffer, m_Ranges, ref m_DirtyRanges);
        }

        static void Upload<T>(CommandBuffer cmd, GpuBuffer buffer, NativeList<T> data, ref int2Range dirty) where T : unmanaged
        {
            if (buffer.EnsureCapacity(data.Length))
                dirty = new int2Range { max = data.Length };
            if (!dirty.IsEmpty)
                buffer.Upload(cmd, data.AsArray(), dirty.min, dirty.min, dirty.max - dirty.min);
            dirty = default;
        }

        public void Dispose()
        {
            m_Bricks.Dispose();
            m_Ranges.Dispose();
            m_BrickBuffer.Dispose();
            m_RangeBuffer.Dispose();
        }
    }
}
