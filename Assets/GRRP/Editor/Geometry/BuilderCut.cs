using System.IO;
using GRRP.Editor.Import;
using UnityEngine;

namespace GRRP.Editor
{
    // Output of "GRRPBuilder lodcut": a mesh cut from the cluster LOD DAG at a triangle budget.
    static class BuilderCut
    {
        const uint kMagic = 0x54435247u;

        public static PartMesh Read(string path, out float error)
        {
            error = 0f;
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadUInt32() != kMagic)
                return null;
            int vertexCount = (int)reader.ReadUInt32();
            int submeshCount = (int)reader.ReadUInt32();
            error = reader.ReadSingle();
            var part = new PartMesh
            {
                vertices = new Vector3[vertexCount],
                normals = new Vector3[vertexCount],
                uv0 = new Vector2[vertexCount],
                colors = new Color32[vertexCount]
            };
            for (int i = 0; i < vertexCount; i++)
                part.vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            for (int i = 0; i < vertexCount; i++)
                part.normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            for (int i = 0; i < vertexCount; i++)
                part.uv0[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
            for (int i = 0; i < vertexCount; i++)
            {
                uint c = reader.ReadUInt32();
                part.colors[i] = new Color32((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));
            }
            for (int s = 0; s < submeshCount; s++)
            {
                var indices = new int[reader.ReadUInt32()];
                for (int i = 0; i < indices.Length; i++)
                    indices[i] = (int)reader.ReadUInt32();
                part.submeshes.Add(indices);
                part.triangles += indices.Length / 3;
            }
            return part;
        }
    }
}
