using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Scene representations rays can be traced against. Effects request what they need each frame.
    [Flags]
    enum SceneTracingFeatures
    {
        None = 0,
        // Depth hierarchy of the camera for screen space ray marching.
        Screen = 1,
        // Lit color of the previous frame, the radiance of screen hits.
        ScreenHistory = 2,
        // Mesh distance fields and global distance field clipmaps (software tracing).
        DistanceFields = 4,
        // Hardware ray tracing acceleration structure (proxies or direct source meshes).
        RayTracing = 8
    }

    // Scene tracing service of one camera, shared by every effect that casts rays (GI,
    // reflections, ray traced shadows, path tracing and custom effects). Effects declare their
    // needs in CameraEffect.RequestSceneTracing; the camera then prepares each representation once
    // and effects bind them with Bind or TryBindRayTracing. The HLSL side is SceneTracing.hlsl /
    // RayTracing.hlsl.
    sealed class SceneTracing : IDisposable
    {
        static readonly int s_Params = Shader.PropertyToID("_GRRPSceneTraceParams");
        static readonly int s_Flags = Shader.PropertyToID("_GRRPSceneTraceFlags");
        static readonly int s_PixelFootprint = Shader.PropertyToID("_GRRPPixelFootprint");
        static readonly int s_HistoryColor = Shader.PropertyToID("_GRRPScreenHistoryColor");
        static readonly int s_HistoryViewProj = Shader.PropertyToID("_GRRPScreenHistoryViewProj");
        static readonly int s_HistoryValid = Shader.PropertyToID("_GRRPScreenHistoryValid");
        static readonly ProfilingSampler s_Capture = new ProfilingSampler("GRRP Scene Tracing Screen History");

        readonly MeshDistanceField m_Fields = new MeshDistanceField();
        readonly GlobalDistanceField m_Clipmaps = new GlobalDistanceField();
        readonly ScreenDepthHierarchy m_ScreenDepth = new ScreenDepthHierarchy();
        SceneTracingFeatures m_Requested, m_Prepared, m_Fallback;
        float m_FieldRadius, m_FallbackRadius;
        RenderTexture m_History;
        Matrix4x4 m_HistoryViewProj;
        bool m_HistoryValid;
        uint m_HistoryFrame;
        const int kIdleDistanceFieldReleaseFrames = 30;
        int m_DistanceFieldIdleFrames;
        Vector2 m_PixelFootprint;

        // CPU time of the last distance field update, for statistics.
        internal static double FieldMilliseconds { get; private set; }
        internal static double ClipmapMilliseconds { get; private set; }
        internal static int FieldSurfaces { get; private set; }

        internal bool HasPendingClipmaps => m_Clipmaps.HasPendingPages;
        public SceneTracingFeatures Prepared => m_Prepared;
        public RayTracingScene RayTracing { get; private set; }
        public bool RayTracingReady => (m_Prepared & SceneTracingFeatures.RayTracing) != 0 && RayTracing != null && RayTracing.Ready;
        public bool DistanceFieldsReady => (m_Prepared & SceneTracingFeatures.DistanceFields) != 0;
        public bool ScreenReady => (m_Prepared & SceneTracingFeatures.Screen) != 0;
        internal Texture ScreenDepthTexture => m_ScreenDepth.HierarchyTexture;
        internal int ScreenDepthLevels => m_ScreenDepth.LevelCount;
        public bool SupportsRefit => RayTracingReady && RayTracing.SupportsRefit;
        public Vector2 PixelFootprint => m_PixelFootprint;
        // Number of mesh field tree nodes, zero when the distance fields are not prepared.
        public int FieldNodeCount => DistanceFieldsReady ? m_Fields.NodeCount : 0;

        // Asks for features this frame. radius is the distance from the camera the distance fields
        // must cover; the largest request wins.
        public void Request(SceneTracingFeatures features, float radius = 0f)
        {
            m_Requested |= features;
            if ((features & SceneTracingFeatures.DistanceFields) != 0)
                m_FieldRadius = Mathf.Max(m_FieldRadius, radius);
        }

        // Asks for the ray tracing scene, and for fallback features in case it cannot be prepared
        // this frame (unsupported device, no geometries ready yet).
        public void RequestRayTracing(SceneTracingFeatures fallback, float fallbackRadius = 0f)
        {
            m_Requested |= SceneTracingFeatures.RayTracing;
            m_Fallback |= fallback;
            if ((fallback & SceneTracingFeatures.DistanceFields) != 0)
                m_FallbackRadius = Mathf.Max(m_FallbackRadius, fallbackRadius);
        }

        internal void BeginFrame()
        {
            m_Requested = SceneTracingFeatures.None;
            m_Fallback = SceneTracingFeatures.None;
            m_FieldRadius = m_FallbackRadius = 0f;
        }

        // Prepares the requested features. Call after the depth buffer is complete and before
        // the effects that trace.
        internal void Prepare(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            m_Prepared = SceneTracingFeatures.None;
            RayTracing = null;
            Camera camera = renderer.Camera;
            float footprint = 2f / (Mathf.Max(RayTracingScene.MinProjectionScale, Mathf.Abs(camera.projectionMatrix.m11)) * renderer.Height);
            m_PixelFootprint = camera.orthographic ? new Vector2(0f, 2f * camera.orthographicSize / renderer.Height) : new Vector2(footprint, 0f);

            if ((m_Requested & SceneTracingFeatures.RayTracing) != 0 && RayTracingScene.Supported &&
                world.RayTracing.Prepare(cmd, world.Scene, world.Skinned, renderer.Asset.RayTracing, world.Frame))
            {
                RayTracing = world.RayTracing;
                m_Prepared |= SceneTracingFeatures.RayTracing;
            }
            else if (m_Fallback != SceneTracingFeatures.None)
                Request(m_Fallback, m_FallbackRadius);

            if ((m_Requested & SceneTracingFeatures.DistanceFields) != 0)
            {
                m_DistanceFieldIdleFrames = 0;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                bool changed = m_Fields.Prepare(cmd, world.Scene, camera, m_FieldRadius, GlobalDistanceField.OuterPageSize(m_FieldRadius), world.SdfColors, world.Frame,
                    world.Scene.HasPendingRegistration || world.Terrain.HasPendingVegetation, renderer.Asset.geometry.SdfBulkUpdateInterval);
                long fields = System.Diagnostics.Stopwatch.GetTimestamp();
                m_Clipmaps.Prepare(cmd, m_Fields, camera.transform.position, m_FieldRadius, changed, renderer.Asset.geometry);
                long clipmaps = System.Diagnostics.Stopwatch.GetTimestamp();
                FieldMilliseconds = (fields - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                ClipmapMilliseconds = (clipmaps - fields) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                FieldSurfaces = m_Fields.SurfaceCount;
                m_Prepared |= SceneTracingFeatures.DistanceFields;
            }
            else
            {
                m_Clipmaps.Disable();
                if (++m_DistanceFieldIdleFrames >= kIdleDistanceFieldReleaseFrames || (m_Requested & SceneTracingFeatures.RayTracing) != 0)
                    m_Fields.ReleaseRuntimeResources();
            }

            bool screen = (m_Requested & SceneTracingFeatures.Screen) != 0;
            m_ScreenDepth.Prepare(cmd, renderer, screen);
            if (screen)
                m_Prepared |= SceneTracingFeatures.Screen;

            if ((m_Requested & SceneTracingFeatures.ScreenHistory) != 0)
            {
                m_Prepared |= SceneTracingFeatures.ScreenHistory;
                // Reprojection covers camera motion, also across frames this camera skipped (editor
                // views repaint on demand); only another resolution or a camera cut invalidates it.
                if (m_History == null || m_History.width != renderer.Width || m_History.height != renderer.Height ||
                    !renderer.ValidHistory)
                    m_HistoryValid = false;
            }
            else
            {
                CameraRenderer.Release(ref m_History);
                m_HistoryValid = false;
            }
        }

        // Keeps the lit image of this frame as the screen history of the next one. Called by the
        // camera after deferred lighting.
        internal void CaptureLighting(CommandBuffer cmd, CameraRenderer renderer, RenderTexture color, Matrix4x4 viewProj)
        {
            if ((m_Prepared & SceneTracingFeatures.ScreenHistory) == 0)
                return;
            using (new ProfilingScope(cmd, s_Capture))
            {
                if (m_History == null || m_History.width != renderer.Width || m_History.height != renderer.Height ||
                    m_History.graphicsFormat != color.graphicsFormat)
                {
                    CameraRenderer.Release(ref m_History);
                    m_History = CameraRenderer.Create("GRRP Scene Tracing Screen History", renderer.Width, renderer.Height,
                        color.graphicsFormat, false);
                }
                cmd.CopyTexture(color, 0, 0, 0, 0, renderer.Width, renderer.Height, m_History, 0, 0, 0, 0);
            }
            m_HistoryViewProj = viewProj;
            m_HistoryFrame = renderer.FrameIndex;
            m_HistoryValid = true;
        }

        // Lightweight binding for pure hardware ray tracing shaders (RayTracing.hlsl) that do not
        // declare distance field or screen history resources (shadows, local lights, path tracing).
        public bool TryBindRayTracing(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            if (!RayTracingReady || shader == null || kernel < 0)
                return false;
            cmd.SetComputeVectorParam(shader, s_PixelFootprint, m_PixelFootprint);
            return RayTracing.TryBind(cmd, shader, kernel);
        }

        // Seamless unified dispatch & Native DXR 1.2 BVH refit facade (zero backend branching at call sites).
        public void MarkGeometryUpdatable(Mesh mesh) => RayTracing?.MarkGeometryUpdatable(mesh);

        public bool RefitGeometry(CommandBuffer cmd, Mesh mesh, GraphicsBuffer dynamicVertexBuffer, int vertexByteOffset = 0, int vertexStride = RayTracingScene.PositionStrideBytes) =>
            RayTracingReady && RayTracing.RefitGeometry(cmd, mesh, dynamicVertexBuffer, vertexByteOffset, vertexStride);

        public bool RefitGeometry(CommandBuffer cmd, Mesh mesh, Vector3[] updatedPositions) =>
            RayTracingReady && RayTracing.RefitGeometry(cmd, mesh, updatedPositions);

        public bool DispatchBVHDebug(CommandBuffer cmd, CameraRenderer renderer, RenderTexture output, float farPlane, bool normals) =>
            RayTracingReady && RayTracing.DispatchBVHDebug(cmd, renderer, output, farPlane, normals);

        public bool DispatchSoftShadows(CommandBuffer cmd, CameraRenderer renderer, GRRPWorld world,
            in Vector4 shadowParams, in Vector4 size, in Vector4 projection, in Vector4 rtParams,
            RenderTexture guideOutput, RenderTexture rawOutput) =>
            RayTracingReady && RayTracing.DispatchSoftShadows(cmd, renderer, world, in shadowParams, in size, in projection, in rtParams, guideOutput, rawOutput);

        public bool DispatchPathTracing(CommandBuffer cmd, GRRPWorld world, CameraRenderer camera,
            CloudsEffect clouds, VolumetricFog volumetricFog, ComputeShader fallbackShader, int fallbackKernel,
            in PathTracingDispatchArgs args) =>
            RayTracingReady && RayTracing.DispatchPathTracing(cmd, world, camera, clouds, volumetricFog, fallbackShader, fallbackKernel, in args);

        public bool DispatchVolumetricFog(CommandBuffer cmd, CameraRenderer renderer, GRRPWorld world,
            RenderTexture fogVolumeOut, in Vector4 volumeParams, in Vector4 gridParams, float maxShadowDistance,
            ComputeShader fallbackShader, int fallbackKernel) =>
            RayTracingReady && RayTracing.DispatchVolumetricFog(cmd, renderer, world, fogVolumeOut,
                in volumeParams, in gridParams, maxShadowDistance, fallbackShader, fallbackKernel);

        public bool TraceRayBatchClosest(CommandBuffer cmd, GraphicsBuffer rays, GraphicsBuffer outHits, int rayCount) =>
            RayTracingReady && RayTracing.TraceRayBatchClosest(cmd, rays, outHits, rayCount);

        public bool TraceRayBatchOcclusion(CommandBuffer cmd, GraphicsBuffer rays, GraphicsBuffer outOcclusion, int rayCount) =>
            RayTracingReady && RayTracing.TraceRayBatchOcclusion(cmd, rays, outOcclusion, rayCount);

        // Binds only the hierarchical screen depth pyramid (or an empty dummy hierarchy) for shaders
        // that perform screen-space pre-tracing without distance fields or screen history.
        public void BindScreenDepth(CommandBuffer cmd, ComputeShader shader, int kernel, bool enabled = true)
        {
            if (shader == null || kernel < 0)
                return;
            if (enabled && (m_Prepared & SceneTracingFeatures.Screen) != 0)
                m_ScreenDepth.Bind(cmd, shader, kernel);
            else
                ScreenDepthHierarchy.BindEmpty(cmd, shader, kernel);
        }

        // Binds every prepared feature in features to kernel. meshDetailDistance limits the exact
        // mesh field section of software traces (the clipmaps continue beyond it). hardwareRayLength
        // limits hardware rays; occlusionScreenDistance is the screen part of software occlusion.
        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel, SceneTracingFeatures features,
            float meshDetailDistance = 0f, float hardwareRayLength = 1e4f, float occlusionScreenDistance = 0f, uint flags = 0u)
        {
            features &= m_Prepared;
            cmd.SetComputeVectorParam(shader, s_Params, new Vector4(hardwareRayLength,
                (features & SceneTracingFeatures.Screen) != 0 ? occlusionScreenDistance : 0f, 0f, 0f));
            cmd.SetComputeIntParam(shader, s_Flags, (int)flags);
            cmd.SetComputeVectorParam(shader, s_PixelFootprint, m_PixelFootprint);
            if ((features & SceneTracingFeatures.Screen) != 0)
                m_ScreenDepth.Bind(cmd, shader, kernel);
            else
                ScreenDepthHierarchy.BindEmpty(cmd, shader, kernel);
            bool history = (features & SceneTracingFeatures.ScreenHistory) != 0 && m_HistoryValid;
            cmd.SetComputeTextureParam(shader, kernel, s_HistoryColor, history ? (Texture)m_History : Texture2D.blackTexture);
            cmd.SetComputeMatrixParam(shader, s_HistoryViewProj, m_HistoryViewProj);
            cmd.SetComputeIntParam(shader, s_HistoryValid, history ? 1 : 0);
            if ((features & SceneTracingFeatures.RayTracing) != 0)
                RayTracing.Bind(cmd, shader, kernel);
            BindFields(cmd, shader, kernel, (features & SceneTracingFeatures.DistanceFields) != 0, meshDetailDistance,
                bindMaterials: (features & SceneTracingFeatures.RayTracing) == 0);
        }

        // Binds the distance fields, or empty ones when enabled is false, for shaders that always
        // declare them.
        public void BindFields(CommandBuffer cmd, ComputeShader shader, int kernel, bool enabled, float meshDetailDistance, bool bindMaterials = true)
        {
            enabled &= (m_Prepared & SceneTracingFeatures.DistanceFields) != 0;
            m_Fields.Bind(cmd, shader, kernel, enabled ? meshDetailDistance : 0f, enabled, bindMaterials);
            m_Clipmaps.Bind(cmd, shader, kernel);
        }

        public void Dispose()
        {
            m_Fields.Dispose();
            m_Clipmaps.Dispose();
            m_ScreenDepth.Dispose();
            CameraRenderer.Release(ref m_History);
        }
    }
}
