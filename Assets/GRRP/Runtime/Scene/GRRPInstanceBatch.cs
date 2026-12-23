using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace GRRP
{
    // Many copies of one mesh drawn as GRRP cluster instances, without a GameObject per copy: the
    // GRRP counterpart of indirect instancing. The batch keeps its placements and registers them
    // with the pipeline by itself, including after the pipeline is recreated. Dispose it to stop
    // drawing. Copies share the geometry and material table of their prototype, so adding or
    // removing a batch costs one write of its placements.
    //
    //   var batch = new GRRPInstanceBatch(gameObject, mesh, materials, matrices);
    //   ...
    //   batch.Dispose();
    public sealed class GRRPInstanceBatch : IDisposable
    {
        static readonly List<GRRPInstanceBatch> s_Live = new List<GRRPInstanceBatch>();

        readonly GameObject m_Owner;
        readonly Mesh m_Mesh;
        readonly Material[] m_Materials;
        readonly bool m_CastShadows;
        NativeArray<Matrix4x4> m_Matrices;
        SceneSystem m_Scene;
        InstanceSet m_Set;
        int m_Epoch;
        bool m_Dirty = true;

        // owner provides the layer, the static flag and the selection target of the copies;
        // matrices are their object to world placements and are copied.
        public GRRPInstanceBatch(GameObject owner, Mesh mesh, Material[] materials, IReadOnlyList<Matrix4x4> matrices, bool castShadows = true)
        {
            m_Owner = owner != null ? owner : throw new ArgumentNullException(nameof(owner));
            m_Mesh = mesh != null ? mesh : throw new ArgumentNullException(nameof(mesh));
            m_Materials = materials != null && materials.Length > 0 ? (Material[])materials.Clone() : throw new ArgumentException("A batch needs materials.", nameof(materials));
            m_CastShadows = castShadows;
            SetMatrices(matrices);
            s_Live.Add(this);
        }

        public Mesh Mesh => m_Mesh;
        public int Count => m_Matrices.IsCreated ? m_Matrices.Length : 0;
        // Whether the copies render as clusters. False while the geometry is not baked or loading,
        // or when the materials are not GRRP compatible.
        public bool IsRendered => m_Set != null && m_Set.active;

        // Replaces the placements of every copy.
        public void SetMatrices(IReadOnlyList<Matrix4x4> matrices)
        {
            if (matrices == null)
                throw new ArgumentNullException(nameof(matrices));
            if (m_Matrices.IsCreated)
                m_Matrices.Dispose();
            m_Matrices = new NativeArray<Matrix4x4>(matrices.Count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < matrices.Count; i++)
                m_Matrices[i] = matrices[i];
            m_Dirty = true;
        }

        public void Dispose()
        {
            if (!s_Live.Remove(this))
                return;
            Detach();
            if (m_Matrices.IsCreated)
                m_Matrices.Dispose();
        }

        // Registers every live batch with scene; called once per frame by the pipeline before the
        // scene upload.
        internal static void SyncAll(SceneSystem scene)
        {
            for (int i = s_Live.Count - 1; i >= 0; i--)
            {
                GRRPInstanceBatch batch = s_Live[i];
                if (batch.m_Owner == null)
                    batch.Dispose();
                else
                    batch.Sync(scene);
            }
        }

        void Sync(SceneSystem scene)
        {
            int version = scene.BatchVersion(m_Mesh);
            if (!m_Dirty && m_Scene == scene && m_Epoch == version)
                return;
            Detach();
            m_Scene = scene;
            m_Epoch = version;
            m_Dirty = false;
            if (Count > 0)
                m_Set = scene.AddBatch(m_Owner, m_Mesh, m_Materials, m_Matrices, m_CastShadows);
        }

        void Detach()
        {
            if (m_Set != null && m_Scene != null && !m_Scene.IsDisposed)
                m_Scene.RemoveBatch(m_Set);
            m_Set = null;
        }
    }
}
