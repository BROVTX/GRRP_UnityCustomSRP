using System;
using UnityEngine;

namespace GRRP
{
    public enum GRRPVegetationType
    {
        Tree = 0,
        Bush = 1,
        Grass = 2,
        Vine = 3
    }

    public enum GRRPWindSubmeshRole
    {
        Auto = 0,
        Wood = 1,
        Foliage = 2
    }

    // Minimal baked per-vertex wind data (4 bytes/vertex = RGBA8):
    //   R = Primary bend (whole trunk / stem sway)
    //   G = Secondary bend (branch sway, 0 on grass)
    //   B = Leaf / tip flutter mask (0 on solid wood/bark so branches never inflate)
    //   A = Connected island phase (constant per leaf card / grass blade / branch cluster)
    public sealed class GRRPWindBakeAsset : ScriptableObject
    {
        [SerializeField] Mesh m_SourceMesh;
        [SerializeField] GRRPVegetationType m_VegetationType = GRRPVegetationType.Bush;
        [SerializeField] int m_VertexCount;
        [SerializeField, HideInInspector] byte[] m_PackedRGBA;
        [SerializeField] int m_WoodVertexCount;
        [SerializeField] int m_FoliageVertexCount;
        [SerializeField] int m_IslandCount;
        [SerializeField] int m_Version = 1;

        [NonSerialized] uint[] m_CachedUints;
        [NonSerialized] int m_CachedVersion = -1;

        public Mesh SourceMesh => m_SourceMesh;
        public GRRPVegetationType VegetationType => m_VegetationType;
        public int VertexCount => m_VertexCount;
        public int WoodVertexCount => m_WoodVertexCount;
        public int FoliageVertexCount => m_FoliageVertexCount;
        public int IslandCount => m_IslandCount;
        public int Version => m_Version;
        public int ByteSize => m_PackedRGBA != null ? m_PackedRGBA.Length : 0;

        public bool Matches(Mesh mesh) =>
            mesh != null && m_PackedRGBA != null && m_VertexCount == mesh.vertexCount &&
            m_PackedRGBA.Length == m_VertexCount * 4 &&
            (m_SourceMesh == null || ReferenceEquals(m_SourceMesh, mesh));

        public uint[] GetPackedUintArray()
        {
            if (m_PackedRGBA == null || m_VertexCount <= 0 || m_PackedRGBA.Length != m_VertexCount * 4)
                return null;
            if (m_CachedUints == null || m_CachedUints.Length != m_VertexCount || m_CachedVersion != m_Version)
            {
                m_CachedUints = new uint[m_VertexCount];
                Buffer.BlockCopy(m_PackedRGBA, 0, m_CachedUints, 0, m_PackedRGBA.Length);
                m_CachedVersion = m_Version;
            }
            return m_CachedUints;
        }

        public void SetData(Mesh sourceMesh, GRRPVegetationType type, byte[] packedRGBA,
            int woodVertexCount, int foliageVertexCount, int islandCount)
        {
            m_SourceMesh = sourceMesh;
            m_VegetationType = type;
            m_VertexCount = packedRGBA != null ? packedRGBA.Length / 4 : 0;
            m_PackedRGBA = packedRGBA;
            m_WoodVertexCount = woodVertexCount;
            m_FoliageVertexCount = foliageVertexCount;
            m_IslandCount = islandCount;
            m_Version++;
            m_CachedUints = null;
            m_CachedVersion = -1;
        }
    }
}
