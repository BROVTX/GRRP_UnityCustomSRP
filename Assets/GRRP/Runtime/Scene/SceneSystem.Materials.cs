using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed partial class SceneSystem
    {
        sealed class MaterialUsers
        {
            public readonly HashSet<EntityId> fields = new();
            public readonly HashSet<InstancePrototype> prototypes = new();
            public readonly HashSet<AssemblyType> assemblies = new();
            public bool opaque, compatible, foliage;
        }

        readonly Dictionary<Material, MaterialUsers> m_MaterialUsers = new();
        readonly HashSet<Material> m_MaterialEdits = new();
        readonly HashSet<EntityId> m_InspectorTessellationEdits = new();

        internal void NotifyTessellationEdit(Material material)
        {
            if (material != null)
                m_InspectorTessellationEdits.Add(material.GetInstanceID());
        }
        readonly HashSet<EntityId> m_MaterialRendererEdits = new();
        readonly HashSet<InstancePrototype> m_MaterialPrototypeEdits = new();
        readonly HashSet<AssemblyType> m_AssemblyMaterialEdits = new();

        static bool Opaque(Material material) => material.renderQueue <= (int)RenderQueue.GeometryLast;
        internal static bool IsClusterCompatibleMaterial(Material material) => material != null && Opaque(material) && MaterialRegistry.IsCompatible(material);
        internal static bool FoliageMaterial(Material material) => material.HasFloat("_Foliage") && material.GetFloat("_Foliage") > 0.5f;

        MaterialUsers UsersOf(Material material)
        {
            if (!m_MaterialUsers.TryGetValue(material, out var users))
            {
                users = new MaterialUsers
                {
                    opaque = Opaque(material), compatible = MaterialRegistry.IsCompatible(material), foliage = FoliageMaterial(material)
                };
                m_MaterialUsers.Add(material, users);
            }
            return users;
        }

        void AddPrototypeMaterialUsers(InstancePrototype prototype)
        {
            foreach (Material material in prototype.materials)
                if (material != null)
                    UsersOf(material).prototypes.Add(prototype);
        }

        void RemovePrototypeMaterialUsers(InstancePrototype prototype)
        {
            foreach (Material material in prototype.materials)
                if (!ReferenceEquals(material, null) && m_MaterialUsers.TryGetValue(material, out var users))
                {
                    users.prototypes.Remove(prototype);
                    if (users.fields.Count == 0 && users.prototypes.Count == 0 && users.assemblies.Count == 0)
                        m_MaterialUsers.Remove(material);
                }
        }

        void IndexFieldMaterials(EntityId id, Material[] materials)
        {
            foreach (Material material in materials)
                if (material != null)
                    UsersOf(material).fields.Add(id);
        }

        void UnindexFieldMaterials(EntityId id, Material[] materials)
        {
            foreach (Material material in materials)
                if (!ReferenceEquals(material, null) && m_MaterialUsers.TryGetValue(material, out var users))
                {
                    users.fields.Remove(id);
                    if (users.fields.Count == 0 && users.prototypes.Count == 0 && users.assemblies.Count == 0)
                        m_MaterialUsers.Remove(material);
                }
        }

        void IndexAssemblyMaterials(AssemblyType assembly)
        {
            foreach (var part in assembly.parts)
                foreach (Material material in part.materials)
                    if (material != null)
                        UsersOf(material).assemblies.Add(assembly);
        }

        void UnindexAssemblyMaterials(AssemblyType assembly)
        {
            foreach (var part in assembly.parts)
                foreach (Material material in part.materials)
                    if (!ReferenceEquals(material, null) && m_MaterialUsers.TryGetValue(material, out var users))
                    {
                        users.assemblies.Remove(assembly);
                        if (users.fields.Count == 0 && users.prototypes.Count == 0 && users.assemblies.Count == 0)
                            m_MaterialUsers.Remove(material);
                    }
        }

        void OnMaterialsChanged()
        {
            m_MaterialEdits.Clear();
            m_MaterialRendererEdits.Clear();
            m_MaterialPrototypeEdits.Clear();
            m_AssemblyMaterialEdits.Clear();
            bool rayTracingChanged = false;
            bool fieldTopologyChanged = false;
            MaterialRegistry.InvalidateShaderCache();
            foreach (EntityId id in m_ChangedMaterials)
            {
                if (!(Resources.EntityIdToObject(id) is Material material) || material == null || !m_MaterialEdits.Add(material))
                    continue;
                bool shadowsChanged = m_Materials.Refresh(material);
                if (!m_MaterialUsers.TryGetValue(material, out var users))
                    continue;

                bool opaque = Opaque(material);
                bool compatible = MaterialRegistry.IsCompatible(material);
                bool foliage = FoliageMaterial(material);
                bool routing = opaque != users.opaque || compatible != users.compatible;
                bool foliageChanged = foliage != users.foliage;
                fieldTopologyChanged |= routing || foliageChanged;
                users.opaque = opaque;
                users.compatible = compatible;
                users.foliage = foliage;
                m_FieldMaterialChanges.Add(material);
                rayTracingChanged = true;

                if (shadowsChanged || foliageChanged)
                    m_AssemblyMaterialEdits.UnionWith(users.assemblies);
                if (routing)
                    m_MaterialRendererEdits.UnionWith(users.fields);
                foreach (InstancePrototype prototype in users.prototypes)
                {
                    m_MaterialPrototypeEdits.Add(prototype);
                    if (shadowsChanged)
                        foreach (var set in prototype.sets)
                            InvalidateShadows(set);
                    if (!routing)
                        continue;
                    foreach (var set in prototype.sets)
                        if (!set.IsBatch)
                            m_MaterialRendererEdits.Add(set.id);
                }
            }

            foreach (InstancePrototype prototype in m_MaterialPrototypeEdits)
                RefreshPrototypeMaterials(prototype);

            foreach (AssemblyType assembly in m_AssemblyMaterialEdits)
                RefreshAssemblyMaterials(assembly);

            foreach (EntityId id in m_MaterialRendererEdits)
                if (Resources.EntityIdToObject(id) is MeshRenderer renderer && renderer != null)
                    Evaluate(renderer);

            if (fieldTopologyChanged)
                InvalidateFieldTopology();
            if (rayTracingChanged)
                RayTracingVersion++;
        }
    }
}
