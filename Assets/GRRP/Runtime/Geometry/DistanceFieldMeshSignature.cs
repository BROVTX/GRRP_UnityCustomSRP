using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    static class DistanceFieldMeshSignature
    {
        public static bool TryCompute(Mesh mesh, out Hash128 signature)
        {
            signature = default;
            if (mesh == null || mesh.vertexCount == 0)
                return false;
#if !UNITY_EDITOR
            if (!mesh.isReadable)
                return false;
#endif
            try
            {
#if UNITY_EDITOR
                using var data = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh);
#else
                using var data = Mesh.AcquireReadOnlyMeshData(mesh);
#endif
                var source = data[0];
                using var positions = new NativeArray<Vector3>(source.vertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                source.GetVertices(positions);
                signature.Append(source.vertexCount);
                signature.Append(source.subMeshCount);
                signature.Append(positions);
                for (int i = 0; i < source.subMeshCount; i++)
                {
                    var section = source.GetSubMesh(i);
                    signature.Append((int)section.topology);
                    signature.Append(section.indexStart);
                    signature.Append(section.indexCount);
                    signature.Append(section.baseVertex);
                }
                if (source.indexFormat == IndexFormat.UInt32)
                    signature.Append(source.GetIndexData<uint>());
                else
                    signature.Append(source.GetIndexData<ushort>());
                return signature.isValid;
            }
            catch (ArgumentException)
            {
                signature = default;
                return false;
            }
            catch (InvalidOperationException)
            {
                signature = default;
                return false;
            }
        }
    }
}
