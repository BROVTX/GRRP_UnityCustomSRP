using System;
using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Per-camera bindings refer to unique material records. Several renderers and submesh ranges can
    // share a record, so editing a material writes one GPU entry regardless of placement count.
    sealed class SdfMaterialTable : IDisposable
    {
        internal struct MaterialData
        {
            public Vector4 albedo, emission, bounceAlbedo;
        }

        internal sealed class Binding
        {
            public (Material[] materials, int count, Material fallback) key;
            public int offset, fallback, users;
        }

        sealed class Record
        {
            public Material material;
            public int index, users;
        }

        static readonly int s_Records = Shader.PropertyToID("_SdfMaterials");
        static readonly int s_Slots = Shader.PropertyToID("_SdfMaterialSlots");
        readonly Dictionary<(Material[], int, Material), Binding> m_Bindings = new();
        readonly Dictionary<Material, Record> m_Records = new();
        readonly List<MaterialData> m_Data = new();
        readonly List<uint> m_Slots = new();
        readonly List<Record> m_ByIndex = new();
        readonly Stack<int> m_FreeRecords = new();
        readonly RangeAllocator m_Ranges = new();
        readonly DirtyRanges m_DirtyRecords = new();
        readonly DirtyRanges m_DirtySlots = new();
        GpuBuffer m_GpuRecords, m_GpuSlots;
        int m_ColorRevision = -1;

        public Binding Acquire(Material[] materials, int count, Material fallback)
        {
            var key = (materials, count, fallback);
            if (m_Bindings.TryGetValue(key, out Binding binding))
            {
                binding.users++;
                return binding;
            }

            binding = new Binding { key = key, fallback = AcquireRecord(fallback), users = 1 };
            if (count > 0)
            {
                binding.offset = m_Ranges.Allocate(count);
                while (m_Slots.Count < binding.offset + count)
                    m_Slots.Add(0);
                for (int i = 0; i < count; i++)
                {
                    Material material = materials[i];
                    if (material == null || material.renderQueue > (int)RenderQueue.GeometryLast)
                        material = fallback;
                    m_Slots[binding.offset + i] = (uint)AcquireRecord(material);
                }
                m_DirtySlots.Add(binding.offset, count);
            }
            m_Bindings.Add(key, binding);
            return binding;
        }

        public void Release(Binding binding)
        {
            if (binding == null || --binding.users > 0)
                return;
            m_Bindings.Remove(binding.key);
            ReleaseRecord(binding.fallback);
            int count = binding.key.count;
            for (int i = 0; i < count; i++)
                ReleaseRecord((int)m_Slots[binding.offset + i]);
            m_Ranges.Free(binding.offset, count);
        }

        int AcquireRecord(Material material)
        {
            if (!m_Records.TryGetValue(material, out Record record))
            {
                int index = m_FreeRecords.Count != 0 ? m_FreeRecords.Pop() : m_Data.Count;
                record = new Record { material = material, index = index };
                m_Records.Add(material, record);
                if (index == m_Data.Count)
                {
                    m_Data.Add(default);
                    m_ByIndex.Add(record);
                }
                else
                    m_ByIndex[index] = record;
                m_DirtyRecords.Add(index, 1);
            }
            record.users++;
            return record.index;
        }

        void ReleaseRecord(int index)
        {
            Record record = m_ByIndex[index];
            if (--record.users != 0)
                return;
            m_Records.Remove(record.material);
            m_ByIndex[index] = null;
            m_FreeRecords.Push(index);
        }

        internal static MaterialData ReadMaterial(Material material, SdfTextureColors colors, bool sampleBaseMap = true)
        {
            bool foliage = SceneSystem.FoliageMaterial(material);
            if (colors.TryGetSurface(material, out var surface))
            {
                foliage |= surface.foliage;
                float translucencyFromSurface = surface.foliage ? surface.translucency :
                    foliage && material.HasFloat("_Translucency") ? Mathf.Clamp01(material.GetFloat("_Translucency")) : 0f;
                return new MaterialData
                {
                    albedo = new Vector4(surface.diffuse.x, surface.diffuse.y, surface.diffuse.z, foliage ? 1f : 0f),
                    emission = new Vector4(surface.emission.x, surface.emission.y, surface.emission.z, translucencyFromSurface),
                    // w marks an explicit diffuse export from the hit material.
                    bounceAlbedo = new Vector4(surface.diffuse.x, surface.diffuse.y, surface.diffuse.z, 1f)
                };
            }

            Color tint = material.HasColor("_BaseColor") ? material.GetColor("_BaseColor").linear :
                material.HasColor("_Color") ? material.GetColor("_Color").linear : Color.white;
            if (material.HasFloat("_Metallic"))
                tint *= 1f - Mathf.Clamp01(material.GetFloat("_Metallic"));
            Color albedo = tint;
            if (sampleBaseMap)
            {
                Texture2D baseMap = material.HasTexture("_BaseMap") ? material.GetTexture("_BaseMap") as Texture2D : null;
                if (baseMap == null && material.HasTexture("_BaseColorMap"))
                    baseMap = material.GetTexture("_BaseColorMap") as Texture2D;
                if (baseMap == null)
                    baseMap = material.mainTexture as Texture2D;
                if (baseMap != null)
                {
                    float cutoff = material.IsKeywordEnabled("_ALPHATEST_ON") && material.HasFloat("_Cutoff") ? material.GetFloat("_Cutoff") : 0f;
                    albedo *= colors.Get(baseMap, cutoff);
                }
            }
            Color emission = material.IsKeywordEnabled("_EMISSION") && material.HasColor("_EmissionColor")
                ? material.GetColor("_EmissionColor").linear : Color.black;
            float translucency = foliage && material.HasFloat("_Translucency") ? Mathf.Clamp01(material.GetFloat("_Translucency")) : 0f;
            return new MaterialData
            {
                albedo = new Vector4(albedo.r, albedo.g, albedo.b, foliage ? 1f : 0f),
                emission = new Vector4(emission.r, emission.g, emission.b, translucency),
                bounceAlbedo = new Vector4(tint.r, tint.g, tint.b, 0f)
            };
        }

        public void Update(CommandBuffer cmd, SdfTextureColors colors, List<Material> changes, bool refreshAll)
        {
            if (refreshAll || m_ColorRevision != colors.Revision)
            {
                m_ColorRevision = colors.Revision;
                foreach (Record record in m_Records.Values)
                    m_DirtyRecords.Add(record.index, 1);
            }
            foreach (Material material in changes)
                if (!ReferenceEquals(material, null) && m_Records.TryGetValue(material, out var record))
                    m_DirtyRecords.Add(record.index, 1);

            m_DirtyRecords.Merge();
            for (int range = 0; range < m_DirtyRecords.Count; range++)
            {
                var (start, end) = m_DirtyRecords[range];
                for (int i = start; i < end; i++)
                {
                    Record record = m_ByIndex[i];
                    m_Data[i] = record != null && record.material != null ? ReadMaterial(record.material, colors) : default;
                }
            }
            EnsureBuffers();
            Upload(cmd, m_GpuRecords, m_Data, m_DirtyRecords);
            m_DirtySlots.Merge();
            Upload(cmd, m_GpuSlots, m_Slots, m_DirtySlots);
        }

        static void Upload<T>(CommandBuffer cmd, GpuBuffer gpu, List<T> data, DirtyRanges dirty) where T : struct
        {
            if (gpu.EnsureCapacity(data.Count) && data.Count > 0)
                cmd.SetBufferData(gpu.Buffer, data);
            else
                for (int range = 0; range < dirty.Count; range++)
                {
                    var (start, end) = dirty[range];
                    cmd.SetBufferData(gpu.Buffer, data, start, start, end - start);
                }
            dirty.Clear();
        }

        void EnsureBuffers()
        {
            m_GpuRecords ??= new GpuBuffer("GRRP SDF Materials", GraphicsBuffer.Target.Structured, UnsafeUtility.SizeOf<MaterialData>(), 1);
            m_GpuSlots ??= new GpuBuffer("GRRP SDF Material Slots", GraphicsBuffer.Target.Structured, sizeof(uint), 1);
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            EnsureBuffers();
            cmd.SetComputeBufferParam(shader, kernel, s_Records, m_GpuRecords.Buffer);
            cmd.SetComputeBufferParam(shader, kernel, s_Slots, m_GpuSlots.Buffer);
        }

        public void Clear()
        {
            m_Bindings.Clear();
            m_Records.Clear();
            m_Data.Clear();
            m_Slots.Clear();
            m_ByIndex.Clear();
            m_FreeRecords.Clear();
            m_Ranges.Clear();
            m_DirtyRecords.Clear();
            m_DirtySlots.Clear();
        }

        public void ReleaseRuntimeResources()
        {
            Clear();
            m_ColorRevision = -1;
            if ((m_GpuRecords != null && m_GpuRecords.Count > 1) || (m_GpuSlots != null && m_GpuSlots.Count > 1))
            {
                m_GpuRecords?.Dispose();
                m_GpuRecords = null;
                m_GpuSlots?.Dispose();
                m_GpuSlots = null;
            }
        }

        public void Dispose()
        {
            m_GpuRecords?.Dispose();
            m_GpuRecords = null;
            m_GpuSlots?.Dispose();
            m_GpuSlots = null;
        }
    }
}
