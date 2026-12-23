using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class TessellationRasterizer : IDisposable
    {
        // Matches TessellationData.hlsl. Reserve at least one descriptor per source triangle.
        internal const int ClusterCapacity = 8192;
        internal const GraphicsFormat PayloadFormat = GraphicsFormat.R32G32_UInt;
        internal static bool SupportsWireDebug => SystemInfo.supportsGeometryShaders;
        const int kPatchCapacity = 1048576;
        static readonly ProfilingSampler s_Profiling = new ProfilingSampler("GRRP Cluster Tessellation");
        static readonly ProfilingSampler s_PatchCull = new ProfilingSampler("GRRP Tessellation Patch Cull");
        static readonly ProfilingSampler s_Raster = new ProfilingSampler("GRRP Tessellation Raster");
        static readonly ProfilingSampler s_ShadowRaster = new ProfilingSampler("GRRP Tessellation Shadow Raster");
        static readonly int s_CullCounters = Shader.PropertyToID("_GRRPTessCullCounters");
        static readonly int s_DrawArgs = Shader.PropertyToID("_GRRPTessDrawArgs");
        static readonly int s_DispatchArgs = Shader.PropertyToID("_GRRPTessDispatchArgs");
        static readonly int s_Patches = Shader.PropertyToID("_GRRPTessPatches");
        internal static readonly int VisibleBaseID = Shader.PropertyToID("_GRRPTessVisibleBase");
        static readonly int s_Materials = Shader.PropertyToID("_GRRPTessMaterials");
        static readonly int s_Atlas = Shader.PropertyToID("_GRRPTessHeightAtlas");
        static readonly int s_ViewProj = Shader.PropertyToID("_GRRPTessLodViewProj");
        static readonly int s_Origin = Shader.PropertyToID("_GRRPTessLodOrigin");
        static readonly int s_Screen = Shader.PropertyToID("_GRRPTessLodScreen");
        static readonly int s_Payload = Shader.PropertyToID("_GRRPTessVisibilityData");
        static readonly int s_TessDebugMode = Shader.PropertyToID("_GRRPTessDebugMode");

        readonly RenderTargetIdentifier[] m_Targets = new RenderTargetIdentifier[2];
        ComputeShader m_Compute;
        Shader m_Shader;
        Material m_Raster;
        GraphicsBuffer m_Patches, m_DrawArgs, m_ShadowDrawArgs, m_DispatchArgs;
        int m_Prepare = -1, m_Build = -1;
        bool m_Checked;

        public bool Supported
        {
            get
            {
                if (!m_Checked)
                {
                    m_Checked = true;
                    if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 ||
                        !SystemInfo.supportsTessellationShaders || SystemInfo.supportedRenderTargetCount < 2 ||
                        !SystemInfo.IsFormatSupported(PayloadFormat, GraphicsFormatUsage.Render))
                        return false;
                    m_Compute = Resources.Load<ComputeShader>("GRRP/ClusterTessellationPatches");
                    m_Shader = Resources.Load<Shader>("GRRP/ClusterTessellation");
                    if (m_Compute != null && m_Shader != null && m_Shader.isSupported &&
                        m_Compute.HasKernel("PrepareTessellation") && m_Compute.HasKernel("BuildTessellationPatches"))
                    {
                        int prepare = m_Compute.FindKernel("PrepareTessellation");
                        int build = m_Compute.FindKernel("BuildTessellationPatches");
                        if (m_Compute.IsSupported(prepare) && m_Compute.IsSupported(build))
                        {
                            m_Prepare = prepare;
                            m_Build = build;
                        }
                    }
                }
                return m_Prepare >= 0;
            }
        }

        public static void BindLod(CommandBuffer cmd, ComputeShader compute, Matrix4x4 projection, Vector4 origin, Vector4 screen)
        {
            cmd.SetComputeMatrixParam(compute, s_ViewProj, projection);
            cmd.SetComputeVectorParam(compute, s_Origin, origin);
            cmd.SetComputeVectorParam(compute, s_Screen, screen);
        }

        public static void BindResolve(CommandBuffer cmd, in ClusterTargets targets, int visibleBase)
        {
            bool enabled = targets.tessellation != null;
            cmd.SetGlobalInteger(VisibleBaseID, enabled ? visibleBase : int.MaxValue);
            cmd.SetGlobalTexture(s_Payload, enabled ? targets.tessellation : targets.visibility);
        }

        internal static void BindDebug(CommandBuffer cmd, ComputeShader shader, int kernel,
            RenderTexture payload, RenderTexture visibility, int visibleBase)
        {
            cmd.SetComputeIntParam(shader, VisibleBaseID, payload != null ? visibleBase : int.MaxValue);
            cmd.SetComputeIntParam(shader, s_TessDebugMode, payload != null && SupportsWireDebug ? 1 : 0);
            cmd.SetComputeTextureParam(shader, kernel, s_Payload,
                payload != null ? payload : visibility);
        }

        public void Raster(CommandBuffer cmd, in ClusterTargets targets, int viewSlot, int visibleBase,
            GraphicsBuffer viewConstants, GraphicsBuffer visible, GraphicsBuffer counters,
            GeometryRegistry geometry, SceneSystem scene, MaterialRegistry materials,
            Matrix4x4 lodViewProj, Vector4 lodOrigin, Vector4 lodScreen, bool shadow, bool useCurrentHiZ)
        {
            using (new ProfilingScope(cmd, s_Profiling))
            {
                m_Patches ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kPatchCapacity, 8)
                    { name = "GRRP Tessellation Patches" };
                const GraphicsBuffer.Target indirect = GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments;
                // Each indirect buffer contains four draw arguments followed by the candidate count.
                GraphicsBuffer drawArgs = shadow
                    ? (m_ShadowDrawArgs ??= new GraphicsBuffer(indirect, 5, 4) { name = "GRRP Shadow Tessellation Args" })
                    : (m_DrawArgs ??= new GraphicsBuffer(indirect, 5, 4) { name = "GRRP Tessellation Draw Args and Candidate Count" });
                m_DispatchArgs ??= new GraphicsBuffer(indirect, 3, 4) { name = "GRRP Tessellation Dispatch Args" };
                m_Raster ??= CoreUtils.CreateEngineMaterial(m_Shader);

                using (new ProfilingScope(cmd, s_PatchCull))
                {
                    cmd.SetComputeIntParam(m_Compute, VisibleBaseID, visibleBase);
                    cmd.SetComputeBufferParam(m_Compute, m_Prepare, s_CullCounters, counters);
                    cmd.SetComputeBufferParam(m_Compute, m_Prepare, s_DrawArgs, drawArgs);
                    cmd.SetComputeBufferParam(m_Compute, m_Prepare, s_DispatchArgs, m_DispatchArgs);
                    cmd.DispatchCompute(m_Compute, m_Prepare, 1, 1, 1);

                    BindLod(cmd, m_Compute, lodViewProj, lodOrigin, lodScreen);
                    cmd.SetComputeConstantBufferParam(m_Compute, ShaderIDs.GRRPView, viewConstants, viewSlot * 512, 512);
                    cmd.SetComputeTextureParam(m_Compute, m_Build, ShaderIDs.HiZ,
                        useCurrentHiZ ? (Texture)targets.hiZ : Texture2D.blackTexture);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, s_CullCounters, counters);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, s_DrawArgs, drawArgs);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, s_Patches, m_Patches);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.Visible, visible);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.Instances, scene.Instances);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.Clusters, geometry.Clusters);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.Meshes, geometry.Meshes);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.PageTable, geometry.PageTable);
                    cmd.SetComputeBufferParam(m_Compute, m_Build, ShaderIDs.PagePool, geometry.PagePool);
                    cmd.DispatchCompute(m_Compute, m_Build, m_DispatchArgs, 0);
                }

                cmd.SetGlobalConstantBuffer(viewConstants, ShaderIDs.GRRPView, viewSlot * 512, 512);
                cmd.SetGlobalMatrix(s_ViewProj, lodViewProj);
                cmd.SetGlobalVector(s_Origin, lodOrigin);
                cmd.SetGlobalVector(s_Screen, lodScreen);
                cmd.SetGlobalBuffer(s_Patches, m_Patches);
                cmd.SetGlobalBuffer(s_Materials, materials.Tessellation.Buffer);
                cmd.SetGlobalTexture(s_Atlas, materials.Tessellation.Atlas);
                cmd.SetGlobalBuffer(ShaderIDs.Visible, visible);
                cmd.SetGlobalBuffer(ShaderIDs.Instances, scene.Instances);
                cmd.SetGlobalBuffer(ShaderIDs.Clusters, geometry.Clusters);
                cmd.SetGlobalBuffer(ShaderIDs.Meshes, geometry.Meshes);
                cmd.SetGlobalBuffer(ShaderIDs.PageTable, geometry.PageTable);
                cmd.SetGlobalBuffer(ShaderIDs.PagePool, geometry.PagePool);
                cmd.SetGlobalBuffer(ShaderIDs.Materials, materials.Buffer);
                cmd.SetGlobalBuffer(ShaderIDs.InstanceMaterials, scene.InstanceMaterials);
                cmd.SetGlobalTexture(ShaderIDs.AlphaAtlas, materials.AlphaAtlas);

                RectInt viewport = targets.viewport;
                var rasterViewport = new Rect(viewport.x, viewport.y, viewport.width, viewport.height);
                if (shadow)
                    DrawShadow(cmd, targets.depth, rasterViewport, drawArgs);
                else
                {
                    using (new ProfilingScope(cmd, s_Raster))
                    {
                        m_Targets[0] = targets.visibility;
                        m_Targets[1] = targets.tessellation;
                        cmd.SetRenderTarget(m_Targets, targets.depth);
                        cmd.SetViewport(rasterViewport);
                        bool wire = SupportsWireDebug && (targets.tessellationDebug == GRRPDebugView.Triangles ||
                            targets.tessellationDebug == GRRPDebugView.TriangleDensity);
                        bool overdraw = targets.tessellationDebug == GRRPDebugView.Overdraw && targets.overdraw != null;
                        int rasterPass = wire ? 2 : overdraw ? 3 : 0;
                        if (wire)
                            cmd.SetGlobalInteger(s_TessDebugMode, targets.tessellationDebug == GRRPDebugView.TriangleDensity ? 2 : 1);
                        if (overdraw)
                            cmd.SetRandomWriteTarget(2, targets.overdraw);
                        cmd.DrawProceduralIndirect(Matrix4x4.identity, m_Raster, rasterPass, MeshTopology.Triangles, drawArgs, 0);
                        if (overdraw)
                            cmd.ClearRandomWriteTargets();
                    }
                }
                RectInt restore = targets.boundTarget;
                cmd.SetViewport(new Rect(restore.x, restore.y, restore.width, restore.height));
            }
        }

        void DrawShadow(CommandBuffer cmd, RenderTexture atlas, Rect viewport, GraphicsBuffer drawArgs)
        {
            using (new ProfilingScope(cmd, s_ShadowRaster))
            {
                // The atlas has only a depth attachment. Preserve native caster
                // depth in this tile and cached depth in the other tiles.
                cmd.SetRenderTarget(atlas, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
                cmd.SetViewport(viewport);
                cmd.DrawProceduralIndirect(Matrix4x4.identity, m_Raster, 1,
                    MeshTopology.Triangles, drawArgs, 0);
            }
        }

        public void Dispose()
        {
            m_Patches?.Release();
            m_DrawArgs?.Release();
            m_ShadowDrawArgs?.Release();
            m_DispatchArgs?.Release();
            CoreUtils.Destroy(m_Raster);
        }
    }
}
