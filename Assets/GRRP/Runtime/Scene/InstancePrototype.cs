using System;
using System.Collections.Generic;
using UnityEngine;

namespace GRRP
{
    // Rendering data shared by every instance of one mesh with one set of materials: the cluster
    // geometry, the material slots and the assembly. Instances only add their placement, so a
    // thousand copies of a bush cost one geometry, one material table and one assembly.
    sealed class InstancePrototype
    {
        public readonly PrototypeKey key;
        public readonly Mesh mesh;
        public readonly EntityId meshId;
        public readonly Material[] materials;
        public readonly GRRPAssembly assembly;
        public readonly bool impostor;
        public GeometryRegistry.Resource geometry;
        public SceneSystem.AssemblyType assemblyType;
        // Material slot of each submesh and their range in the instance material table; null and
        // -1 until the geometry is renderable.
        public int[] materialSlots;
        public int materialOffset = -1;
        public bool voxelFoliage;
        public bool hasWpo;
        public float voxelDistance;
        public float displacementRadius;
        // Sets of instances that use this prototype, active or waiting for the geometry.
        public readonly HashSet<InstanceSet> sets = new HashSet<InstanceSet>();
        public Queue<InstanceSet> waiting;

        public InstancePrototype(in PrototypeKey key, Mesh mesh, Material[] materials, GRRPAssembly assembly, bool impostor)
        {
            this.key = key;
            this.mesh = mesh;
            meshId = mesh.GetInstanceID();
            this.materials = materials;
            this.assembly = assembly;
            this.impostor = impostor;
        }

        public bool Ready => materialSlots != null;
    }

    // Identity of a prototype: mesh, materials in submesh order and the assembly type.
    readonly struct PrototypeKey : IEquatable<PrototypeKey>
    {
        readonly EntityId m_Mesh;
        readonly IReadOnlyList<Material> m_Materials;
        readonly EntityId m_Assembly;
        readonly int m_Hash;

        public PrototypeKey(Mesh mesh, IReadOnlyList<Material> materials, Mesh assemblyKey)
        {
            m_Mesh = mesh.GetInstanceID();
            m_Materials = materials;
            m_Assembly = assemblyKey != null ? assemblyKey.GetInstanceID() : default;
            int hash = HashCode.Combine(m_Mesh, m_Assembly);
            for (int i = 0; i < materials.Count; i++)
                hash = HashCode.Combine(hash, MaterialId(materials[i]));
            m_Hash = hash;
        }

        static EntityId MaterialId(Material material) => ReferenceEquals(material, null) ? default : material.GetInstanceID();

        public bool Equals(PrototypeKey other)
        {
            if (m_Hash != other.m_Hash || m_Mesh != other.m_Mesh || m_Assembly != other.m_Assembly)
                return false;
            if (ReferenceEquals(m_Materials, other.m_Materials))
                return true;
            if (m_Materials == null || other.m_Materials == null || m_Materials.Count != other.m_Materials.Count)
                return false;
            for (int i = 0; i < m_Materials.Count; i++)
                if (MaterialId(m_Materials[i]) != MaterialId(other.m_Materials[i]))
                    return false;
            return true;
        }

        public override bool Equals(object obj) => obj is PrototypeKey other && Equals(other);
        public override int GetHashCode() => m_Hash;
    }
}
