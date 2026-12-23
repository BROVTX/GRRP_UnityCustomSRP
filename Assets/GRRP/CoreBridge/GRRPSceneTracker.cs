using System;
using System.Collections.Generic;
using Unity.Collections;

namespace UnityEngine.Rendering.GRRPBridge
{
    public sealed class GRRPSceneTracker : IDisposable
    {
        ObjectDispatcher m_Dispatcher;
        readonly List<MeshRenderer> m_LodRenderers = new();

        public GRRPSceneTracker()
        {
            m_Dispatcher = new ObjectDispatcher();
            m_Dispatcher.EnableTypeTracking<MeshRenderer>(ObjectDispatcher.TypeTrackingFlags.SceneObjects);
            m_Dispatcher.EnableTypeTracking<MeshFilter>(ObjectDispatcher.TypeTrackingFlags.SceneObjects);
            m_Dispatcher.EnableTypeTracking<LODGroup>(ObjectDispatcher.TypeTrackingFlags.SceneObjects);
            m_Dispatcher.EnableTypeTracking<Material>();
            m_Dispatcher.EnableTypeTracking<Mesh>();
            m_Dispatcher.EnableTransformTracking<MeshRenderer>(ObjectDispatcher.TransformTrackingType.GlobalTRS);
        }

        public bool CollectRendererChanges(List<MeshRenderer> changed, List<EntityId> destroyed, bool fullScanPending)
        {
            var data = m_Dispatcher.GetTypeChangesAndClear<MeshRenderer>(Allocator.TempJob);
            try
            {
                if (!fullScanPending)
                    foreach (var obj in data.changed)
                        if (obj is MeshRenderer renderer)
                            changed.Add(renderer);
                foreach (var id in data.destroyedID)
                    destroyed.Add(id);
            }
            finally
            {
                data.Dispose();
            }

            var filters = m_Dispatcher.GetTypeChangesAndClear<MeshFilter>(Allocator.TempJob);
            bool rescan;
            try
            {
                if (!fullScanPending)
                    foreach (var obj in filters.changed)
                        if (obj is MeshFilter filter && filter.TryGetComponent(out MeshRenderer renderer))
                            changed.Add(renderer);
                rescan = filters.destroyedID.Length > 0;
            }
            finally
            {
                filters.Dispose();
            }

            var groups = m_Dispatcher.GetTypeChangesAndClear<LODGroup>(Allocator.TempJob, noScriptingArray: fullScanPending);
            try
            {
                if (!fullScanPending)
                    foreach (var obj in groups.changed)
                        if (obj is LODGroup group)
                        {
                            m_LodRenderers.Clear();
                            group.GetComponentsInChildren(true, m_LodRenderers);
                            changed.AddRange(m_LodRenderers);
                        }
                m_LodRenderers.Clear();
                return rescan || groups.destroyedID.Length > 0;
            }
            finally
            {
                groups.Dispose();
            }
        }

        public void CollectAssetChanges(List<EntityId> changedMaterials, List<EntityId> changedMeshes, List<EntityId> destroyedMeshes)
        {
            var materials = m_Dispatcher.GetTypeChangesAndClear<Material>(Allocator.TempJob, noScriptingArray: true);
            try
            {
                foreach (var id in materials.changedID)
                    changedMaterials.Add(id);
            }
            finally
            {
                materials.Dispose();
            }

            var meshes = m_Dispatcher.GetTypeChangesAndClear<Mesh>(Allocator.TempJob, noScriptingArray: true);
            try
            {
                foreach (var id in meshes.changedID)
                    changedMeshes.Add(id);
                foreach (var id in meshes.destroyedID)
                    destroyedMeshes.Add(id);
            }
            finally
            {
                meshes.Dispose();
            }
        }

        public void CollectTransformChanges(List<EntityId> renderers, List<Matrix4x4> localToWorld)
        {
            var data = m_Dispatcher.GetTransformChangesAndClear<MeshRenderer>(ObjectDispatcher.TransformTrackingType.GlobalTRS, Allocator.TempJob);
            try
            {
                for (int i = 0; i < data.transformedID.Length; i++)
                {
                    renderers.Add(data.transformedID[i]);
                    localToWorld.Add(data.localToWorldMatrices[i]);
                }
            }
            finally
            {
                data.Dispose();
            }
        }

        public void Dispose()
        {
            m_Dispatcher?.Dispose();
            m_Dispatcher = null;
        }
    }
}
