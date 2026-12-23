using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class GlobalDistanceField : IDisposable
    {
        const int kLevels = 6;
        const int kPageSize = 8;
        const int kPagesPerAxis = 8;
        const int kResolution = kPagesPerAxis * kPageSize;
        const int kPagesPerLevel = kPagesPerAxis * kPagesPerAxis * kPagesPerAxis;
        const int kPageCount = kLevels * kPagesPerLevel;
        const int kVoxelsPerPage = kPageSize * kPageSize * kPageSize;

        static readonly int s_Clipmaps = Shader.PropertyToID("_SdfClipmaps");
        static readonly int s_ClipmapCount = Shader.PropertyToID("_SdfClipmapCount");
        static readonly int s_Pages = Shader.PropertyToID("_SdfPages");
        static readonly int s_Voxels = Shader.PropertyToID("_SdfVoxels");
        static readonly int s_VoxelsOut = Shader.PropertyToID("_SdfVoxelsOut");
        static readonly int s_Requests = Shader.PropertyToID("_SdfPageRequests");
        static readonly int s_Leaves = Shader.PropertyToID("_SdfPageLeaves");
        static readonly ProfilingSampler s_Compose = new ProfilingSampler("GRRP Global Illumination Compose Clipmaps");

        struct Page
        {
            public Vector3Int position;
            public int nextNode;
            public bool pending, hasVoxels;
        }

        struct Request
        {
            public Vector3 min;
            public uint page, first, count;
            public float cell;
            public uint hasPrevious;
        }

        readonly Page[] m_Cache = new Page[kPageCount];
        readonly uint[] m_Pages = new uint[kPageCount];
        readonly Vector4[] m_Clipmaps = new Vector4[kLevels];
        readonly Vector3Int[] m_Start = new Vector3Int[kLevels];
        readonly List<Request> m_Requests = new List<Request>();
        readonly List<uint> m_Leaves = new List<uint>();
        static readonly Vector3Int[] s_PageOrder = NearToFar();
        int m_PendingPages;
        GraphicsBuffer m_PageTable, m_Voxels, m_RequestBuffer, m_LeafBuffer;
        ComputeShader m_Shader;
        int kCompose = -1;
        bool m_Checked, m_Active, m_Valid;
        Vector3 m_Origin;
        float m_Radius;
        int m_TreeVersion = -1;

        internal bool HasPendingPages => m_Active && m_Valid && m_PendingPages > 0;

        public static float OuterPageSize(float radius) => 2f * radius / kPagesPerAxis;

        public void Disable()
        {
            m_Active = false;
            ReleaseRuntimeResources();
        }

        public void ReleaseRuntimeResources()
        {
            if ((m_Voxels != null && m_Voxels.count > 1) || (m_PageTable != null && m_PageTable.count > 1) ||
                m_RequestBuffer != null || m_LeafBuffer != null || m_Valid)
            {
                m_PageTable?.Dispose();
                m_PageTable = null;
                m_Voxels?.Dispose();
                m_Voxels = null;
                m_RequestBuffer?.Dispose();
                m_RequestBuffer = null;
                m_LeafBuffer?.Dispose();
                m_LeafBuffer = null;
                m_Valid = false;
                m_PendingPages = 0;
                Array.Clear(m_Cache, 0, kPageCount);
                Array.Clear(m_Pages, 0, kPageCount);
            }
        }

        static Vector3Int[] NearToFar()
        {
            var order = new Vector3Int[kPagesPerLevel];
            for (int i = 0; i < order.Length; i++)
                order[i] = new Vector3Int(i % kPagesPerAxis, i / kPagesPerAxis % kPagesPerAxis, i / (kPagesPerAxis * kPagesPerAxis));
            var center = Vector3.one * ((kPagesPerAxis - 1f) * 0.5f);
            Array.Sort(order, (a, b) => ((Vector3)a - center).sqrMagnitude.CompareTo(((Vector3)b - center).sqrMagnitude));
            return order;
        }

        void QueuePage(Vector3Int page, int slot, ref bool tableDirty)
        {
            if (!m_Cache[slot].pending)
                m_PendingPages++;
            m_Cache[slot] = new Page { position = page, pending = true };
            if (m_Pages[slot] != 0u)
            {
                m_Pages[slot] = 0u;
                tableDirty = true;
            }
        }

        void MarkStale(int level, Vector3Int start, float cell, IReadOnlyList<Bounds> regions, ref bool tableDirty)
        {
            float pageSize = cell * kPageSize;
            Vector3 padding = Vector3.one * (2f * cell);
            Vector3Int end = start + Vector3Int.one * (kPagesPerAxis - 1);
            foreach (Bounds region in regions)
            {
                Vector3Int lo = Vector3Int.Max(start, Vector3Int.FloorToInt((region.min - padding) / pageSize));
                Vector3Int hi = Vector3Int.Min(end, Vector3Int.FloorToInt((region.max + padding) / pageSize));
                for (int z = lo.z; z <= hi.z; z++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int x = lo.x; x <= hi.x; x++)
                        {
                            var page = new Vector3Int(x, y, z);
                            int slot = PageIndex(page, level);
                            if (m_Cache[slot].position == page)
                                QueuePage(page, slot, ref tableDirty);
                        }
            }
        }

        public void Prepare(CommandBuffer cmd, MeshDistanceField scene, Vector3 position, float radius, bool sceneChanged, GeometrySettings settings)
        {
            if (!m_Checked)
            {
                m_Checked = true;
                m_Shader = GRRPResources.GlobalDistanceField;
                if (m_Shader != null && m_Shader.HasKernel("ComposePages"))
                {
                    int kernel = m_Shader.FindKernel("ComposePages");
                    if (m_Shader.IsSupported(kernel))
                        kCompose = kernel;
                }
            }
            m_Active = kCompose >= 0 && scene.NodeCount > 0;
            if (!m_Active)
            {
                m_Valid = false;
                return;
            }

            if (m_PageTable == null || m_PageTable.count < kPageCount)
            {
                m_PageTable?.Dispose();
                m_Voxels?.Dispose();
                m_PageTable = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kPageCount, sizeof(uint));
                m_Voxels = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kPageCount * kVoxelsPerPage, sizeof(uint));
            }
            bool reset = !m_Valid || radius != m_Radius || scene.Origin != m_Origin;
            if (reset)
            {
                Array.Clear(m_Pages, 0, kPageCount);
                m_Origin = scene.Origin;
                m_Radius = radius;
                m_Valid = true;
            }
            position -= m_Origin;
            // Region updates preserve other published pages when surface IDs are stable.
            IReadOnlyList<Bounds> dirty = sceneChanged ? scene.DirtyRegions : null;
            bool everything = reset || (sceneChanged && dirty == null);
            if (scene.TreeVersion != m_TreeVersion && !everything && m_PendingPages > 0)
                for (int slot = 0; slot < kPageCount; slot++)
                    if (m_Cache[slot].pending && m_Cache[slot].nextNode > 0)
                    {
                        m_Cache[slot].nextNode = 0;
                        m_Cache[slot].hasVoxels = false;
                    }
            m_TreeVersion = scene.TreeVersion;
            m_Requests.Clear();
            m_Leaves.Clear();
            bool tableDirty = reset;
            for (int level = 0; level < kLevels; level++)
            {
                float cell = Cell(radius, level);
                float pageSize = cell * kPageSize;
                Vector3Int start = Vector3Int.FloorToInt(position / pageSize) - Vector3Int.one * (kPagesPerAxis / 2);
                if (everything || start != m_Start[level])
                {
                    m_Start[level] = start;
                    Vector3 min = (Vector3)start * pageSize;
                    m_Clipmaps[level] = new Vector4(min.x, min.y, min.z, cell);
                    foreach (Vector3Int offset in s_PageOrder)
                    {
                        Vector3Int page = start + offset;
                        int slot = PageIndex(page, level);
                        if (everything || m_Cache[slot].position != page)
                            QueuePage(page, slot, ref tableDirty);
                    }
                }
                if (!everything && dirty != null)
                    MarkStale(level, start, cell, dirty, ref tableDirty);
            }

            int pageVisits = settings.ClipmapPages;
            int nodeVisits = settings.ClipmapNodes;
            int leafLimit = settings.ClipmapCandidates;
            for (int level = 0; level < kLevels && m_PendingPages > 0 && pageVisits > 0 && nodeVisits > 0; level++)
            {
                float cell = Cell(radius, level);
                foreach (Vector3Int offset in s_PageOrder)
                {
                    int slot = PageIndex(m_Start[level] + offset, level);
                    if (!m_Cache[slot].pending)
                        continue;
                    Gather(scene, slot, cell, leafLimit, ref nodeVisits, ref tableDirty);
                    if (--pageVisits == 0 || nodeVisits == 0 || m_Leaves.Count >= leafLimit)
                        break;
                }
                if (m_Leaves.Count >= leafLimit)
                    break;
            }
            if (tableDirty)
                cmd.SetBufferData(m_PageTable, m_Pages);
            if (m_Requests.Count == 0)
                return;

            EnsureBuffer(ref m_RequestBuffer, m_Requests.Count, 32);
            EnsureBuffer(ref m_LeafBuffer, m_Leaves.Count, sizeof(uint));
            using (new ProfilingScope(cmd, s_Compose))
            {
                cmd.SetBufferData(m_RequestBuffer, m_Requests);
                cmd.SetBufferData(m_LeafBuffer, m_Leaves);
                scene.Bind(cmd, m_Shader, kCompose, 0f);
                cmd.SetComputeBufferParam(m_Shader, kCompose, s_Requests, m_RequestBuffer);
                cmd.SetComputeBufferParam(m_Shader, kCompose, s_Leaves, m_LeafBuffer);
                cmd.SetComputeBufferParam(m_Shader, kCompose, s_VoxelsOut, m_Voxels);
                cmd.DispatchCompute(m_Shader, kCompose, m_Requests.Count, 1, 1);
            }
        }

        static float Cell(float radius, int level) => 2f * radius / (kResolution * (1 << (kLevels - level - 1)));

        static Bounds PageBounds(Vector3Int page, float cell)
        {
            float pageSize = cell * kPageSize;
            return new Bounds(((Vector3)page + Vector3.one * 0.5f) * pageSize, Vector3.one * (pageSize + 4f * cell));
        }

        void Gather(MeshDistanceField scene, int slot, float cell, int leafLimit, ref int nodeVisits, ref bool tableDirty)
        {
            ref Page page = ref m_Cache[slot];
            int first = m_Leaves.Count;
            bool complete = scene.GatherPage(PageBounds(page.position, cell), m_Leaves,
                ref page.nextNode, ref nodeVisits, leafLimit);
            int count = m_Leaves.Count - first;
            if (count > 0)
            {
                m_Requests.Add(new Request
                {
                    min = (Vector3)page.position * (cell * kPageSize), page = (uint)slot, first = (uint)first,
                    count = (uint)count, cell = cell, hasPrevious = page.hasVoxels ? 1u : 0u
                });
                page.hasVoxels = true;
            }
            if (!complete)
                return;

            page.pending = false;
            m_PendingPages--;
            if (page.hasVoxels)
            {
                m_Pages[slot] = 1u;
                tableDirty = true;
            }
        }

        static int PageIndex(Vector3Int p, int level)
        {
            const int mask = kPagesPerAxis - 1;
            return level * kPagesPerLevel + ((p.z & mask) * kPagesPerAxis + (p.y & mask)) * kPagesPerAxis + (p.x & mask);
        }

        static void EnsureBuffer(ref GraphicsBuffer buffer, int count, int stride)
        {
            if (buffer != null && buffer.count >= count)
                return;
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(count), stride);
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureBuffer(ref m_PageTable, 1, sizeof(uint));
            EnsureBuffer(ref m_Voxels, 1, sizeof(uint));
            cmd.SetComputeIntParam(shader, s_ClipmapCount, m_Active ? kLevels : 0);
            cmd.SetComputeVectorArrayParam(shader, s_Clipmaps, m_Clipmaps);
            cmd.SetComputeBufferParam(shader, kernel, s_Pages, m_PageTable);
            cmd.SetComputeBufferParam(shader, kernel, s_Voxels, m_Voxels);
        }

        public void Dispose()
        {
            m_PageTable?.Dispose();
            m_PageTable = null;
            m_Voxels?.Dispose();
            m_Voxels = null;
            m_RequestBuffer?.Dispose();
            m_RequestBuffer = null;
            m_LeafBuffer?.Dispose();
            m_LeafBuffer = null;
        }
    }
}
