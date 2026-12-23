using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Hardware ray tracing representation of a mesh. The mesh builds the BLAS (a reduced proxy for
    // dense meshes in Proxies mode, or the original source mesh directly in SourceMeshes mode).
    // Hit attributes (normal + UV) and triangle indices are packed once so RayTracingScene only
    // uploads them into its shared GPU pools.
    public sealed class RayTracingGeometry : ScriptableObject
    {
        public const int AttributeStride = 2;
        const int kIndicesPerTriangle = 3;
        const float kNormalSqrEpsilon = 1e-12f;
        const float kNormalL1Epsilon = 1e-8f;
        const float kSnorm16Scale = 32767f;
        const int kU16Mask = 0xFFFF;
        const int kU16Shift = 16;

        public Mesh mesh;
        public Hash128 sourceHash;
        public int triangleBudget;
        // Per submesh: first index into indices and index count, in BLAS primitive order.
        public int[] submeshStart = Array.Empty<int>();
        public int[] submeshCount = Array.Empty<int>();
        public uint[] indices = Array.Empty<uint>();
        // Per vertex: octahedral normal (2 x snorm16) and texture coordinate (2 x half).
        public uint[] attributes = Array.Empty<uint>();

        public int VertexCount => attributes.Length / AttributeStride;
        public int SubmeshCount => submeshStart.Length;
        public bool IsValid => mesh != null && submeshStart.Length > 0 && submeshStart.Length == submeshCount.Length &&
            indices.Length > 0 && attributes.Length > 0;

        public static long CountTriangles(Mesh mesh)
        {
            if (mesh == null)
                return 0;
            long count = 0;
            for (int s = 0; s < mesh.subMeshCount; s++)
                if (mesh.GetTopology(s) == MeshTopology.Triangles)
                    count += mesh.GetIndexCount(s) / kIndicesPerTriangle;
            return count;
        }

        public static RayTracingGeometry Pack(Mesh blasMesh, Vector3[] normals, Vector2[] uvs,
            IReadOnlyList<int[]> submeshes, bool runtime = false)
        {
            if (blasMesh == null || submeshes == null || submeshes.Count == 0)
                return null;
            int vertexCount = normals != null && normals.Length > 0 ? normals.Length : blasMesh.vertexCount;
            if (vertexCount <= 0)
                return null;

            var geometry = CreateInstance<RayTracingGeometry>();
            geometry.name = blasMesh.name;
            if (runtime)
                geometry.hideFlags = HideFlags.HideAndDontSave;
            geometry.mesh = blasMesh;
            geometry.submeshStart = new int[submeshes.Count];
            geometry.submeshCount = new int[submeshes.Count];

            int total = 0;
            for (int s = 0; s < submeshes.Count; s++)
            {
                int[] src = submeshes[s];
                int count = src != null ? src.Length - src.Length % kIndicesPerTriangle : 0;
                geometry.submeshStart[s] = total;
                geometry.submeshCount[s] = count;
                total += count;
            }
            if (total <= 0)
            {
                CoreUtils.Destroy(geometry);
                return null;
            }

            geometry.indices = new uint[total];
            for (int s = 0; s < submeshes.Count; s++)
            {
                int[] src = submeshes[s];
                int start = geometry.submeshStart[s];
                int count = geometry.submeshCount[s];
                for (int i = 0; i < count; i++)
                {
                    int idx = src[i];
                    geometry.indices[start + i] = (uint)Mathf.Clamp(idx, 0, vertexCount - 1);
                }
            }

            geometry.attributes = new uint[vertexCount * AttributeStride];
            for (int v = 0; v < vertexCount; v++)
            {
                Vector3 n = normals != null && v < normals.Length && normals[v].sqrMagnitude > kNormalSqrEpsilon
                    ? normals[v] : Vector3.up;
                Vector2 uv = uvs != null && v < uvs.Length ? uvs[v] : Vector2.zero;
                geometry.attributes[v * AttributeStride] = PackNormal(n);
                geometry.attributes[v * AttributeStride + 1] = PackTexcoord(uv);
            }
            return geometry;
        }

        // Packs a source mesh directly for hardware ray tracing without simplification. In the
        // editor this reads any mesh regardless of Read/Write; in player builds it requires
        // mesh.isReadable (otherwise returns null so callers can fall back to a baked direct pack).
        public static RayTracingGeometry CreateFromMesh(Mesh mesh, bool runtime = true)
        {
            if (mesh == null || mesh.vertexCount <= 0)
                return null;
#if !UNITY_EDITOR
            if (!mesh.isReadable)
                return null;
#endif
            Mesh.MeshDataArray dataArray;
            try
            {
#if UNITY_EDITOR
                dataArray = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh);
#else
                dataArray = Mesh.AcquireReadOnlyMeshData(mesh);
#endif
            }
            catch (Exception)
            {
                return null;
            }

            using (dataArray)
            {
                Mesh.MeshData data = dataArray[0];
                int vertexCount = data.vertexCount;
                if (vertexCount <= 0 || data.subMeshCount <= 0)
                    return null;

                var submeshes = new List<int[]>(data.subMeshCount);
                int totalIndices = 0;
                for (int s = 0; s < data.subMeshCount; s++)
                {
                    SubMeshDescriptor desc = data.GetSubMesh(s);
                    if (desc.topology != MeshTopology.Triangles || desc.indexCount < kIndicesPerTriangle)
                    {
                        submeshes.Add(Array.Empty<int>());
                        continue;
                    }
                    using var indices = new NativeArray<int>(desc.indexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    data.GetIndices(indices, s, true);
                    int[] copy = indices.ToArray();
                    submeshes.Add(copy);
                    totalIndices += copy.Length - copy.Length % kIndicesPerTriangle;
                }
                if (totalIndices <= 0)
                    return null;

                var normals = new Vector3[vertexCount];
                if (data.HasVertexAttribute(VertexAttribute.Normal))
                {
                    using var nativeNormals = new NativeArray<Vector3>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    data.GetNormals(nativeNormals);
                    nativeNormals.CopyTo(normals);
                }
                else
                {
                    using var nativePositions = new NativeArray<Vector3>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    data.GetVertices(nativePositions);
                    ComputeFallbackNormals(nativePositions, submeshes, normals);
                }

                Vector2[] uvs = null;
                if (data.HasVertexAttribute(VertexAttribute.TexCoord0))
                {
                    using var nativeUvs = new NativeArray<Vector2>(vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                    data.GetUVs(0, nativeUvs);
                    uvs = nativeUvs.ToArray();
                }

                return Pack(mesh, normals, uvs, submeshes, runtime);
            }
        }

        static void ComputeFallbackNormals(NativeArray<Vector3> positions, List<int[]> submeshes, Vector3[] normals)
        {
            int vertexCount = positions.Length;
            for (int s = 0; s < submeshes.Count; s++)
            {
                int[] tris = submeshes[s];
                int count = tris.Length - tris.Length % kIndicesPerTriangle;
                for (int i = 0; i < count; i += kIndicesPerTriangle)
                {
                    int i0 = tris[i], i1 = tris[i + 1], i2 = tris[i + 2];
                    if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                        continue;
                    Vector3 face = Vector3.Cross(positions[i1] - positions[i0], positions[i2] - positions[i0]);
                    normals[i0] += face;
                    normals[i1] += face;
                    normals[i2] += face;
                }
            }
            for (int v = 0; v < vertexCount; v++)
            {
                float sq = normals[v].sqrMagnitude;
                normals[v] = sq > kNormalSqrEpsilon ? normals[v] / Mathf.Sqrt(sq) : Vector3.up;
            }
        }


        // Extracts local-space triangle vertex positions for building or refitting a native DXR BLAS.
        public static bool ExtractPositions(Mesh mesh, out Vector3[] positions)
        {
            positions = null;
            if (mesh == null || mesh.vertexCount <= 0)
                return false;
#if !UNITY_EDITOR
            if (!mesh.isReadable)
                return false;
#endif
            Mesh.MeshDataArray dataArray;
            try
            {
#if UNITY_EDITOR
                dataArray = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh);
#else
                dataArray = Mesh.AcquireReadOnlyMeshData(mesh);
#endif
            }
            catch (Exception)
            {
                return false;
            }

            using (dataArray)
            {
                Mesh.MeshData data = dataArray[0];
                int count = data.vertexCount;
                if (count <= 0)
                    return false;
                using var native = new NativeArray<Vector3>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                data.GetVertices(native);
                positions = native.ToArray();
                return true;
            }
        }

        public static uint PackNormal(Vector3 n)
        {
            n /= Mathf.Max(kNormalL1Epsilon, Mathf.Abs(n.x) + Mathf.Abs(n.y) + Mathf.Abs(n.z));
            Vector2 p = new Vector2(n.x, n.y);
            if (n.z < 0f)
                p = new Vector2((1f - Mathf.Abs(n.y)) * Mathf.Sign(n.x), (1f - Mathf.Abs(n.x)) * Mathf.Sign(n.y));
            uint x = (uint)(Mathf.RoundToInt(Mathf.Clamp(p.x, -1f, 1f) * kSnorm16Scale) & kU16Mask);
            uint y = (uint)(Mathf.RoundToInt(Mathf.Clamp(p.y, -1f, 1f) * kSnorm16Scale) & kU16Mask);
            return x | (y << kU16Shift);
        }

        public static uint PackTexcoord(Vector2 uv) => Mathf.FloatToHalf(uv.x) | ((uint)Mathf.FloatToHalf(uv.y) << kU16Shift);
    }
}
