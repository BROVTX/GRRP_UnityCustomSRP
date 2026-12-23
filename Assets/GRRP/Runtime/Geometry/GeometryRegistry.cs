using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.IO.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed unsafe class GeometryRegistry : IDisposable
    {
        public enum State
        {
            ReadingHeader,
            ReadingMetadata,
            LoadingRoots,
            Ready,
            Failed
        }

        public sealed class Resource
        {
            public Mesh mesh;
            public string path;
            public int refCount;
            public State state;
            public string error;
            public GeometryFileHeader header;
            public int meshIndex = -1;
            public int nodeOffset;
            public int groupOffset;
            public int clusterOffset;
            public int voxelLevelOffset;
            public int pageTableOffset;
            public int bvhDepth;
            public PageEntry[] pages;
            public VoxelBrickCache.Source[][] voxelBrickSources;
            public uint[] dependencies;
            public int[] pageSlot;
            public byte[] pageState;
            public int[] dependents;
            public int residentRoots;
            public bool retired;
            public ReadHandle read;
            public NativeArray<byte> readBuffer;
            public NativeArray<ReadCommand> readCommand;
            public bool reading;
            public bool isDynamic;
            public int pageTableCount;

            public bool IsRenderable => state == State.Ready;
            public bool IsFailed => state == State.Failed;
            public int SubmeshCount => (int)header.submeshCount;
            public int VoxelLevelCount => (int)header.voxelLevelCount;
        }

        const int kPoolTailWords = 64;
        const byte kPageNone = 0;
        const byte kPageQueued = 1;
        const byte kPageLoading = 2;
        const byte kPageLoaded = 3;
        const byte kPageResident = 4;
        const int kMaxReads = 48;
        const int kFeedbackCapacity = 8192;

        struct PageRequest
        {
            public Resource resource;
            public int page;
            public float priority;
        }

        struct PageRead
        {
            public Resource resource;
            public int page;
            public int staging;
            public ReadHandle handle;
            public NativeArray<ReadCommand> command;
            public Task<VoxelBrickCache.EncodedPage> decode;
            public VoxelBrickCache.EncodedPage bricks;
        }

        struct Slot
        {
            public Resource resource;
            public int page;
            public int lastUsed;
            public bool pinned;
        }

        readonly Dictionary<Mesh, Resource> m_Resources = new Dictionary<Mesh, Resource>();
        readonly List<Resource> m_Loading = new List<Resource>();
        readonly Resource[] m_ByMeshIndex;
        readonly Stack<int> m_FreeMeshIndices = new Stack<int>();
        int m_MeshIndexHighWater;

        readonly GpuBuffer m_Meshes;
        readonly GpuBuffer m_Nodes;
        readonly GpuBuffer m_Groups;
        readonly GpuBuffer m_Clusters;
        readonly GpuBuffer m_VoxelLevels;
        readonly GpuBuffer m_PageTable;
        // The CPU reads the request queue prefix. The GPU-only deduplication bitset follows it.
        const int kFeedbackHeaderWords = 4;
        const int kFeedbackEntryWords = 4;
        const int kFeedbackQueueWords = kFeedbackHeaderWords + kFeedbackCapacity * kFeedbackEntryWords;
        const int kRequestBitCapacityWords = 1 << 16;
        readonly GpuBuffer m_Feedback;
        readonly GpuBuffer m_Usage;
        readonly int m_PagePoolWords;
        GraphicsBuffer m_PagePool;
        int m_PoolVersion;
        bool m_PagePoolAllocated;
        readonly VoxelBrickCache m_VoxelBrickCache;
        IntPtr m_PagePoolPointer;

        NativeList<GpuMeshData> m_MeshData;
        NativeList<GpuNode> m_NodeData;
        NativeList<GpuGroup> m_GroupData;
        NativeList<GpuCluster> m_ClusterData;
        NativeList<GpuVoxelLevel> m_VoxelLevelData;
        NativeList<uint> m_PageTableData;
        readonly RangeAllocator m_NodeRanges = new RangeAllocator();
        readonly RangeAllocator m_GroupRanges = new RangeAllocator();
        readonly RangeAllocator m_ClusterRanges = new RangeAllocator();
        readonly RangeAllocator m_VoxelRanges = new RangeAllocator();
        readonly RangeAllocator m_PageTableRanges = new RangeAllocator();

        int2Range m_DirtyMeshes, m_DirtyNodes, m_DirtyGroups, m_DirtyClusters, m_DirtyVoxels, m_DirtyPageTable;
        bool m_StaticPageTableDirty;

        readonly Slot[] m_Slots;
        readonly Stack<int> m_FreeSlots = new Stack<int>();
        readonly List<PageRequest> m_Requests = new List<PageRequest>();
        readonly List<PageRead> m_Reads = new List<PageRead>();
        readonly Queue<PageRead> m_Uploads = new Queue<PageRead>();
        readonly List<PageRead> m_Decodes = new List<PageRead>();
        readonly byte[][] m_DecodeScratch = new byte[kMaxReads][];
        readonly NativeArray<byte>[] m_Staging;
        readonly Stack<int> m_FreeStaging = new Stack<int>();
        NativeArray<uint> m_ZeroUsage;
        NativeArray<uint> m_ZeroCounter;
        readonly List<(int mesh, int page, float priority)> m_FeedbackScratch = new List<(int, int, float)>();
        int m_Frame;
        int m_MaxBvhDepth = 1;
        int m_ImpostorMeshes;
        int m_UploadBudget;
        bool m_ReadbackPending;

        public event Action<Resource> ResourceReady;
        public event Action<Resource> ResourceFailed;
        public event Action<Resource> PageResidencyChanged;
        const float kRetireSeconds = 30f;
        readonly List<(Resource resource, float expiry)> m_Retired = new List<(Resource, float)>();
        readonly HashSet<Resource> m_ResidencyChanges = new HashSet<Resource>();

        public GeometryRegistry(GeometrySettings settings)
        {
            m_ByMeshIndex = new Resource[65536];
            m_Meshes = new GpuBuffer("GRRP Meshes", GraphicsBuffer.Target.Structured, sizeof(GpuMeshData), 64);
            m_Nodes = new GpuBuffer("GRRP Nodes", GraphicsBuffer.Target.Structured, sizeof(GpuNode), 4096);
            m_Groups = new GpuBuffer("GRRP Groups", GraphicsBuffer.Target.Structured, sizeof(GpuGroup), 4096);
            m_Clusters = new GpuBuffer("GRRP Clusters", GraphicsBuffer.Target.Structured, sizeof(GpuCluster), 16384);
            m_VoxelLevels = new GpuBuffer("GRRP Voxel Levels", GraphicsBuffer.Target.Structured, sizeof(GpuVoxelLevel), 64);
            m_PageTable = new GpuBuffer("GRRP Page Table", GraphicsBuffer.Target.Structured, sizeof(uint), 4096);
            m_Feedback = new GpuBuffer("GRRP Streaming Feedback", GraphicsBuffer.Target.Structured, sizeof(uint), kFeedbackQueueWords + kRequestBitCapacityWords);

            int slotCount = Math.Max(64, settings.pagePoolMegabytes * 1024 * 1024 / GeometryFormat.PageSize);
            m_Slots = new Slot[slotCount];
            m_VoxelBrickCache = new VoxelBrickCache(slotCount);
            for (int i = slotCount - 1; i >= 0; i--)
            {
                m_Slots[i].page = -1;
                m_FreeSlots.Push(i);
            }
            m_PagePoolWords = slotCount * (GeometryFormat.PageSize / 4) + kPoolTailWords;
            m_PagePool = new GraphicsBuffer(GraphicsBuffer.Target.Raw, kPoolTailWords, 4) { name = "GRRP Page Pool (Dummy)" };
            m_Usage = new GpuBuffer("GRRP Page Usage", GraphicsBuffer.Target.Structured, sizeof(uint), (slotCount + 31) / 32);

            m_MeshData = new NativeList<GpuMeshData>(64, Allocator.Persistent);
            m_NodeData = new NativeList<GpuNode>(4096, Allocator.Persistent);
            m_GroupData = new NativeList<GpuGroup>(4096, Allocator.Persistent);
            m_ClusterData = new NativeList<GpuCluster>(16384, Allocator.Persistent);
            m_VoxelLevelData = new NativeList<GpuVoxelLevel>(64, Allocator.Persistent);
            m_PageTableData = new NativeList<uint>(4096, Allocator.Persistent);

            m_Staging = new NativeArray<byte>[kMaxReads];
            for (int i = 0; i < kMaxReads; i++)
            {
                m_Staging[i] = new NativeArray<byte>(GeometryFormat.PageSize, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_FreeStaging.Push(i);
            }
            m_ZeroUsage = new NativeArray<uint>((slotCount + 31) / 32, Allocator.Persistent);
            m_ZeroCounter = new NativeArray<uint>(4, Allocator.Persistent);
            m_UploadBudget = settings.streamingMegabytesPerFrame * 1024 * 1024;
        }

        public GraphicsBuffer Meshes => m_Meshes;
        public GraphicsBuffer Nodes => m_Nodes;
        public GraphicsBuffer Groups => m_Groups;
        public GraphicsBuffer Clusters => m_Clusters;
        public GraphicsBuffer VoxelLevels => m_VoxelLevels;
        public GraphicsBuffer PageTable => m_PageTable;
        public GraphicsBuffer PagePool => m_PagePool;
        public VoxelBrickCache VoxelBricks => m_VoxelBrickCache;
        public GraphicsBuffer Feedback => m_Feedback;
        public int FeedbackCapacity => kFeedbackCapacity;
        public int RequestBitsOffset => kFeedbackQueueWords;
        public int RequestWordCount => Math.Min((m_PageTable.Count + 31) / 32, kRequestBitCapacityWords);
        public GraphicsBuffer Usage => m_Usage;
        public int MaxBvhDepth => m_MaxBvhDepth;
        public bool HasImpostors => m_ImpostorMeshes != 0;
#if UNITY_EDITOR
        internal int TriangleCountOfCluster(uint clusterIndex) => (int)((m_ClusterData[(int)clusterIndex].counts >> 8) & 0xFFu);
#endif
        public int SlotCount => m_Slots.Length;
        public int ResidentSlots => m_Slots.Length - m_FreeSlots.Count;
        public bool Streaming => m_Loading.Count > 0 || PendingLoads > 0;
        public int PendingLoads => m_Requests.Count + m_Reads.Count + m_Decodes.Count + m_Uploads.Count;

        static int PageBytes(in PageEntry entry) => entry.reserved != 0 ? (int)entry.reserved : (int)entry.size;
        public int ResourceCount => m_Resources.Count;
        public int ContentVersion { get; private set; }
        public int Version => m_Meshes.Version + m_Nodes.Version + m_Groups.Version + m_Clusters.Version + m_VoxelLevels.Version + m_PageTable.Version + m_Usage.Version + m_PoolVersion;

        void EnsurePagePool()
        {
            if (m_PagePoolAllocated)
                return;
            m_PagePool?.Dispose();
            m_PagePool = new GraphicsBuffer(GraphicsBuffer.Target.Raw, m_PagePoolWords, 4) { name = "GRRP Page Pool" };
            m_PagePoolPointer = IntPtr.Zero;
            m_PagePoolAllocated = true;
            m_PoolVersion++;
        }

        public NativeBindingSource PagePoolBinding
        {
            get
            {
                if (m_PagePoolPointer == IntPtr.Zero)
                    m_PagePoolPointer = m_PagePool.GetNativeBufferPtr();
                return new NativeBindingSource { NativePointer = m_PagePoolPointer, count = (uint)m_PagePool.count, stride = 0 };
            }
        }

        public NativeBindingSource Binding(GraphicsBuffer buffer)
        {
            GpuBuffer owner = buffer == m_Meshes.Buffer ? m_Meshes : buffer == m_Clusters.Buffer ? m_Clusters : buffer == m_PageTable.Buffer ? m_PageTable : null;
            if (owner == null)
                return NativeBindingSource.Buffer(buffer);
            return new NativeBindingSource { NativePointer = owner.NativePointer, count = (uint)owner.Count, stride = (uint)owner.Stride };
        }

        public Resource Acquire(Mesh mesh, string path)
        {
            EnsurePagePool();
            if (m_Resources.TryGetValue(mesh, out Resource existing))
            {
                if (existing.path == path && existing.state != State.Failed)
                {
                    existing.refCount++;
                    return existing;
                }
                m_Resources.Remove(mesh);
            }

            var resource = new Resource { mesh = mesh, path = path, refCount = 1, state = State.ReadingHeader };
            m_Resources.Add(mesh, resource);
            if (!File.Exists(path))
            {
                Fail(resource, "Cooked geometry file is missing: " + path);
                return resource;
            }
            BeginRead(resource, 0, GeometryFormat.HeaderSize);
            m_Loading.Add(resource);
            return resource;
        }

        public void Release(Resource resource)
        {
            if (resource == null || --resource.refCount > 0)
                return;
            if (resource.state == State.Failed || m_Disposed)
            {
                Forget(resource);
                return;
            }
            if (resource.retired)
                return;
            resource.retired = true;
            m_Retired.Add((resource, Time.realtimeSinceStartup + kRetireSeconds));
        }

        void Forget(Resource resource)
        {
            if (m_Resources.TryGetValue(resource.mesh, out Resource current) && current == resource)
                m_Resources.Remove(resource.mesh);
            Destroy(resource);
        }

        void ExpireRetired(bool force)
        {
            float now = Time.realtimeSinceStartup;
            for (int i = m_Retired.Count - 1; i >= 0; i--)
            {
                var (resource, expiry) = m_Retired[i];
                if (resource.refCount > 0)
                {
                    resource.retired = false;
                    m_Retired.RemoveAt(i);
                    continue;
                }
                if (!force && now < expiry)
                    continue;
                resource.retired = false;
                m_Retired.RemoveAt(i);
                Forget(resource);
            }
        }

        bool DropOldestRetired()
        {
            int oldest = -1;
            for (int i = 0; i < m_Retired.Count; i++)
                if (m_Retired[i].resource.refCount <= 0 && (oldest < 0 || m_Retired[i].expiry < m_Retired[oldest].expiry))
                    oldest = i;
            if (oldest < 0)
                return false;
            Resource resource = m_Retired[oldest].resource;
            resource.retired = false;
            m_Retired.RemoveAt(oldest);
            Forget(resource);
            return true;
        }

        public Resource Find(Mesh mesh) => mesh != null && m_Resources.TryGetValue(mesh, out Resource r) ? r : null;

        void BeginRead(Resource resource, long offset, int size)
        {
            if (resource.readBuffer.IsCreated)
                resource.readBuffer.Dispose();
            resource.readBuffer = new NativeArray<byte>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            resource.readCommand = new NativeArray<ReadCommand>(1, Allocator.Persistent);
            var cmd = (ReadCommand*)resource.readCommand.GetUnsafePtr();
            cmd->Offset = offset;
            cmd->Size = size;
            cmd->Buffer = resource.readBuffer.GetUnsafePtr();
            resource.read = AsyncReadManager.Read(resource.path, cmd, 1);
            resource.reading = true;
        }

        bool PollRead(Resource resource, out bool failed)
        {
            failed = false;
            if (!resource.reading)
                return true;
            ReadStatus status = resource.read.Status;
            if (status == ReadStatus.InProgress)
                return false;
            resource.read.Dispose();
            resource.readCommand.Dispose();
            resource.reading = false;
            failed = status != ReadStatus.Complete;
            return true;
        }

        void Fail(Resource resource, string error)
        {
            resource.state = State.Failed;
            resource.error = error;
            ResourceFailed?.Invoke(resource);
            if (resource.readBuffer.IsCreated)
                resource.readBuffer.Dispose();
            Debug.LogWarning("GRRP: " + error);
        }

        public void Update(CommandBuffer cmd, int frame)
        {
            m_Frame = frame;
            for (int i = m_Loading.Count - 1; i >= 0; i--)
            {
                Resource resource = m_Loading[i];
                if (UpdateLoading(resource))
                    m_Loading.RemoveAt(i);
            }

            ExpireRetired(false);
            ScheduleReads();
            CompleteReads();
            CompleteDecodes();
            UploadPages(cmd);
            UploadDirty(cmd);
        }

        bool UpdateLoading(Resource resource)
        {
            if (resource.state == State.Failed || resource.refCount <= 0)
                return true;
            if (!PollRead(resource, out bool failed))
                return false;
            if (failed)
            {
                Fail(resource, "Failed to read " + resource.path);
                return true;
            }

            if (resource.state == State.ReadingHeader)
            {
                GeometryFileHeader header = UnsafeUtility.ReadArrayElement<GeometryFileHeader>(resource.readBuffer.GetUnsafeReadOnlyPtr(), 0);
                if (header.magic != GeometryFormat.Magic || header.version != GeometryFormat.FileVersion || header.layoutVersion != GeometryFormat.LayoutVersion)
                {
                    Fail(resource, "Incompatible cooked geometry " + resource.path + "; rebake it");
                    return true;
                }
                resource.header = header;
                resource.state = State.ReadingMetadata;
                BeginRead(resource, 0, (int)header.dataOffset);
                return false;
            }

            if (resource.state == State.ReadingMetadata)
            {
                if (!Register(resource))
                    return true;
                resource.readBuffer.Dispose();
                resource.state = State.LoadingRoots;
                for (int page = 0; page < resource.header.rootPageCount; page++)
                    Request(resource, page, float.MaxValue);
                return false;
            }

            if (resource.state == State.LoadingRoots)
            {
                if (resource.residentRoots == 0 && resource.header.rootPageCount > 0)
                    return false;
                resource.state = State.Ready;
                ResourceReady?.Invoke(resource);
                return true;
            }
            return true;
        }

        T[] ReadArray<T>(Resource resource, ulong offset, uint count) where T : unmanaged
        {
            var result = new T[count];
            if (count == 0)
                return result;
            fixed (T* dst = result)
                UnsafeUtility.MemCpy(dst, (byte*)resource.readBuffer.GetUnsafeReadOnlyPtr() + offset, count * sizeof(T));
            return result;
        }

        void CopyInto<T>(Resource resource, ulong offset, uint count, ref NativeList<T> list, int start) where T : unmanaged
        {
            if (list.Length < start + (int)count)
                list.Resize(start + (int)count, NativeArrayOptions.ClearMemory);
            if (count == 0)
                return;
            UnsafeUtility.MemCpy((T*)list.GetUnsafePtr() + start, (byte*)resource.readBuffer.GetUnsafeReadOnlyPtr() + offset, count * sizeof(T));
        }

        bool Register(Resource resource)
        {
            ref GeometryFileHeader h = ref resource.header;
            ulong end = h.dataOffset;
            if (h.nodesOffset + h.nodeCount * 32ul > end || h.clustersOffset + h.clusterCount * 32ul > end || h.pagesOffset + h.pageCount * 24ul > end ||
                h.impostorClusterPlusOne > h.clusterCount)
            {
                Fail(resource, "Corrupted cooked geometry " + resource.path);
                return false;
            }

            int meshIndex = m_FreeMeshIndices.Count > 0 ? m_FreeMeshIndices.Pop() : m_MeshIndexHighWater++;
            if (meshIndex >= m_ByMeshIndex.Length)
            {
                Fail(resource, "Too many cluster meshes are resident");
                return false;
            }

            resource.meshIndex = meshIndex;
            resource.nodeOffset = m_NodeRanges.Allocate((int)h.nodeCount);
            resource.groupOffset = m_GroupRanges.Allocate((int)h.groupCount);
            resource.clusterOffset = m_ClusterRanges.Allocate((int)h.clusterCount);
            resource.voxelLevelOffset = m_VoxelRanges.Allocate((int)h.voxelLevelCount);
            resource.pageTableOffset = m_PageTableRanges.Allocate((int)h.pageCount);

            CopyInto(resource, h.nodesOffset, h.nodeCount, ref m_NodeData, resource.nodeOffset);
            CopyInto(resource, h.groupsOffset, h.groupCount, ref m_GroupData, resource.groupOffset);
            CopyInto(resource, h.clustersOffset, h.clusterCount, ref m_ClusterData, resource.clusterOffset);
            CopyInto(resource, h.voxelLevelsOffset, h.voxelLevelCount, ref m_VoxelLevelData, resource.voxelLevelOffset);
            resource.pages = ReadArray<PageEntry>(resource, h.pagesOffset, h.pageCount);
            if (h.voxelLevelCount != 0u)
                resource.voxelBrickSources = VoxelBrickCache.Index(m_ClusterData, resource.clusterOffset,
                    (int)h.clusterCount, resource.pages.Length);
            resource.dependencies = ReadArray<uint>(resource, h.dependenciesOffset, h.dependencyCount);

            if (m_PageTableData.Length < resource.pageTableOffset + (int)h.pageCount)
                m_PageTableData.Resize(resource.pageTableOffset + (int)h.pageCount, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < h.pageCount; i++)
                m_PageTableData[resource.pageTableOffset + i] = GeometryFormat.Invalid;

            resource.pageSlot = new int[h.pageCount];
            resource.pageState = new byte[h.pageCount];
            resource.dependents = new int[h.pageCount];
            for (int i = 0; i < h.pageCount; i++)
                resource.pageSlot[i] = -1;

            resource.bvhDepth = ComputeBvhDepth(resource);
            m_MaxBvhDepth = Math.Max(m_MaxBvhDepth, resource.bvhDepth);

            if (m_MeshData.Length <= meshIndex)
                m_MeshData.Resize(meshIndex + 1, NativeArrayOptions.ClearMemory);
            m_MeshData[meshIndex] = new GpuMeshData
            {
                center = h.center,
                radius = h.radius,
                aabbMin = h.aabbMin,
                aabbMax = h.aabbMax,
                nodeOffset = (uint)resource.nodeOffset,
                groupOffset = (uint)resource.groupOffset,
                clusterOffset = (uint)resource.clusterOffset,
                pageTableOffset = (uint)resource.pageTableOffset,
                rootCount = h.rootCount,
                pageCount = h.pageCount,
                voxelLevelOffset = (uint)resource.voxelLevelOffset,
                voxelLevelCount = h.voxelLevelCount,
                rootPageCount = h.rootPageCount,
                impostorClusterPlusOne = h.impostorClusterPlusOne
            };
            if (h.impostorClusterPlusOne != 0)
                m_ImpostorMeshes++;
            m_ByMeshIndex[meshIndex] = resource;

            m_DirtyMeshes.Add(meshIndex, 1);
            m_DirtyNodes.Add(resource.nodeOffset, (int)h.nodeCount);
            m_DirtyGroups.Add(resource.groupOffset, (int)h.groupCount);
            m_DirtyClusters.Add(resource.clusterOffset, (int)h.clusterCount);
            m_DirtyVoxels.Add(resource.voxelLevelOffset, (int)h.voxelLevelCount);
            m_DirtyPageTable.Add(resource.pageTableOffset, (int)h.pageCount);
            m_StaticPageTableDirty = true;
            return true;
        }

        int ComputeBvhDepth(Resource resource)
        {
            int depth = 0;
            var stack = new Stack<(int node, int depth)>();
            for (int i = 0; i < resource.header.rootCount; i++)
                stack.Push((i, 1));
            int guard = 0;
            while (stack.Count > 0 && guard++ < 1 << 22)
            {
                var (node, d) = stack.Pop();
                depth = Math.Max(depth, d);
                GpuNode n = m_NodeData[resource.nodeOffset + node];
                if (n.group >= 0)
                    continue;
                for (uint c = 0; c < n.childCount; c++)
                {
                    uint child = n.childOffset + c;
                    if (child < resource.header.nodeCount)
                        stack.Push(((int)child, d + 1));
                }
            }
            return Math.Max(1, depth);
        }

        void Destroy(Resource resource)
        {
            if (resource.reading)
            {
                resource.read.Cancel();
                resource.read.JobHandle.Complete();
                resource.read.Dispose();
                resource.readCommand.Dispose();
                resource.reading = false;
            }
            if (resource.readBuffer.IsCreated)
                resource.readBuffer.Dispose();
            m_Loading.Remove(resource);
            m_Requests.RemoveAll(r => r.resource == resource);

            if (resource.pageSlot != null)
            {
                for (int page = 0; page < resource.pageSlot.Length; page++)
                {
                    int slot = resource.pageSlot[page];
                    if (slot >= 0)
                    {
                        m_VoxelBrickCache.FreePage(slot);
                        m_Slots[slot] = new Slot { page = -1 };
                        m_FreeSlots.Push(slot);
                    }
                }
            }

            if (resource.meshIndex >= 0)
            {
                ref GeometryFileHeader h = ref resource.header;
                m_NodeRanges.Free(resource.nodeOffset, (int)h.nodeCount);
                m_GroupRanges.Free(resource.groupOffset, (int)h.groupCount);
                m_ClusterRanges.Free(resource.clusterOffset, (int)h.clusterCount);
                m_VoxelRanges.Free(resource.voxelLevelOffset, (int)h.voxelLevelCount);
                int ptCount = resource.pageTableCount > 0 ? resource.pageTableCount : (int)h.pageCount;
                for (int i = 0; i < ptCount; i++)
                    m_PageTableData[resource.pageTableOffset + i] = GeometryFormat.Invalid;
                m_DirtyPageTable.Add(resource.pageTableOffset, ptCount);
                if (!resource.isDynamic)
                    m_StaticPageTableDirty = true;
                m_PageTableRanges.Free(resource.pageTableOffset, ptCount);
                if (m_MeshData[resource.meshIndex].impostorClusterPlusOne != 0)
                    m_ImpostorMeshes--;
                m_MeshData[resource.meshIndex] = default;
                m_DirtyMeshes.Add(resource.meshIndex, 1);
                m_ByMeshIndex[resource.meshIndex] = null;
                m_FreeMeshIndices.Push(resource.meshIndex);
                resource.meshIndex = -1;
            }
            resource.state = State.Failed;
            resource.refCount = 0;
        }

        void Request(Resource resource, int page, float priority)
        {
            if (page < 0 || page >= resource.pageState.Length || resource.pageState[page] != kPageNone)
                return;
            resource.pageState[page] = kPageQueued;
            PageEntry entry = resource.pages[page];
            for (uint d = 0; d < entry.dependencyCount; d++)
            {
                uint dependency = resource.dependencies[entry.dependencyStart + d];
                if (dependency < resource.pageState.Length && resource.pageState[dependency] == kPageNone)
                    Request(resource, (int)dependency, priority);
            }
            m_Requests.Add(new PageRequest { resource = resource, page = page, priority = priority });
        }

        void ScheduleReads()
        {
            if (m_Requests.Count == 0)
                return;
            m_Requests.Sort((a, b) => b.priority.CompareTo(a.priority));
            int kept = 0;
            for (int i = 0; i < m_Requests.Count; i++)
            {
                PageRequest request = m_Requests[i];
                if (request.resource.meshIndex < 0 || request.resource.state == State.Failed)
                    continue;
                if (m_FreeStaging.Count == 0 || !DependenciesInFlight(request.resource, request.page))
                {
                    m_Requests[kept++] = request;
                    continue;
                }
                PageEntry entry = request.resource.pages[request.page];
                if (entry.size == 0 || entry.size > GeometryFormat.PageSize)
                {
                    request.resource.pageState[request.page] = kPageNone;
                    continue;
                }
                int staging = m_FreeStaging.Pop();
                var command = new NativeArray<ReadCommand>(1, Allocator.Persistent);
                var cmd = (ReadCommand*)command.GetUnsafePtr();
                cmd->Offset = (long)entry.offset;
                cmd->Size = entry.size;
                cmd->Buffer = m_Staging[staging].GetUnsafePtr();
                request.resource.pageState[request.page] = kPageLoading;
                m_Reads.Add(new PageRead
                {
                    resource = request.resource,
                    page = request.page,
                    staging = staging,
                    handle = AsyncReadManager.Read(request.resource.path, cmd, 1),
                    command = command
                });
            }
            m_Requests.RemoveRange(kept, m_Requests.Count - kept);
        }

        bool DependenciesInFlight(Resource resource, int page)
        {
            PageEntry entry = resource.pages[page];
            bool ready = true;
            for (uint d = 0; d < entry.dependencyCount; d++)
            {
                uint dependency = resource.dependencies[entry.dependencyStart + d];
                if (dependency >= resource.pageState.Length)
                    continue;
                byte state = resource.pageState[dependency];
                if (state == kPageNone)
                    Request(resource, (int)dependency, float.MaxValue);
                if (state < kPageLoading)
                    ready = false;
            }
            return ready;
        }

        void CompleteReads()
        {
            for (int i = m_Reads.Count - 1; i >= 0; i--)
            {
                PageRead read = m_Reads[i];
                ReadStatus status = read.handle.Status;
                if (status == ReadStatus.InProgress)
                    continue;
                read.handle.Dispose();
                read.command.Dispose();
                m_Reads.RemoveAt(i);
                if (status != ReadStatus.Complete || read.resource.meshIndex < 0)
                {
                    if (read.resource.pageState != null && read.resource.meshIndex >= 0)
                        read.resource.pageState[read.page] = kPageNone;
                    m_FreeStaging.Push(read.staging);
                    continue;
                }
                PageEntry entry = read.resource.pages[read.page];
                var brickSources = read.resource.voxelBrickSources?[read.page];
                if (entry.reserved != 0u || brickSources != null)
                {
                    read.decode = Decode(read.staging, (int)entry.size, (int)entry.reserved, brickSources);
                    m_Decodes.Add(read);
                    continue;
                }
                read.resource.pageState[read.page] = kPageLoaded;
                m_Uploads.Enqueue(read);
            }
        }

        Task<VoxelBrickCache.EncodedPage> Decode(int staging, int packedSize, int rawSize, VoxelBrickCache.Source[] brickSources)
        {
            byte[] scratch = rawSize == 0 ? null : (m_DecodeScratch[staging] ??= new byte[GeometryFormat.PageSize]);
            var buffer = (IntPtr)m_Staging[staging].GetUnsafePtr();
            return Task.Run(() =>
            {
                if (scratch != null)
                {
                    using (var source = new UnmanagedMemoryStream((byte*)buffer, packedSize))
                    using (var inflate = new DeflateStream(source, CompressionMode.Decompress))
                    {
                        int total = 0;
                        while (total < rawSize)
                        {
                            int count = inflate.Read(scratch, total, rawSize - total);
                            if (count <= 0)
                                throw new InvalidDataException("truncated geometry page");
                            total += count;
                        }
                    }
                    Marshal.Copy(scratch, 0, buffer, rawSize);
                }

                return VoxelBrickCache.Encode(brickSources, buffer, rawSize == 0 ? packedSize : rawSize);
            });
        }

        void CompleteDecodes()
        {
            for (int i = m_Decodes.Count - 1; i >= 0; i--)
            {
                PageRead read = m_Decodes[i];
                if (!read.decode.IsCompleted)
                    continue;
                m_Decodes.RemoveAt(i);
                bool ok = read.decode.Status == TaskStatus.RanToCompletion && read.resource.meshIndex >= 0;
                if (read.decode.IsFaulted)
                    Debug.LogWarning($"GRRP: cannot decode geometry page {read.page} of {read.resource.path}: {read.decode.Exception?.GetBaseException().Message}");
                if (!ok)
                {
                    if (read.resource.pageState != null && read.resource.meshIndex >= 0)
                        read.resource.pageState[read.page] = kPageNone;
                    m_FreeStaging.Push(read.staging);
                    continue;
                }
                read.bricks = read.decode.Result;
                read.decode = null;
                read.resource.pageState[read.page] = kPageLoaded;
                m_Uploads.Enqueue(read);
            }
        }

        bool DependenciesResident(Resource resource, int page)
        {
            PageEntry entry = resource.pages[page];
            for (uint d = 0; d < entry.dependencyCount; d++)
            {
                uint dependency = resource.dependencies[entry.dependencyStart + d];
                if (dependency < resource.pageState.Length && resource.pageState[dependency] != kPageResident)
                    return false;
            }
            return true;
        }

        int AllocateSlot()
        {
            if (m_FreeSlots.Count > 0)
                return m_FreeSlots.Pop();
            int best = -1;
            int oldest = int.MaxValue;
            for (int i = 0; i < m_Slots.Length; i++)
            {
                ref Slot slot = ref m_Slots[i];
                if (slot.pinned || slot.resource == null || slot.lastUsed >= m_Frame - 2 || slot.lastUsed >= oldest)
                    continue;
                if (slot.resource.dependents[slot.page] > 0)
                    continue;
                best = i;
                oldest = slot.lastUsed;
            }
            if (best < 0)
                return -1;
            Evict(best);
            return m_FreeSlots.Pop();
        }

        public void EvictAll()
        {
            bool evicted = true;
            while (evicted)
            {
                evicted = false;
                for (int i = 0; i < m_Slots.Length; i++)
                {
                    ref Slot slot = ref m_Slots[i];
                    if (slot.pinned || slot.resource == null || slot.resource.dependents[slot.page] > 0)
                        continue;
                    Evict(i);
                    evicted = true;
                }
            }
        }

        void Evict(int slotIndex)
        {
            ref Slot slot = ref m_Slots[slotIndex];
            Resource resource = slot.resource;
            int page = slot.page;
            resource.pageSlot[page] = -1;
            resource.pageState[page] = kPageNone;
            m_ResidencyChanges.Add(resource);
            m_PageTableData[resource.pageTableOffset + page] = GeometryFormat.Invalid;
            m_DirtyPageTable.Add(resource.pageTableOffset + page, 1);
            m_StaticPageTableDirty = true;
            PageEntry entry = resource.pages[page];
            for (uint d = 0; d < entry.dependencyCount; d++)
            {
                uint dependency = resource.dependencies[entry.dependencyStart + d];
                if (dependency < resource.dependents.Length)
                    resource.dependents[dependency]--;
            }
            m_VoxelBrickCache.FreePage(slotIndex);
            slot = new Slot { page = -1 };
            m_FreeSlots.Push(slotIndex);
        }

        void UploadPages(CommandBuffer cmd)
        {
            int budget = m_UploadBudget;
            int deferred = 0;
            int pending = m_Uploads.Count;
            while (pending-- > 0 && budget > 0)
            {
                PageRead read = m_Uploads.Dequeue();
                Resource resource = read.resource;
                if (resource.meshIndex < 0)
                {
                    m_FreeStaging.Push(read.staging);
                    continue;
                }
                if (!DependenciesResident(resource, read.page))
                {
                    m_Uploads.Enqueue(read);
                    deferred++;
                    continue;
                }
                int slot = AllocateSlot();
                while (slot < 0 && DropOldestRetired())
                    slot = AllocateSlot();
                if (slot < 0)
                {
                    m_Uploads.Enqueue(read);
                    break;
                }

                EnsurePagePool();
                PageEntry entry = resource.pages[read.page];
                int words = (PageBytes(entry) + 3) / 4;
                cmd.SetBufferData(m_PagePool, m_Staging[read.staging].Reinterpret<uint>(1), 0, slot * (GeometryFormat.PageSize / 4), words);
                m_VoxelBrickCache.SetPage(slot, read.bricks);
                m_FreeStaging.Push(read.staging);
                budget -= PageBytes(entry) + (read.bricks?.UploadBytes ?? 0);

                bool root = read.page < resource.header.rootPageCount;
                m_Slots[slot] = new Slot { resource = resource, page = read.page, lastUsed = m_Frame, pinned = root };
                resource.pageSlot[read.page] = slot;
                resource.pageState[read.page] = kPageResident;
                m_PageTableData[resource.pageTableOffset + read.page] = (uint)slot;
                m_DirtyPageTable.Add(resource.pageTableOffset + read.page, 1);
                m_StaticPageTableDirty = true;
                for (uint d = 0; d < entry.dependencyCount; d++)
                {
                    uint dependency = resource.dependencies[entry.dependencyStart + d];
                    if (dependency < resource.dependents.Length)
                        resource.dependents[dependency]++;
                }
                if (root)
                    resource.residentRoots++;
                else
                    m_ResidencyChanges.Add(resource);
            }

            if (m_ResidencyChanges.Count > 0)
            {
                foreach (var resource in m_ResidencyChanges)
                    PageResidencyChanged?.Invoke(resource);
                m_ResidencyChanges.Clear();
            }
        }

        public Resource CreateDynamicResource(Mesh mesh, in GpuMeshData initialMesh, GpuNode[] nodes, GpuGroup[] groups,
            GpuCluster[] clusters, uint[][] pageWords, CommandBuffer cmd)
        {
            int pageCount = pageWords.Length;
            int totalSlots = pageCount * 2;
            int meshIndex = m_FreeMeshIndices.Count > 0 ? m_FreeMeshIndices.Pop() : m_MeshIndexHighWater++;
            if (meshIndex >= m_ByMeshIndex.Length)
                return null;

            int[] slots = new int[totalSlots];
            for (int i = 0; i < totalSlots; i++)
            {
                int slot = AllocateSlot();
                while (slot < 0 && DropOldestRetired())
                    slot = AllocateSlot();
                if (slot < 0)
                {
                    for (int j = 0; j < i; j++)
                    {
                        m_Slots[slots[j]] = new Slot { page = -1 };
                        m_FreeSlots.Push(slots[j]);
                    }
                    m_FreeMeshIndices.Push(meshIndex);
                    return null;
                }
                slots[i] = slot;
            }

            var resource = new Resource
            {
                mesh = mesh,
                state = State.Ready,
                isDynamic = true,
                meshIndex = meshIndex,
                nodeOffset = m_NodeRanges.Allocate(nodes.Length),
                groupOffset = m_GroupRanges.Allocate(groups.Length),
                clusterOffset = m_ClusterRanges.Allocate(clusters.Length),
                voxelLevelOffset = 0,
                pageTableOffset = m_PageTableRanges.Allocate(totalSlots),
                pageTableCount = totalSlots,
                bvhDepth = 1,
                pageSlot = slots,
                pageState = new byte[totalSlots],
                dependents = new int[totalSlots],
                header = new GeometryFileHeader
                {
                    center = initialMesh.center,
                    radius = initialMesh.radius,
                    aabbMin = initialMesh.aabbMin,
                    aabbMax = initialMesh.aabbMax,
                    nodeCount = (uint)nodes.Length,
                    groupCount = (uint)groups.Length,
                    clusterCount = (uint)clusters.Length,
                    pageCount = (uint)pageCount,
                    rootCount = (uint)nodes.Length,
                    rootPageCount = (uint)pageCount,
                    submeshCount = (uint)mesh.subMeshCount
                }
            };

            if (m_NodeData.Length < resource.nodeOffset + nodes.Length)
                m_NodeData.Resize(resource.nodeOffset + nodes.Length, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < nodes.Length; i++)
                m_NodeData[resource.nodeOffset + i] = nodes[i];

            if (m_GroupData.Length < resource.groupOffset + groups.Length)
                m_GroupData.Resize(resource.groupOffset + groups.Length, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < groups.Length; i++)
                m_GroupData[resource.groupOffset + i] = groups[i];

            if (m_ClusterData.Length < resource.clusterOffset + clusters.Length)
                m_ClusterData.Resize(resource.clusterOffset + clusters.Length, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < clusters.Length; i++)
                m_ClusterData[resource.clusterOffset + i] = clusters[i];

            if (m_PageTableData.Length < resource.pageTableOffset + totalSlots)
                m_PageTableData.Resize(resource.pageTableOffset + totalSlots, NativeArrayOptions.ClearMemory);

            EnsurePagePool();
            int pageWordStride = GeometryFormat.PageSize / 4;
            for (int p = 0; p < pageCount; p++)
            {
                int curSlot = slots[p];
                int prevSlot = slots[pageCount + p];
                m_Slots[curSlot] = new Slot { resource = resource, page = p, lastUsed = m_Frame, pinned = true };
                m_Slots[prevSlot] = new Slot { resource = resource, page = pageCount + p, lastUsed = m_Frame, pinned = true };
                resource.pageState[p] = kPageResident;
                resource.pageState[pageCount + p] = kPageResident;
                m_PageTableData[resource.pageTableOffset + p] = (uint)curSlot;
                m_PageTableData[resource.pageTableOffset + pageCount + p] = (uint)prevSlot;
                cmd.SetBufferData(m_PagePool, pageWords[p], 0, curSlot * pageWordStride, pageWords[p].Length);
                cmd.SetBufferData(m_PagePool, pageWords[p], 0, prevSlot * pageWordStride, pageWords[p].Length);
            }

            if (m_MeshData.Length <= meshIndex)
                m_MeshData.Resize(meshIndex + 1, NativeArrayOptions.ClearMemory);
            GpuMeshData meshData = initialMesh;
            meshData.nodeOffset = (uint)resource.nodeOffset;
            meshData.groupOffset = (uint)resource.groupOffset;
            meshData.clusterOffset = (uint)resource.clusterOffset;
            meshData.pageTableOffset = (uint)resource.pageTableOffset;
            meshData.rootCount = (uint)nodes.Length;
            meshData.pageCount = (uint)pageCount;
            meshData.rootPageCount = (uint)pageCount;
            m_MeshData[meshIndex] = meshData;
            m_ByMeshIndex[meshIndex] = resource;

            m_DirtyMeshes.Add(meshIndex, 1);
            m_DirtyNodes.Add(resource.nodeOffset, nodes.Length);
            m_DirtyGroups.Add(resource.groupOffset, groups.Length);
            m_DirtyClusters.Add(resource.clusterOffset, clusters.Length);
            m_DirtyPageTable.Add(resource.pageTableOffset, totalSlots);
            return resource;
        }

        public void SwapDynamicPages(Resource resource)
        {
            if (resource == null || !resource.isDynamic || resource.meshIndex < 0)
                return;
            int pageCount = (int)resource.header.pageCount;
            for (int p = 0; p < pageCount; p++)
            {
                int cur = resource.pageSlot[p];
                int prev = resource.pageSlot[pageCount + p];
                resource.pageSlot[p] = prev;
                resource.pageSlot[pageCount + p] = cur;
                m_PageTableData[resource.pageTableOffset + p] = (uint)prev;
                m_PageTableData[resource.pageTableOffset + pageCount + p] = (uint)cur;
            }
            m_DirtyPageTable.Add(resource.pageTableOffset, pageCount * 2);
        }

        public void UpdateDynamicBounds(Resource resource, Vector3 center, float radius)
        {
            if (resource == null || !resource.isDynamic || resource.meshIndex < 0)
                return;
            GpuMeshData md = m_MeshData[resource.meshIndex];
            md.center = center;
            md.radius = radius;
            m_MeshData[resource.meshIndex] = md;
            m_DirtyMeshes.Add(resource.meshIndex, 1);

            int nodeCount = (int)resource.header.nodeCount;
            for (int i = 0; i < nodeCount; i++)
            {
                GpuNode n = m_NodeData[resource.nodeOffset + i];
                n.center = center;
                n.radius = radius;
                m_NodeData[resource.nodeOffset + i] = n;
            }
            m_DirtyNodes.Add(resource.nodeOffset, nodeCount);
        }

        public void ReleaseDynamicResource(Resource resource)
        {
            if (resource == null)
                return;
            Destroy(resource);
        }

        void UploadDirty(CommandBuffer cmd)
        {
            if (m_StaticPageTableDirty)
            {
                ContentVersion++;
                m_StaticPageTableDirty = false;
            }
            Upload(cmd, m_Meshes, m_MeshData, ref m_DirtyMeshes, m_MeshIndexHighWater);
            Upload(cmd, m_Nodes, m_NodeData, ref m_DirtyNodes, m_NodeRanges.Capacity);
            Upload(cmd, m_Groups, m_GroupData, ref m_DirtyGroups, m_GroupRanges.Capacity);
            Upload(cmd, m_Clusters, m_ClusterData, ref m_DirtyClusters, m_ClusterRanges.Capacity);
            Upload(cmd, m_VoxelLevels, m_VoxelLevelData, ref m_DirtyVoxels, m_VoxelRanges.Capacity);
            Upload(cmd, m_PageTable, m_PageTableData, ref m_DirtyPageTable, m_PageTableRanges.Capacity);
            m_VoxelBrickCache.Upload(cmd);
        }

        static void Upload<T>(CommandBuffer cmd, GpuBuffer buffer, NativeList<T> data, ref int2Range dirty, int capacity) where T : unmanaged
        {
            int required = Math.Max(capacity, data.Length);
            if (buffer.EnsureCapacity(required))
                dirty = new int2Range { min = 0, max = data.Length };
            if (dirty.IsEmpty)
                return;
            int start = Math.Max(0, dirty.min);
            int end = Math.Min(data.Length, dirty.max);
            if (end > start)
                cmd.SetBufferData(buffer.Buffer, data.AsArray(), start, start, end - start);
            dirty = default;
        }

        public void BeginFrame(CommandBuffer cmd)
        {
            cmd.SetBufferData(m_Feedback.Buffer, m_ZeroCounter, 0, 0, 4);
            cmd.SetBufferData(m_Usage.Buffer, m_ZeroUsage, 0, 0, m_ZeroUsage.Length);
        }

        public void EndFrame(CommandBuffer cmd)
        {
            if (m_ReadbackPending)
                return;
            m_ReadbackPending = true;
            int frame = m_Frame;
            cmd.RequestAsyncReadback(m_Feedback.Buffer, kFeedbackQueueWords * sizeof(uint), 0, request => OnFeedback(request, frame));
            cmd.RequestAsyncReadback(m_Usage.Buffer, request => OnUsage(request, frame));
        }

        void OnFeedback(AsyncGPUReadbackRequest request, int frame)
        {
            m_ReadbackPending = false;
            if (request.hasError || m_Disposed)
                return;
            NativeArray<uint> data = request.GetData<uint>();
            int count = (int)Math.Min(data[0], (uint)kFeedbackCapacity);
            m_FeedbackScratch.Clear();
            for (int i = 0; i < count; i++)
            {
                int baseIndex = kFeedbackHeaderWords + i * kFeedbackEntryWords;
                m_FeedbackScratch.Add(((int)data[baseIndex], (int)data[baseIndex + 1], math_asfloat(data[baseIndex + 2])));
            }
            foreach (var (mesh, page, priority) in m_FeedbackScratch)
            {
                if (mesh < 0 || mesh >= m_ByMeshIndex.Length)
                    continue;
                Resource resource = m_ByMeshIndex[mesh];
                if (resource == null || resource.state != State.Ready && resource.state != State.LoadingRoots)
                    continue;
                Request(resource, page, priority);
            }
        }

        void OnUsage(AsyncGPUReadbackRequest request, int frame)
        {
            if (request.hasError || m_Disposed)
                return;
            NativeArray<uint> data = request.GetData<uint>();
            for (int word = 0; word < data.Length; word++)
            {
                uint bits = data[word];
                while (bits != 0)
                {
                    int bit = tzcnt(bits);
                    bits &= bits - 1;
                    int slot = word * 32 + bit;
                    if (slot < m_Slots.Length)
                        m_Slots[slot].lastUsed = frame;
                }
            }
        }

        static float math_asfloat(uint value) => *(float*)&value;

        static int tzcnt(uint value)
        {
            int count = 0;
            while ((value & 1u) == 0 && count < 32)
            {
                value >>= 1;
                count++;
            }
            return count;
        }

        bool m_Disposed;

        public void Dispose()
        {
            m_Disposed = true;
            foreach (var resource in new List<Resource>(m_Resources.Values))
                Destroy(resource);
            m_Resources.Clear();
            foreach (var read in m_Reads)
            {
                read.handle.Cancel();
                read.handle.JobHandle.Complete();
                read.handle.Dispose();
                read.command.Dispose();
            }
            foreach (var read in m_Decodes)
            {
                try
                {
                    read.decode.Wait();
                }
                catch (AggregateException)
                {
                }
            }
            m_Decodes.Clear();
            m_Reads.Clear();
            foreach (var staging in m_Staging)
                if (staging.IsCreated)
                    staging.Dispose();
            m_ZeroUsage.Dispose();
            m_ZeroCounter.Dispose();
            m_MeshData.Dispose();
            m_NodeData.Dispose();
            m_GroupData.Dispose();
            m_ClusterData.Dispose();
            m_VoxelLevelData.Dispose();
            m_PageTableData.Dispose();
            m_Meshes.Dispose();
            m_Nodes.Dispose();
            m_Groups.Dispose();
            m_Clusters.Dispose();
            m_VoxelLevels.Dispose();
            m_PageTable.Dispose();
            m_Feedback.Dispose();
            m_Usage.Dispose();
            m_VoxelBrickCache.Dispose();
            m_PagePool.Release();
        }
    }

    struct int2Range
    {
        public int min;
        public int max;

        public bool IsEmpty => max <= min;

        public void Add(int start, int count)
        {
            if (count <= 0)
                return;
            if (IsEmpty)
            {
                min = start;
                max = start + count;
            }
            else
            {
                min = Math.Min(min, start);
                max = Math.Max(max, start + count);
            }
        }
    }
}
