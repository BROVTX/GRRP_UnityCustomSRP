using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class SdfTextureAtlas : IDisposable
    {
        internal struct Placement
        {
            public int x, y, slice, width, height;
            public uint revision;
        }

        readonly string m_Name;
        readonly TextureFormat m_Format;
        readonly FilterMode m_Filter;
        readonly Dictionary<Texture2D, Placement> m_Placements = new();
        Texture2DArray m_Atlas;
        bool m_AtlasLimitLogged;

        public SdfTextureAtlas(string name, TextureFormat format, FilterMode filter)
        {
            m_Name = name;
            m_Format = format;
            m_Filter = filter;
        }

        public bool TryGet(Texture2D texture, out Placement placement) => m_Placements.TryGetValue(texture, out placement);

        public Texture AtlasTexture => m_Atlas;

        public Texture GetTexture()
        {
            if (m_Atlas == null)
                CreateAtlas(1, 1);
            return m_Atlas;
        }

        void CreateAtlas(int size, int slices)
        {
            if (m_Atlas != null)
                UnityEngine.Object.DestroyImmediate(m_Atlas);
            m_Atlas = new Texture2DArray(size, size, slices, m_Format, false, true)
            {
                name = m_Name, filterMode = m_Filter, wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            m_Atlas.Apply(false, true);
        }

        static int CompareTextureSize(Texture2D a, Texture2D b)
        {
            int height = b.height.CompareTo(a.height);
            return height != 0 ? height : a.GetInstanceID().CompareTo(b.GetInstanceID());
        }

        public void Assign(CommandBuffer cmd, List<Texture2D> textures)
        {
            bool repack = textures.Count != m_Placements.Count;
            if (!repack)
                foreach (Texture2D texture in textures)
                    repack |= !m_Placements.TryGetValue(texture, out var placement) ||
                        placement.width != texture.width || placement.height != texture.height;
            if (repack)
            {
                m_Placements.Clear();
                textures.Sort(CompareTextureSize);
                int x = 0, y = 0, row = 0, slice = 0;
                int limit = SystemInfo.maxTextureArraySlices;
                foreach (Texture2D texture in textures)
                {
                    if (x + texture.width > MeshDistanceField.AtlasSize)
                    {
                        x = 0;
                        y += row;
                        row = 0;
                    }
                    if (y + texture.height > MeshDistanceField.AtlasSize)
                    {
                        x = y = row = 0;
                        slice++;
                    }
                    if (slice >= limit)
                    {
                        if (!m_AtlasLimitLogged)
                        {
                            Debug.LogWarning($"GRRP: the device ran out of texture array slices for {m_Name}.");
                            m_AtlasLimitLogged = true;
                        }
                        slice = limit - 1;
                        break;
                    }
                    m_Placements.Add(texture, new Placement
                    {
                        x = x, y = y, slice = slice, width = texture.width, height = texture.height
                    });
                    x += texture.width;
                    row = Mathf.Max(row, texture.height);
                }
                if (m_Placements.Count != 0 && (m_Atlas == null || m_Atlas.width != MeshDistanceField.AtlasSize || m_Atlas.depth <= slice))
                    CreateAtlas(MeshDistanceField.AtlasSize, Mathf.Min(limit, Mathf.NextPowerOfTwo(slice + 1)));
            }
            foreach (Texture2D texture in textures)
            {
                if (!m_Placements.TryGetValue(texture, out var placement) || (!repack && placement.revision == texture.updateCount))
                    continue;
                cmd.CopyTexture(texture, 0, 0, 0, 0, texture.width, texture.height, m_Atlas, placement.slice, 0, placement.x, placement.y);
                placement.revision = texture.updateCount;
                m_Placements[texture] = placement;
            }
        }

        public void Dispose()
        {
            if (m_Atlas != null)
                UnityEngine.Object.DestroyImmediate(m_Atlas);
            m_Atlas = null;
            m_Placements.Clear();
        }
    }
}
