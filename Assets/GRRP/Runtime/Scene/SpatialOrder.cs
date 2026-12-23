using System;
using Unity.Collections;
using UnityEngine;

namespace GRRP
{
    // Orders placements along a Morton curve of their positions, so instances that are adjacent in
    // the GPU buffer are also close in the world and chunks of them have tight bounds.
    static class SpatialOrder
    {
        const int kBits = 10;

        public static NativeArray<Matrix4x4> Sort(NativeArray<Matrix4x4> matrices, Allocator allocator)
        {
            int count = matrices.Length;
            var sorted = new NativeArray<Matrix4x4>(count, allocator, NativeArrayOptions.UninitializedMemory);
            if (count <= 2)
            {
                NativeArray<Matrix4x4>.Copy(matrices, sorted, count);
                return sorted;
            }
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            for (int i = 0; i < count; i++)
            {
                Vector3 p = matrices[i].GetColumn(3);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            Vector3 extent = max - min;
            float scale = QuantizationScale(extent);
            var keys = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                Vector3 p = ((Vector3)matrices[i].GetColumn(3) - min) * scale;
                ulong morton = Key(p);
                // Sort one key per placement, with the original index breaking ties.
                keys[i] = (morton << 32) | (uint)i;
            }
            Array.Sort(keys);
            for (int i = 0; i < count; i++)
                sorted[i] = matrices[(int)(uint)keys[i]];
            return sorted;
        }

        internal static float QuantizationScale(Vector3 extent) =>
            ((1 << kBits) - 1) / Mathf.Max(1e-6f, Mathf.Max(extent.x, Mathf.Max(extent.y, extent.z)));

        internal static ulong Key(Vector3 p) => Spread((uint)p.x) | Spread((uint)p.y) << 1 | Spread((uint)p.z) << 2;

        // Inserts two zero bits between the low kBits bits of value.
        static ulong Spread(uint value)
        {
            ulong x = value & ((1u << kBits) - 1);
            x = (x | x << 16) & 0x30000FFUL;
            x = (x | x << 8) & 0x300F00FUL;
            x = (x | x << 4) & 0x30C30C3UL;
            x = (x | x << 2) & 0x9249249UL;
            return x;
        }
    }
}
