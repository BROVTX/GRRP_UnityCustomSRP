using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    // Height textures are shared between material slots and updated only on a source revision.
    sealed class TessellationMaterials : IDisposable
    {
        const int kSize = 512;
        const int kMaxSlices = 128;
        const string kHeightMap = "_DisplacementMap";
        static readonly int s_Tessellation = Shader.PropertyToID("_Tessellation");
        static readonly int s_Amplitude = Shader.PropertyToID("_DisplacementHeight");
        static readonly int s_Center = Shader.PropertyToID("_DisplacementCenter");

        [StructLayout(LayoutKind.Sequential)]
        struct Slot
        {
            public Vector4 uvST;
            public float amplitude, center;
            public uint slice, wrap;
        }

        sealed class Height
        {
            public Texture texture;
            public int slice, references;
            public uint revision;
        }

        readonly Dictionary<Texture, Height> m_Heights = new();
        readonly HashSet<Height> m_Pending = new();
        readonly Stack<int> m_FreeSlices = new();
        readonly Height[] m_Bindings;
        NativeArray<Slot> m_Slots;
        GraphicsBuffer m_Buffer;
        RenderTexture m_Atlas;
        Material m_Utility;
        int m_HeightSlices;
        int2Range m_Dirty;

        public TessellationMaterials(int slots) => m_Bindings = new Height[slots];

        public int ContentVersion { get; private set; }
        public int MembershipVersion { get; private set; }
        public bool HasMaterials => m_Heights.Count != 0;
        public GraphicsBuffer Buffer => m_Buffer;
        public RenderTexture Atlas => m_Atlas;

        static uint EncodeWrap(TextureWrapMode mode) => mode == TextureWrapMode.Clamp ? 1u
            : mode == TextureWrapMode.Mirror ? 2u : mode == TextureWrapMode.MirrorOnce ? 3u : 0u;

        public float Radius(int slot)
        {
            if (slot < 0 || m_Bindings[slot] == null)
                return 0f;
            Slot data = m_Slots[slot];
            return Mathf.Abs(data.amplitude) * Mathf.Max(data.center, 1f - data.center);
        }

        public bool Evaluate(int slot, Material material)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsTessellationShaders)
                return false;
            float amplitude = material.HasFloat(s_Tessellation) && material.GetFloat(s_Tessellation) > 0.5f &&
                material.shader != null && (material.shader.name == "GRRP/Lit" || material.shader.name == "GRRP/Lit Separate Maps") &&
                material.renderQueue <= (int)RenderQueue.GeometryLast ? material.GetFloat(s_Amplitude) : 0f;
            if (amplitude == 0f || float.IsNaN(amplitude) || float.IsInfinity(amplitude))
            {
                Release(slot);
                return false;
            }

            Texture source = material.GetTexture(kHeightMap);
            if (source == null)
                source = Texture2D.grayTexture;
            if (source.dimension != TextureDimension.Tex2D)
            {
                Release(slot);
                return false;
            }

            Height height = m_Bindings[slot];
            if (height == null || height.texture != source)
            {
                Release(slot);
                if (!m_Heights.TryGetValue(source, out height))
                {
                    int slice = Allocate();
                    if (slice < 0)
                        return false;
                    height = new Height { texture = source, slice = slice, revision = source.updateCount };
                    m_Heights.Add(source, height);
                    m_Pending.Add(height);
                }
                height.references++;
                m_Bindings[slot] = height;
                MembershipVersion++;
            }

            float center = material.GetFloat(s_Center);
            center = float.IsNaN(center) || float.IsInfinity(center) ? 0.5f : Mathf.Clamp01(center);
            Vector2 scale = material.GetTextureScale(kHeightMap);
            Vector2 offset = material.GetTextureOffset(kHeightMap);
            var value = new Slot
            {
                uvST = new Vector4(scale.x, scale.y, offset.x, offset.y),
                amplitude = amplitude,
                center = center,
                slice = (uint)height.slice,
                wrap = EncodeWrap(source.wrapModeU) | (EncodeWrap(source.wrapModeV) << 2)
            };
            Slot old = m_Slots[slot];
            if (!old.uvST.Equals(value.uvST) || old.amplitude != value.amplitude || old.center != value.center ||
                old.slice != value.slice || old.wrap != value.wrap)
            {
                m_Slots[slot] = value;
                m_Dirty.Add(slot, 1);
                ContentVersion++;
            }
            return true;
        }

        int Allocate()
        {
            if (m_FreeSlices.Count != 0)
                return m_FreeSlices.Pop();
            if (m_HeightSlices >= kMaxSlices)
                return -1;

            if (m_Atlas == null || m_HeightSlices >= m_Atlas.volumeDepth)
            {
                int depth = m_Atlas != null ? Math.Min(kMaxSlices, m_Atlas.volumeDepth * 2) : 4;
                if (m_Atlas != null)
                    CoreUtils.Destroy(m_Atlas);
                m_Atlas = new RenderTexture(new RenderTextureDescriptor(kSize, kSize, GraphicsFormat.R16_UNorm, GraphicsFormat.None, 10)
                {
                    dimension = TextureDimension.Tex2DArray, volumeDepth = depth,
                    useMipMap = true, autoGenerateMips = false, msaaSamples = 1
                })
                {
                    name = "GRRP Tessellation Heights",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Repeat
                };
                m_Atlas.Create();
                m_Pending.UnionWith(m_Heights.Values);
            }
            if (!m_Slots.IsCreated)
            {
                m_Slots = new NativeArray<Slot>(m_Bindings.Length, Allocator.Persistent);
                m_Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_Bindings.Length, Marshal.SizeOf<Slot>())
                    { name = "GRRP Tessellation Materials" };
            }
            return m_HeightSlices++;
        }

        public void Release(int slot)
        {
            Height height = m_Bindings[slot];
            if (height == null)
                return;
            m_Bindings[slot] = null;
            ContentVersion++;
            MembershipVersion++;
            if (--height.references == 0)
            {
                m_Heights.Remove(height.texture);
                m_Pending.Remove(height);
                m_FreeSlices.Push(height.slice);
            }
        }

        public void Upload(CommandBuffer cmd)
        {
            foreach (Height height in m_Heights.Values)
            {
                uint revision = height.texture != null ? height.texture.updateCount : 0;
                if (height.revision != revision)
                {
                    height.revision = revision;
                    m_Pending.Add(height);
                }
            }
            if (m_Pending.Count != 0)
            {
                m_Utility ??= CoreUtils.CreateEngineMaterial(GRRPResources.Utility);
                int pass = m_Utility.FindPass("HeightExtract");
                foreach (Height height in m_Pending)
                {
                    cmd.SetRenderTarget(m_Atlas, 0, CubemapFace.Unknown, height.slice);
                    cmd.SetViewport(new Rect(0, 0, kSize, kSize));
                    cmd.SetGlobalTexture(ShaderIDs.SourceTexture, height.texture != null ? height.texture : Texture2D.grayTexture);
                    cmd.DrawProcedural(Matrix4x4.identity, m_Utility, pass, MeshTopology.Triangles, 3);
                }
                cmd.GenerateMips(m_Atlas);
                m_Pending.Clear();
                ContentVersion++;
            }
            if (!m_Dirty.IsEmpty)
            {
                cmd.SetBufferData(m_Buffer, m_Slots, m_Dirty.min, m_Dirty.min, m_Dirty.max - m_Dirty.min);
                m_Dirty = default;
            }
        }

        public void Dispose()
        {
            if (m_Slots.IsCreated)
                m_Slots.Dispose();
            m_Buffer?.Dispose();
            CoreUtils.Destroy(m_Atlas);
            CoreUtils.Destroy(m_Utility);
        }
    }
}
