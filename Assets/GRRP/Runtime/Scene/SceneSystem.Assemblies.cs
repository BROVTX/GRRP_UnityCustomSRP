using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace GRRP
{
    sealed partial class SceneSystem
    {
        // Placement table of an assembly, shared by every prototype whose assembly has the same
        // first part mesh.
        internal sealed class AssemblyType
        {
            public Mesh key;
            public GRRPAssembly.Part[] parts;
            public int index = -1;
            public int refCount;
            public GeometryRegistry.Resource[] resources;
            public int[][] materialSlots;
            public int[] materialOffsets;
            public int placementStart = -1;
            public int placementCount;
            public int partStart = -1;
            public bool ready;
            public float displacementRadius;
            public float[] partScales;
            public readonly HashSet<InstancePrototype> owners = new();
        }

        static Mesh AssemblyKey(GRRPAssembly assembly) => assembly != null && assembly.IsValid ? assembly.parts[0].mesh : null;

        AssemblyType AcquireAssembly(GRRPAssembly assembly)
        {
            Mesh key = AssemblyKey(assembly);
            if (key == null)
                return null;
            if (m_AssemblyTypes.TryGetValue(key, out AssemblyType type))
            {
                type.refCount++;
                return type;
            }
            type = new AssemblyType { key = key, parts = (GRRPAssembly.Part[])assembly.parts.Clone(), refCount = 1 };
            type.index = m_FreeTypeIds.Count > 0 ? m_FreeTypeIds.Pop() : m_TypesById.Count;
            if (type.index == m_TypesById.Count)
                m_TypesById.Add(type);
            else
                m_TypesById[type.index] = type;
            if (m_TypeData.Length <= type.index)
                m_TypeData.Resize(type.index + 1, NativeArrayOptions.ClearMemory);

            int partCount = assembly.parts.Length;
            type.partScales = new float[partCount];
            type.placementCount = assembly.placements.Length;
            type.placementStart = m_PlacementRanges.Allocate(type.placementCount);
            type.partStart = m_PartRanges.Allocate(partCount);
            if (m_PlacementData.Length < type.placementStart + type.placementCount)
                m_PlacementData.Resize(type.placementStart + type.placementCount, NativeArrayOptions.ClearMemory);
            if (m_PartData.Length < type.partStart + partCount)
                m_PartData.Resize(type.partStart + partCount, NativeArrayOptions.ClearMemory);
            for (int p = 0; p < partCount; p++)
            {
                GRRPAssembly.Part part = assembly.parts[p];
                for (int i = 0; i < part.placementCount; i++)
                {
                    Matrix4x4 m = assembly.placements[part.placementStart + i];
                    float scale = Mathf.Max(((Vector3)m.GetColumn(0)).magnitude,
                        Mathf.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
                    type.partScales[p] = Mathf.Max(type.partScales[p], scale);
                    m_PlacementData[type.placementStart + part.placementStart + i] = new GpuAssemblyPlacement { row0 = m.GetRow(0), row1 = m.GetRow(1), row2 = m.GetRow(2), part = (uint)p };
                }
            }
            m_DirtyPlacements.Add(type.placementStart, type.placementCount);
            type.resources = new GeometryRegistry.Resource[partCount];
            type.materialSlots = new int[partCount][];
            type.materialOffsets = new int[partCount];
            m_AssemblyTypes.Add(key, type);
            IndexAssemblyMaterials(type);
            WriteType(type);
            TryCompleteAssembly(type);
            return type;
        }

        void TryCompleteAssembly(AssemblyType type)
        {
            if (type.ready)
                return;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            bool ready = true;
            for (int p = 0; p < type.resources.Length; p++)
            {
                GRRPAssembly.Part part = type.parts[p];
                if (type.resources[p] == null)
                {
                    bool compatible = true;
                    foreach (var material in part.materials)
                        compatible &= MaterialRegistry.IsCompatible(material);
                    if (!compatible)
                        return;
                    if (catalog == null || !catalog.TryGet(part.mesh, out GeometryCatalog.Entry entry))
                    {
                        GeometryMissing?.Invoke(part.mesh, part.materials);
                        ready = false;
                        continue;
                    }
                    type.resources[p] = m_Geometry.Acquire(part.mesh, catalog.GetPath(entry));
                }
                ready &= type.resources[p].IsRenderable;
            }
            if (!ready)
                return;

            for (int p = 0; p < type.resources.Length; p++)
            {
                GRRPAssembly.Part part = type.parts[p];
                int submeshes = Math.Max(1, type.resources[p].SubmeshCount);
                var slots = new int[submeshes];
                for (int i = 0; i < submeshes; i++)
                    slots[i] = m_Materials.Acquire(part.materials[Math.Min(i, part.materials.Length - 1)]);
                int offset = m_MaterialRanges.Allocate(submeshes);
                if (m_MaterialData.Length < offset + submeshes)
                    m_MaterialData.Resize(offset + submeshes, NativeArrayOptions.ClearMemory);
                for (int i = 0; i < submeshes; i++)
                    m_MaterialData[offset + i] = (uint)Math.Max(0, slots[i]);
                m_DirtyMaterials.Add(offset, submeshes);
                type.materialSlots[p] = slots;
                type.materialOffsets[p] = offset;
                m_PartData[type.partStart + p] = new GpuAssemblyPart { meshIndex = (uint)type.resources[p].meshIndex, materialOffset = (uint)offset };
            }
            m_DirtyParts.Add(type.partStart, type.resources.Length);
            type.ready = true;
            WriteType(type);
            RefreshAssemblyMaterials(type);
        }

        void RefreshAssemblyMaterials(AssemblyType type)
        {
            if (!type.ready)
                return;
            float oldRadius = type.displacementRadius;
            type.displacementRadius = 0f;
            for (int part = 0; part < type.parts.Length; part++)
            {
                uint flags = 0u;
                float radius = 0f;
                foreach (int slot in type.materialSlots[part])
                {
                    radius = Mathf.Max(radius, m_Materials.Tessellation.Radius(slot));
                    if (m_Materials.IsFoliage(m_Materials.GetMaterial(slot), out _))
                        flags |= GpuFlags.InstanceFoliage;
                }
                if (radius > 0f)
                    type.displacementRadius = Mathf.Max(type.displacementRadius, radius * type.partScales[part] * 1.732051f);
                int index = type.partStart + part;
                GpuAssemblyPart data = m_PartData[index];
                uint encodedRadius = unchecked((uint)BitConverter.SingleToInt32Bits(radius));
                if (data.flags != flags || data.padding != encodedRadius)
                {
                    data.flags = flags;
                    data.padding = encodedRadius;
                    m_PartData[index] = data;
                    m_DirtyParts.Add(index, 1);
                }
            }
            foreach (var prototype in type.owners)
                foreach (var set in prototype.sets)
                    if (set.active)
                    {
                        if (type.displacementRadius != oldRadius)
                            WriteSet(set);
                        else
                            InvalidateShadows(set);
                    }
        }

        void WriteType(AssemblyType type)
        {
            m_TypeData[type.index] = new GpuAssemblyType
            {
                placementStart = (uint)type.placementStart,
                placementCount = (uint)type.placementCount,
                partStart = (uint)type.partStart,
                ready = type.ready ? 1u : 0u
            };
            m_DirtyTypes.Add(type.index, 1);
        }

        void ReleaseAssembly(AssemblyType type)
        {
            if (type == null || --type.refCount > 0)
                return;
            UnindexAssemblyMaterials(type);
            for (int p = 0; p < type.resources.Length; p++)
            {
                if (type.materialSlots[p] != null)
                {
                    foreach (int slot in type.materialSlots[p])
                        m_Materials.ReleaseSlot(slot);
                    m_MaterialRanges.Free(type.materialOffsets[p], type.materialSlots[p].Length);
                }
                if (type.resources[p] != null)
                    m_Geometry.Release(type.resources[p]);
            }
            m_PlacementRanges.Free(type.placementStart, type.placementCount);
            m_PartRanges.Free(type.partStart, type.resources.Length);
            type.ready = false;
            type.placementCount = 0;
            WriteType(type);
            m_AssemblyTypes.Remove(type.key);
            m_TypesById[type.index] = null;
            m_FreeTypeIds.Push(type.index);
        }
    }
}
