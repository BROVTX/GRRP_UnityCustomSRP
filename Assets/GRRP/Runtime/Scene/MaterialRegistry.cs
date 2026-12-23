using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class MaterialRegistry : IDisposable
    {
        public const string ResolvePass = "GRRPResolve";
        const int kAtlasSize = 512;
        const int kMaxSlots = 4096;

        sealed class Entry
        {
            public Material material;
            public int slot;
            public int refCount;
            public int alphaSlice = -1;
            public Texture alphaSource;
            public uint alphaRevision;
            public bool foliage;
            public float voxelDistance;
            public bool hasWpo;
            public float wpoRadius;
        }

        static readonly Dictionary<Shader, int> s_ResolvePassCache = new Dictionary<Shader, int>();

        readonly Dictionary<Material, Entry> m_Entries = new Dictionary<Material, Entry>();
        readonly Material[] m_Slots = new Material[kMaxSlots];
        readonly int[] m_ResolvePasses = new int[kMaxSlots];
        readonly Stack<int> m_FreeSlots = new Stack<int>();
        readonly List<int> m_ActiveSlots = new List<int>();
        readonly Stack<int> m_FreeAlphaSlices = new Stack<int>();
        readonly List<Entry> m_PendingAlpha = new List<Entry>();
        readonly GpuBuffer m_Gpu;
        public TessellationMaterials Tessellation { get; } = new TessellationMaterials(kMaxSlots);
        NativeList<GpuMaterialSlot> m_Data;
        int2Range m_Dirty;
        int m_HighWater;
        int m_AlphaSlices;
        RenderTexture m_AlphaAtlas;
        Material m_Utility;
        bool m_ActiveDirty = true;

        public MaterialRegistry()
        {
            m_Gpu = new GpuBuffer("GRRP Materials", GraphicsBuffer.Target.Structured, System.Runtime.InteropServices.Marshal.SizeOf<GpuMaterialSlot>(), 64);
            m_Data = new NativeList<GpuMaterialSlot>(64, Allocator.Persistent);
            EnsureAtlas(8);
        }

        public GraphicsBuffer Buffer => m_Gpu;
        public GpuBuffer GpuBuffer => m_Gpu;
        public RenderTexture AlphaAtlas => m_AlphaAtlas;
        public int AtlasVersion { get; private set; }
        public int SlotCapacity => kMaxSlots;

        public IReadOnlyList<int> ActiveSlots
        {
            get
            {
                if (m_ActiveDirty)
                {
                    m_ActiveSlots.Clear();
                    for (int i = 0; i < m_HighWater; i++)
                        if (m_Slots[i] != null)
                            m_ActiveSlots.Add(i);
                    m_ActiveDirty = false;
                }
                return m_ActiveSlots;
            }
        }

        public Material GetMaterial(int slot) => slot >= 0 && slot < kMaxSlots ? m_Slots[slot] : null;
        public int GetResolvePass(int slot) => m_ResolvePasses[slot];

        internal const string ImpostorProperty = "_Impostor";
        internal static bool UsesImpostor(Material material) =>
            material != null && material.HasFloat(ImpostorProperty) && material.GetFloat(ImpostorProperty) > 0.5f;

        public static bool IsCompatible(Material material)
        {
            if (material == null || material.shader == null)
                return false;
            if (material.renderQueue >= (int)RenderQueue.GeometryLast + 1)
                return false;
            return ResolvePassIndex(material) >= 0;
        }

        static int ResolvePassIndex(Material material)
        {
            Shader shader = material.shader;
            if (!s_ResolvePassCache.TryGetValue(shader, out int pass))
            {
                pass = material.FindPass(ResolvePass);
                s_ResolvePassCache[shader] = pass;
            }
            return pass;
        }

        public static void InvalidateShaderCache() => s_ResolvePassCache.Clear();

        public bool HasWpoMaterials
        {
            get
            {
                foreach (var entry in m_Entries.Values)
                    if (entry.hasWpo && entry.wpoRadius > 1e-4f)
                        return true;
                return false;
            }
        }

        public bool IsFoliage(Material material, out float voxelDistance)
        {
            voxelDistance = 0f;
            if (material == null || !m_Entries.TryGetValue(material, out Entry entry))
                return false;
            voxelDistance = entry.voxelDistance;
            return entry.foliage;
        }

        public bool HasWpo(Material material, out float wpoRadius)
        {
            wpoRadius = 0f;
            if (material == null || !m_Entries.TryGetValue(material, out Entry entry))
                return false;
            wpoRadius = entry.wpoRadius;
            return entry.hasWpo;
        }

        public int Acquire(Material material)
        {
            if (m_Entries.TryGetValue(material, out Entry entry))
            {
                entry.refCount++;
                return entry.slot;
            }
            int slot = m_FreeSlots.Count > 0 ? m_FreeSlots.Pop() : m_HighWater < kMaxSlots ? m_HighWater++ : -1;
            if (slot < 0)
                return -1;
            entry = new Entry { material = material, slot = slot, refCount = 1 };
            m_Entries.Add(material, entry);
            m_Slots[slot] = material;
            m_ActiveDirty = true;
            Evaluate(entry);
            return slot;
        }

        public void Release(Material material)
        {
            if (material == null || !m_Entries.TryGetValue(material, out Entry entry) || --entry.refCount > 0)
                return;
            ReleaseEntry(entry);
        }

        public void ReleaseSlot(int slot)
        {
            if (slot < 0 || slot >= kMaxSlots)
                return;
            Material material = m_Slots[slot];
            if (material != null)
            {
                Release(material);
                return;
            }
            foreach (var entry in m_Entries.Values)
            {
                if (entry.slot == slot && --entry.refCount <= 0)
                {
                    ReleaseEntry(entry);
                    return;
                }
            }
        }

        void ReleaseEntry(Entry entry)
        {
            m_Entries.Remove(entry.material);
            Tessellation.Release(entry.slot);
            if (entry.alphaSlice >= 0)
                m_FreeAlphaSlices.Push(entry.alphaSlice);
            m_PendingAlpha.Remove(entry);
            m_Slots[entry.slot] = null;
            Write(entry.slot, default);
            m_FreeSlots.Push(entry.slot);
            m_ActiveDirty = true;
        }

        public bool Contains(Material material) => material != null && m_Entries.ContainsKey(material);

        public bool Refresh(Material material)
        {
            if (material == null || !m_Entries.TryGetValue(material, out Entry entry))
                return false;
            GpuMaterialSlot previous = m_Data[entry.slot];
            float previousRadius = Tessellation.Radius(entry.slot);
            Texture source = entry.alphaSource;
            uint revision = entry.alphaRevision;
            Evaluate(entry);
            GpuMaterialSlot next = m_Data[entry.slot];
            return previous.flags != next.flags || previous.alphaCutoff != next.alphaCutoff ||
                previous.alphaST != next.alphaST || source != entry.alphaSource || revision != entry.alphaRevision ||
                previousRadius != Tessellation.Radius(entry.slot) ||
                previous.wpoParams0 != next.wpoParams0 || previous.wpoParams1 != next.wpoParams1;
        }

        public void RefreshAll()
        {
            foreach (var entry in m_Entries.Values)
                Evaluate(entry);
        }

        void Evaluate(Entry entry)
        {
            Material m = entry.material;
            m_ResolvePasses[entry.slot] = ResolvePassIndex(m);
            bool masked = m.IsKeywordEnabled("_ALPHATEST_ON") || m.HasFloat("_AlphaClip") && m.GetFloat("_AlphaClip") > 0.5f;
            bool twoSided = m.HasFloat("_Cull") && Mathf.Approximately(m.GetFloat("_Cull"), (float)CullMode.Off);
            bool foliage = m.HasFloat("_Foliage") && m.GetFloat("_Foliage") > 0.5f;
            entry.foliage = foliage;
            entry.voxelDistance = foliage && m.HasFloat("_VoxelDistance") ? Mathf.Max(0f, m.GetFloat("_VoxelDistance")) : 0f;

            bool tessellated = Tessellation.Evaluate(entry.slot, m);
            bool hasWpo = m.HasFloat("_WindStrength");
            Vector4 wpo0 = Vector4.zero;
            Vector4 wpo1 = Vector4.zero;
            entry.hasWpo = hasWpo;
            entry.wpoRadius = 0f;
            if (hasWpo)
            {
                float strength = Mathf.Max(0f, m.GetFloat("_WindStrength"));
                entry.wpoRadius = strength * 1.35f;
                float speed = m.HasFloat("_WindSpeed") ? Mathf.Max(0f, m.GetFloat("_WindSpeed")) : 1.5f;
                float turbulence = m.HasFloat("_WindTurbulence") ? Mathf.Max(0f, m.GetFloat("_WindTurbulence")) : 0.35f;
                float maskMode = m.HasFloat("_WindMaskMode") ? m.GetFloat("_WindMaskMode") : 0f;
                float phaseSpread = m.HasFloat("_WindPhaseSpread") ? Mathf.Clamp01(m.GetFloat("_WindPhaseSpread")) : 1f;
                wpo0 = new Vector4(strength, speed, turbulence, maskMode);
                wpo1 = new Vector4(phaseSpread, 0f, 0f, 0f);
            }
            var slot = new GpuMaterialSlot
            {
                flags = (masked ? GpuFlags.MaterialMasked : 0) | (twoSided ? GpuFlags.MaterialTwoSided : 0) | (foliage ? GpuFlags.MaterialFoliage : 0) | (UsesImpostor(m) ? GpuFlags.MaterialImpostor : 0) |
                    (tessellated ? GpuFlags.MaterialTessellated : 0) | (hasWpo ? GpuFlags.MaterialWpo : 0),
                alphaCutoff = m.HasFloat("_Cutoff") ? m.GetFloat("_Cutoff") : m.HasFloat("_AlphaClipThreshold") ? m.GetFloat("_AlphaClipThreshold") : 0.5f,
                shadingModel = foliage ? 2u : 1u,
                alphaST = new Vector4(1, 1, 0, 0),
                wpoParams0 = wpo0,
                wpoParams1 = wpo1
            };

            if (masked)
            {
                string property = m.HasTexture("_BaseMap") ? "_BaseMap" : m.HasTexture("_MainTex") ? "_MainTex" : null;
                Texture source = property != null ? m.GetTexture(property) : null;
                if (property != null)
                {
                    Vector2 scale = m.GetTextureScale(property);
                    Vector2 offset = m.GetTextureOffset(property);
                    slot.alphaST = new Vector4(scale.x, scale.y, offset.x, offset.y);
                }
                bool newSlice = entry.alphaSlice < 0;
                if (newSlice)
                    entry.alphaSlice = AllocateAlphaSlice();
                uint revision = source != null ? source.updateCount : 0u;
                if (newSlice || entry.alphaSource != source || entry.alphaRevision != revision)
                {
                    entry.alphaSource = source;
                    entry.alphaRevision = revision;
                    if (entry.alphaSlice >= 0 && !m_PendingAlpha.Contains(entry))
                        m_PendingAlpha.Add(entry);
                }
                slot.alphaSlice = (uint)Math.Max(0, entry.alphaSlice);
            }
            else if (entry.alphaSlice >= 0)
            {
                m_FreeAlphaSlices.Push(entry.alphaSlice);
                entry.alphaSlice = -1;
                entry.alphaSource = null;
            }

            Write(entry.slot, slot);
        }

        int AllocateAlphaSlice()
        {
            if (m_FreeAlphaSlices.Count > 0)
                return m_FreeAlphaSlices.Pop();
            if (m_AlphaSlices >= m_AlphaAtlas.volumeDepth)
                EnsureAtlas(Math.Min(m_AlphaAtlas.volumeDepth * 2, 256));
            return m_AlphaSlices < m_AlphaAtlas.volumeDepth ? m_AlphaSlices++ : -1;
        }

        void EnsureAtlas(int slices)
        {
            if (m_AlphaAtlas != null && m_AlphaAtlas.volumeDepth >= slices)
                return;
            if (m_AlphaAtlas != null)
            {
                m_AlphaAtlas.Release();
                UnityEngine.Object.DestroyImmediate(m_AlphaAtlas);
                foreach (var entry in m_Entries.Values)
                    if (entry.alphaSlice >= 0 && !m_PendingAlpha.Contains(entry))
                        m_PendingAlpha.Add(entry);
            }
            var desc = new RenderTextureDescriptor(kAtlasSize, kAtlasSize, GraphicsFormat.R8_UNorm, GraphicsFormat.None, 10)
            {
                dimension = TextureDimension.Tex2DArray,
                volumeDepth = slices,
                useMipMap = true,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            m_AlphaAtlas = new RenderTexture(desc) { name = "GRRP Alpha Atlas", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, hideFlags = HideFlags.HideAndDontSave };
            m_AlphaAtlas.Create();
            AtlasVersion++;
        }

        void Write(int slot, GpuMaterialSlot value)
        {
            if (m_Data.Length <= slot)
                m_Data.Resize(slot + 1, NativeArrayOptions.ClearMemory);
            else
            {
                GpuMaterialSlot old = m_Data[slot];
                if (old.flags == value.flags && old.alphaSlice == value.alphaSlice && old.alphaCutoff == value.alphaCutoff &&
                    old.shadingModel == value.shadingModel && old.alphaST.Equals(value.alphaST))
                    return;
            }
            m_Data[slot] = value;
            m_Dirty.Add(slot, 1);
        }

        public void Upload(CommandBuffer cmd)
        {
            Tessellation.Upload(cmd);
            if (m_PendingAlpha.Count > 0)
            {
                if (m_Utility == null)
                    m_Utility = CoreUtils.CreateEngineMaterial(GRRPResources.Utility);
                foreach (var entry in m_PendingAlpha)
                {
                    if (entry.alphaSlice < 0)
                        continue;
                    cmd.SetRenderTarget(m_AlphaAtlas, 0, CubemapFace.Unknown, entry.alphaSlice);
                    cmd.SetGlobalTexture(ShaderIDs.SourceTexture, entry.alphaSource != null ? entry.alphaSource : Texture2D.whiteTexture);
                    cmd.DrawProcedural(Matrix4x4.identity, m_Utility, 0, MeshTopology.Triangles, 3);
                }
                cmd.GenerateMips(m_AlphaAtlas);
                m_PendingAlpha.Clear();
            }

            if (m_Gpu.EnsureCapacity(m_Data.Length))
                m_Dirty = new int2Range { min = 0, max = m_Data.Length };
            if (!m_Dirty.IsEmpty)
            {
                int start = Math.Max(0, m_Dirty.min);
                int end = Math.Min(m_Data.Length, m_Dirty.max);
                if (end > start)
                    cmd.SetBufferData(m_Gpu.Buffer, m_Data.AsArray(), start, start, end - start);
                m_Dirty = default;
            }
        }

        public void Dispose()
        {
            Tessellation.Dispose();
            m_Gpu.Dispose();
            m_Data.Dispose();
            if (m_AlphaAtlas != null)
            {
                m_AlphaAtlas.Release();
                UnityEngine.Object.DestroyImmediate(m_AlphaAtlas);
            }
            CoreUtils.Destroy(m_Utility);
        }
    }
}
