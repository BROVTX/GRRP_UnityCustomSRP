using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class GRRPWorld : IDisposable
    {
        readonly GRRPAsset m_Asset;
        readonly List<GameObject> m_SelectedObjects = new List<GameObject>();
        readonly List<uint> m_SelectedIndices = new List<uint>();
        GraphicsBuffer m_SelectionBuffer;
        NativeArray<uint> m_SelectionData;
        int m_LastFrame = -1;
        int m_LastNonce = -1;
        int m_Frame;

        public GeometryRegistry Geometry { get; }
        public MaterialRegistry Materials { get; }
        public SdfTextureColors SdfColors { get; } = new SdfTextureColors();
        public SceneSystem Scene { get; }
        public SkinnedMeshSystem Skinned { get; }
        public WorldPositionOffsetSystem WPO { get; }
        public TerrainSystem Terrain { get; }
        public ClusterRenderer Clusters { get; }
        public LightingSetup Lighting { get; }
        public SkySystem Sky { get; }
        public RayTracingScene RayTracing { get; }
        public int SelectionCount => m_SelectedIndices.Count;
        public int Frame => m_Frame;
        public double SceneMilliseconds { get; private set; }
        public double StreamingMilliseconds { get; private set; }

        public GRRPWorld(GRRPAsset asset)
        {
            m_Asset = asset;
            Geometry = new GeometryRegistry(asset.geometry);
            Materials = new MaterialRegistry();
            Scene = new SceneSystem(asset, Geometry, Materials);
            Skinned = new SkinnedMeshSystem(Geometry, Scene);
            WPO = new WorldPositionOffsetSystem(Geometry, Scene);
            Terrain = new TerrainSystem(asset, Materials, Scene);
            Clusters = new ClusterRenderer(asset, Geometry, Scene, Materials, Terrain);
            Lighting = new LightingSetup();
            Sky = new SkySystem();
            RayTracing = new RayTracingScene(Materials, SdfColors);
            m_SelectionData = new NativeArray<uint>(1024, Allocator.Persistent);
            m_SelectionBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1024, 4) { name = "GRRP Selection" };
        }

        public void BeginFrame(ScriptableRenderContext context, Vector3 cameraPosition)
        {
            if (m_LastFrame == Time.frameCount && m_LastNonce == GRRPPipeline.FrameNonce)
                return;
            m_LastFrame = Time.frameCount;
            m_LastNonce = GRRPPipeline.FrameNonce;
            m_Frame++;

            CommandBuffer cmd = CommandBufferPool.Get("GRRP World");
            using (new ProfilingScope(cmd, Profiling.World))
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                Scene.Update(m_Frame);
                SdfColors.Update();
                Terrain.Update(cmd, m_Frame, cameraPosition);
                GRRPInstanceBatch.SyncAll(Scene);
                Skinned.Update(cmd, m_Frame);
                WPO.Update(cmd, m_Frame, cameraPosition);
                long scene = System.Diagnostics.Stopwatch.GetTimestamp();
                SceneMilliseconds = (scene - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Geometry.Update(cmd, m_Frame);
                StreamingMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - scene) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Materials.Upload(cmd);
                Scene.Upload(cmd);
                Geometry.BeginFrame(cmd);
                Skinned.Dispatch(cmd);
                WPO.Dispatch(cmd);
                Clusters.BeginFrame(cmd);
            }
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        public void EndFrame(ScriptableRenderContext context)
        {
            CommandBuffer cmd = CommandBufferPool.Get("GRRP Feedback");
            Geometry.EndFrame(cmd);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        public void SetSelection(IReadOnlyList<GameObject> objects)
        {
            m_SelectedObjects.Clear();
            if (objects != null)
                foreach (var go in objects)
                    if (go != null)
                        m_SelectedObjects.Add(go);
        }

        public GraphicsBuffer GetSelection(out int count)
        {
            count = 0;
            if (m_SelectedObjects.Count == 0)
                return null;
            m_SelectedIndices.Clear();
            Scene.CollectGpuIndices(m_SelectedObjects, m_SelectedIndices);
            Terrain.CollectSelection(m_SelectedObjects, m_SelectedIndices);
            count = Math.Min(m_SelectedIndices.Count, m_SelectionData.Length);
            if (count == 0)
                return null;
            for (int i = 0; i < count; i++)
                m_SelectionData[i] = m_SelectedIndices[i];
            m_SelectionBuffer.SetData(m_SelectionData, 0, 0, count);
            return m_SelectionBuffer;
        }

        public void Dispose()
        {
            RayTracing.Dispose();
            SdfColors.Dispose();
            Terrain.Dispose();
            Clusters.Dispose();
            Sky.Dispose();
            Lighting.Dispose();
            WPO.Dispose();
            Skinned.Dispose();
            Scene.Dispose();
            Materials.Dispose();
            Geometry.Dispose();
            m_SelectionBuffer.Release();
            m_SelectionData.Dispose();
        }
    }
}
