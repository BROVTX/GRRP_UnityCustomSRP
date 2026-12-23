using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace GRRP
{
    // Placements of one prototype owned by one source: a single MeshRenderer, or a batch of any
    // size (terrain trees and details, GRRPInstanceBatch). The instances of a set occupy a
    // contiguous range of the GPU instance buffer, written in one pass.
    sealed class InstanceSet
    {
        public InstancePrototype prototype;
        public GameObject owner;
        // Source renderer of a single instance; null for batches.
        public MeshRenderer renderer;
        public EntityId id;
        public bool castShadows;
        public bool shadowsOnly;
        public bool isStatic;
        public int layer;
        // World placement of each instance, in GPU order.
        public NativeArray<Matrix4x4> matrices;
        public Matrix4x4 placement;
        // Batch placements are immutable. The field bounds may change when a mesh is rebaked.
        public Bounds[] sdfChunks;
        public Bounds sdfLocalBounds;
        public Vector4[] shadowChunks;
        public bool boundsWritten;
        public int gpuStart = -1;
        public bool active;
        public bool hidden;
        public int movedFrame = -1;
        public bool queuedMove;
        public List<Renderer> hiddenLods;

        public int Count => !IsBatch ? 1 : matrices.IsCreated ? matrices.Length : 0;
        public bool IsBatch => ReferenceEquals(renderer, null);

        public void Dispose()
        {
            if (matrices.IsCreated)
                matrices.Dispose();
        }
    }

    // Per prototype and per set constants of a GPU instance write.
    struct InstanceWriteParams
    {
        public Vector3 boundsCenter;
        public float boundsRadius;
        public float displacementRadius;
        public uint meshIndex;
        public uint materialOffset;
        public uint flags;
        public float voxelDistance;
        public bool assembly;
        public Vector3 assemblyCenter;
        public float assemblyExtent;
        public float assemblySwitchError;
        public uint assemblyType;
    }

    static class InstanceWriter
    {
        public static GpuInstance Build(in Matrix4x4 m, in Matrix4x4 previous, in InstanceWriteParams p)
        {
            float maxScale = Mathf.Sqrt(Mathf.Max(((Vector3)m.GetColumn(0)).sqrMagnitude,
                Mathf.Max(((Vector3)m.GetColumn(1)).sqrMagnitude, ((Vector3)m.GetColumn(2)).sqrMagnitude)));
            Vector4 assemblySphere = Vector4.zero;
            Vector4 assemblyParams = Vector4.zero;
            if (p.assembly)
            {
                Vector3 center = m.MultiplyPoint3x4(p.assemblyCenter);
                assemblySphere = new Vector4(center.x, center.y, center.z, p.assemblyExtent * maxScale);
                assemblyParams = new Vector4(p.assemblySwitchError * maxScale, AsFloat(p.assemblyType), 0f, 0f);
            }
            assemblyParams.w = p.displacementRadius;
            return new GpuInstance
            {
                objectToWorld0 = m.GetRow(0),
                objectToWorld1 = m.GetRow(1),
                objectToWorld2 = m.GetRow(2),
                prevObjectToWorld0 = previous.GetRow(0),
                prevObjectToWorld1 = previous.GetRow(1),
                prevObjectToWorld2 = previous.GetRow(2),
                meshIndex = p.meshIndex,
                materialOffset = p.materialOffset,
                flags = p.flags,
                voxelDistance = p.voxelDistance,
                boundsCenter = m.MultiplyPoint3x4(p.boundsCenter),
                boundsRadius = (p.boundsRadius + p.displacementRadius) * maxScale,
                assemblySphere = assemblySphere,
                assemblyParams = assemblyParams
            };
        }

        static unsafe float AsFloat(uint value) => *(float*)&value;

        // Writes the instances of a whole set, which holds no motion history.
        public static void Write(NativeArray<Matrix4x4> matrices, NativeArray<GpuInstance> output, in InstanceWriteParams p)
        {
            new WriteJob { matrices = matrices, output = output, p = p }.Schedule(matrices.Length, 256).Complete();
        }

        public const int ChunkSize = 64;

        // Recomputes the bounding spheres of chunks [first, first + count) from instance spheres.
        public static void WriteChunks(NativeArray<GpuInstance> instances, NativeArray<Vector4> chunks, int first, int count)
        {
            var job = new ChunkJob { instances = instances, chunks = chunks.GetSubArray(first, count), first = first };
            const int chunkBatch = 16;
            if (count <= chunkBatch)
                for (int i = 0; i < count; i++)
                    job.Execute(i);
            else
                job.Schedule(count, chunkBatch).Complete();
        }

        public static Vector4 ChunkSphere(NativeArray<GpuInstance> instances, int start, int end, uint required)
        {
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = -min;
            bool any = false;
            for (int i = start; i < end; i++)
            {
                GpuInstance instance = instances[i];
                if ((instance.flags & required) != required)
                    continue;
                Vector4 sphere = BoundsSphere(instance);
                Vector3 center = sphere;
                Vector3 r = Vector3.one * sphere.w;
                min = Vector3.Min(min, center - r);
                max = Vector3.Max(max, center + r);
                any = true;
            }
            return any ? new Vector4((min.x + max.x) * 0.5f, (min.y + max.y) * 0.5f, (min.z + max.z) * 0.5f, (max - min).magnitude * 0.5f)
                : new Vector4(0f, 0f, 0f, -1f);
        }

        public static Vector4 BoundsSphere(in GpuInstance instance)
        {
            Vector3 center = instance.boundsCenter;
            float radius = instance.boundsRadius;
            if ((instance.flags & GpuFlags.InstanceAssembly) != 0)
            {
                Vector3 assemblyCenter = instance.assemblySphere;
                radius = Mathf.Max(radius + Vector3.Distance(center, assemblyCenter), instance.assemblySphere.w);
                center = assemblyCenter;
            }
            return new Vector4(center.x, center.y, center.z, radius);
        }

        [BurstCompile]
        struct ChunkJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<GpuInstance> instances;
            [WriteOnly] public NativeArray<Vector4> chunks;
            public int first;

            public void Execute(int index)
            {
                int start = (first + index) * ChunkSize;
                int end = Mathf.Min(start + ChunkSize, instances.Length);
                chunks[index] = ChunkSphere(instances, start, end, GpuFlags.InstanceEnabled);
            }
        }

        [BurstCompile]
        struct WriteJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Matrix4x4> matrices;
            [WriteOnly] public NativeArray<GpuInstance> output;
            public InstanceWriteParams p;

            public void Execute(int index)
            {
                Matrix4x4 m = matrices[index];
                output[index] = Build(m, m, p);
            }
        }
    }
}
