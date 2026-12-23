using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public sealed class GRRPPipeline : RenderPipeline
    {
        public const string ShaderTag = "GRRP";

        public static GRRPPipeline Current { get; private set; }
        internal static int FrameNonce { get; private set; }

        public static void AdvanceFrame() => FrameNonce++;
        public static event Action<GRRPPipeline> Created;

        readonly GRRPAsset m_Asset;
        GRRPWorld m_World;
        IReadOnlyList<GameObject> m_PendingSelection;
        readonly Dictionary<Camera, CameraRenderer> m_Cameras = new Dictionary<Camera, CameraRenderer>();
        readonly List<Camera> m_StaleCameras = new List<Camera>();
        VolumeStack m_DefaultStack;
        VolumeStack m_MainStack;

        public GRRPPipeline(GRRPAsset asset)
        {
            m_Asset = asset;
            GraphicsSettings.lightsUseLinearIntensity = true;
            GraphicsSettings.lightsUseColorTemperature = true;
            GraphicsSettings.useScriptableRenderPipelineBatching = true;
            NativeRaster.Initialize();
            NativeRayTracing.Initialize();
            if (!VolumeManager.instance.isInitialized)
                VolumeManager.instance.Initialize(asset.defaultVolumeProfile);
            Current = this;
            Created?.Invoke(this);
        }

        public GRRPAsset Asset => m_Asset;
        internal GRRPWorld ExistingWorld => m_World;
        internal GRRPWorld World
        {
            get
            {
                if (m_World == null)
                {
                    m_World = new GRRPWorld(m_Asset);
                    if (m_PendingSelection != null)
                        m_World.SetSelection(m_PendingSelection);
                    m_PendingSelection = null;
                }
                return m_World;
            }
        }

        public NativeRasterState NativeState => NativeRaster.State;
        public string NativeMessage => NativeRaster.Message;
        public bool UsingMeshShaders => m_World != null && m_World.Clusters.UseNative;
        public int InstanceCount => m_World?.Scene.ActiveCount ?? 0;
        public int PendingInstanceCount => m_World?.Scene.PendingCount ?? 0;
        public int GeometryResourceCount => m_World?.Geometry.ResourceCount ?? 0;
        public int ResidentPages => m_World?.Geometry.ResidentSlots ?? 0;
        public int PageCapacity => m_World?.Geometry.SlotCount ?? 0;
        public int PendingPageLoads => m_World?.Geometry.PendingLoads ?? 0;
        public bool Streaming => m_World != null && m_World.Geometry.Streaming;
#if UNITY_EDITOR
        internal bool EditorViewHasPendingWork
        {
            get
            {
                if (m_World != null && (m_World.Scene.HasPendingRegistration || m_World.Terrain.HasPendingVegetation))
                    return true;
                foreach (var pair in m_Cameras)
                    if (pair.Key != null && pair.Key.cameraType == CameraType.SceneView && pair.Value.SceneTracing.HasPendingClipmaps)
                        return true;
                return false;
            }
        }
#endif
        public long GeometryPoolBytes => (long)PageCapacity * GeometryFormat.PageSize;
        public long GeometryResidentBytes => (long)ResidentPages * GeometryFormat.PageSize;
        public long GraphicsDriverBytes => UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver();

        public long VirtualShadowBytes
        {
            get
            {
                long total = 0;
                foreach (var renderer in m_Cameras.Values)
                {
                    VirtualShadowMap vsm = renderer.Shadows.Virtual;
                    if (vsm != null && vsm.Pool != null)
                        total += (long)vsm.PoolPages * VirtualShadowMap.PageSize * VirtualShadowMap.PageSize * 4;
                }
                return total;
            }
        }
        public int ActiveMaterialCount => m_World?.Materials.ActiveSlots.Count ?? 0;

        public void SetSelection(IReadOnlyList<GameObject> objects)
        {
            if (m_World != null)
                m_World.SetSelection(objects);
            else
                m_PendingSelection = objects;
        }

        public void RescanScene() => m_World?.Scene.RequestFullScan();

        public void ReevaluateMesh(Mesh mesh) => m_World?.Scene.ReevaluateMesh(mesh);

        public GameObject PickInstance(uint code)
        {
            if ((code & TerrainSystem.TerrainPickBit) != 0)
                return World.Terrain.GetTerrainObject((int)(code & ~TerrainSystem.TerrainPickBit));
            return World.Scene.GetGameObject((int)code);
        }

        public void InvalidateTerrain() => m_World?.Terrain.Invalidate();

        public void RestoreTerrainRendering() => m_World?.Terrain.RestoreUnityRendering();

        internal CameraRenderer GetCameraRenderer(Camera camera) => camera != null && m_Cameras.TryGetValue(camera, out CameraRenderer renderer) ? renderer : null;

        public bool TryGetCameraVisibility(Camera camera, out RenderTexture instanceMap)
        {
            instanceMap = null;
            if (camera == null || !m_Cameras.TryGetValue(camera, out CameraRenderer renderer))
                return false;
            instanceMap = renderer.InstanceMap;
            return instanceMap != null;
        }

        readonly StatisticsCollector m_Statistics = new StatisticsCollector();
        Camera m_StatisticsCamera;
        double m_StatisticsGameTime = double.NegativeInfinity;
        int m_StatisticsFrame = -1;
        int m_StatisticsCountedFrame = -1;
        double m_StatisticsLastFrame = -1.0;
        double m_StatisticsFrameTime;
        int m_StatisticsFrames;
        double m_StatisticsTime;

        // Values of the RenderStatistics overlay, shared by all cameras and the editor preview.
        internal StatisticsCollector Statistics => m_Statistics;

        // The camera scene statistics describe: a Game camera drawing to the screen, else any Game
        // camera, else the Scene view when no Game camera rendered recently.
        void SelectStatisticsCamera(List<Camera> cameras)
        {
            Camera game = null;
            foreach (Camera camera in cameras)
            {
                if (camera == null || camera.cameraType != CameraType.Game)
                    continue;
                if (camera.targetTexture == null)
                {
                    game = camera;
                    break;
                }
                game ??= camera;
            }
            if (game != null)
            {
                m_StatisticsCamera = game;
                m_StatisticsGameTime = Time.realtimeSinceStartupAsDouble;
                return;
            }
            bool recentGame = m_StatisticsCamera != null && m_StatisticsCamera.cameraType == CameraType.Game && Time.realtimeSinceStartupAsDouble - m_StatisticsGameTime < 0.5;
            if (recentGame)
                return;
            foreach (Camera camera in cameras)
                if (camera != null && camera.cameraType == CameraType.SceneView)
                {
                    m_StatisticsCamera = camera;
                    return;
                }
        }

        // Outside play mode views repaint only on demand; longer gaps are idle time, not frames.
        const double kIdleFrameGap = 0.25;

        // Accumulates frame times for frame rate statistics. In play mode a frame is a player loop
        // frame, whatever number of cameras render in it. Outside play mode the frame count does
        // not advance, so the time between repaints of the statistics camera is the frame time
        // unless its view was idle.
        void CountStatisticsFrame(List<Camera> cameras)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            double frameTime;
            if (Application.isPlaying)
            {
                if (Time.frameCount == m_StatisticsCountedFrame)
                    return;
                m_StatisticsCountedFrame = Time.frameCount;
                frameTime = Time.unscaledDeltaTime;
            }
            else
            {
                if (m_StatisticsCamera == null || !cameras.Contains(m_StatisticsCamera))
                    return;
                frameTime = m_StatisticsLastFrame >= 0.0 ? now - m_StatisticsLastFrame : double.MaxValue;
                m_StatisticsLastFrame = now;
                if (frameTime > kIdleFrameGap)
                    return;
            }
            m_StatisticsFrameTime += frameTime;
            m_StatisticsFrames++;
        }

        // Samples once per frame in play mode and at most ten times a second outside it.
        void SampleStatistics()
        {
            if (!m_Statistics.HasRequests)
                return;
            double now = Time.realtimeSinceStartupAsDouble;
            bool due = Application.isPlaying ? Time.frameCount != m_StatisticsFrame : now - m_StatisticsTime > 0.1;
            if (!due)
                return;
            m_StatisticsFrame = Time.frameCount;
            m_StatisticsTime = now;
            float frameTime = m_StatisticsFrames > 0 ? (float)(m_StatisticsFrameTime / m_StatisticsFrames) : float.NaN;
            m_Statistics.Sample(this, GetCameraRenderer(m_StatisticsCamera), frameTime);
            m_StatisticsFrameTime = 0.0;
            m_StatisticsFrames = 0;
        }

        protected override void Render(ScriptableRenderContext context, List<Camera> cameras)
        {
            BeginContextRendering(context, cameras);
            Camera vegetationCamera = null;
            foreach (Camera camera in cameras)
            {
                if (camera == null || camera.cameraType == CameraType.Preview)
                    continue;
                vegetationCamera ??= camera;
                if (camera.cameraType == CameraType.Game && camera.targetTexture == null)
                {
                    vegetationCamera = camera;
                    break;
                }
            }
            bool previewOnly = vegetationCamera == null;
            if (!previewOnly)
            {
                AdvanceFrame();
                World.BeginFrame(context, vegetationCamera.transform.position);
                SelectStatisticsCamera(cameras);
                CountStatisticsFrame(cameras);
            }

            foreach (Camera camera in cameras)
            {
                if (camera == null)
                    continue;
                BeginCameraRendering(context, camera);
                UpdateVolumes(camera);
                if (!m_Cameras.TryGetValue(camera, out CameraRenderer renderer))
                {
                    renderer = new CameraRenderer(m_Asset, camera);
                    m_Cameras.Add(camera, renderer);
                }
                try
                {
                    renderer.Render(context, previewOnly ? null : World, previewOnly ? null : m_Statistics, camera == m_StatisticsCamera);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
                context.Submit();
                EndCameraRendering(context, camera);
            }

            if (!previewOnly)
            {
                World.EndFrame(context);
                SampleStatistics();
            }
            context.Submit();
            CleanupCameras();
            EndContextRendering(context, cameras);
        }

        void UpdateVolumes(Camera camera)
        {
            VolumeManager volumes = VolumeManager.instance;
            if (m_Asset.defaultVolumeProfile != null && volumes.globalDefaultProfile != m_Asset.defaultVolumeProfile)
                volumes.SetGlobalDefaultProfile(m_Asset.defaultVolumeProfile);

            m_MainStack ??= volumes.stack;
            if (camera.cameraType == CameraType.Preview)
            {
                m_DefaultStack ??= volumes.CreateStack();
                volumes.Update(m_DefaultStack, camera.transform, 0);
                volumes.stack = m_DefaultStack;
                return;
            }
            volumes.stack = m_MainStack;
            volumes.Update(camera.transform, -1);
        }

        const double kIdleCameraEditTimeout = 10.0;
        const double kIdleCameraPlayTimeout = 4.0;
        const double kIdleCrossModeEditTimeout = 10.0;
        const double kIdleCrossModePlayTimeout = 3.0;

        internal void ReleaseCameraRenderers()
        {
            NativeDlssRayReconstruction.ReleaseAllViewports(flushRenderThread: true);
            foreach (var renderer in m_Cameras.Values)
                renderer.Dispose();
            m_Cameras.Clear();
            m_StatisticsCamera = null;
        }

        void CleanupCameras()
        {
            if (m_Cameras.Count == 0)
                return;

            double now = Time.realtimeSinceStartupAsDouble;
            bool playing = Application.isPlaying;
            bool multiple = m_Cameras.Count > 1;
            m_StaleCameras.Clear();
            foreach (var pair in m_Cameras)
            {
                Camera camera = pair.Key;
                if (camera == null)
                {
                    m_StaleCameras.Add(camera);
                    continue;
                }
                double idle = now - pair.Value.LastRenderTime;
                CameraType type = camera.cameraType;
                bool evict = (type == CameraType.Preview && idle > 2.0) ||
                    (!playing && type == CameraType.Game && idle > kIdleCrossModeEditTimeout) ||
                    (playing && type == CameraType.SceneView && idle > kIdleCrossModePlayTimeout) ||
                    (multiple && camera != m_StatisticsCamera && idle > (playing ? kIdleCameraPlayTimeout : kIdleCameraEditTimeout));
                if (evict)
                    m_StaleCameras.Add(camera);
            }
            foreach (var camera in m_StaleCameras)
            {
                if (camera == m_StatisticsCamera)
                    m_StatisticsCamera = null;
                m_Cameras[camera].Dispose();
                m_Cameras.Remove(camera);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (Current == this)
                Current = null;
            foreach (var renderer in m_Cameras.Values)
                renderer.Dispose();
            m_Cameras.Clear();
            NativeDlssRayReconstruction.ReleaseAllViewports(flushRenderThread: false);
            m_Statistics.Dispose();
            m_World?.Dispose();
            NativeRayTracing.ReleaseScene(flushRenderThread: false);
            if (m_DefaultStack != null)
            {
                if (m_MainStack != null)
                    VolumeManager.instance.stack = m_MainStack;
                VolumeManager.instance.DestroyStack(m_DefaultStack);
                m_DefaultStack = null;
            }
            VolumeManager.instance.Deinitialize();
            base.Dispose(disposing);
        }
    }
}
