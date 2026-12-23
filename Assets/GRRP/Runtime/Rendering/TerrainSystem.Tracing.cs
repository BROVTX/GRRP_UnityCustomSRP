using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed partial class TerrainSystem
    {
        const int kBoundsSize = 64;
        const int kBoundsMips = 7;
        const int kAlbedoSize = 128;

        static readonly int s_TraceCount = Shader.PropertyToID("_GITerrainCount");
        static readonly int s_TraceMask = Shader.PropertyToID("_GITerrainMask");
        static readonly int s_TraceLayers = Shader.PropertyToID("_GITerrainLayers");
        static readonly int s_TraceBounds = Shader.PropertyToID("_GITerrainBounds");
        static readonly int s_TraceAlbedo = Shader.PropertyToID("_GITerrainAlbedo");
        static readonly int s_BoundsSource = Shader.PropertyToID("_TerrainBoundsSource");
        static readonly int s_BoundsOutput = Shader.PropertyToID("_TerrainBoundsOutput");
        static readonly int s_BoundsSize = Shader.PropertyToID("_TerrainBoundsSize");
        static readonly int s_HeightResolution = Shader.PropertyToID("_TerrainHeightResolution");
        static readonly int s_TraceSlice = Shader.PropertyToID("_TerrainSlice");
        static readonly ProfilingSampler s_TracePrepare = new ProfilingSampler("GRRP Terrain Trace Data");

        RenderTexture m_TraceBounds, m_TraceAlbedo;
        GraphicsBuffer m_TraceLayers;
        int[] m_TraceLayerData;
        ComputeShader m_TraceCompute;
        int kBuildBounds, kReduceBounds;
        int m_TraceVersion = -1;

        static RenderTexture CreateTraceTarget(string name, int size, int slices, GraphicsFormat format, int mips, bool uav)
        {
            var desc = new RenderTextureDescriptor(size, size, format, GraphicsFormat.None, mips)
            {
                dimension = TextureDimension.Tex2DArray,
                volumeDepth = slices,
                enableRandomWrite = uav,
                useMipMap = mips > 1,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            var rt = new RenderTexture(desc) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        void EnsureTraceTargets(int count)
        {
            if (m_TraceBounds != null && m_TraceBounds.volumeDepth >= count && (count == 0 || m_TraceBounds.width == kBoundsSize))
                return;
            ReleaseTraceTargets();
            int slices = Mathf.NextPowerOfTwo(Mathf.Max(1, count));
            m_TraceBounds = CreateTraceTarget("GRRP Terrain Height Bounds", count > 0 ? kBoundsSize : 1, slices,
                GraphicsFormat.R32_SFloat, count > 0 ? kBoundsMips : 1, true);
            m_TraceAlbedo = CreateTraceTarget("GRRP Terrain Albedo", count > 0 ? kAlbedoSize : 1, slices,
                GraphicsFormat.R8G8B8A8_UNorm, 1, false);
            m_TraceLayers = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slices, sizeof(int)) { name = "GRRP Terrain Layers" };
            m_TraceLayerData = new int[slices];
            m_TraceVersion = -1;
        }

        public void PrepareTracing(CommandBuffer cmd)
        {
            int count = m_HeightAtlas != null ? m_Entries.Count : 0;
            EnsureTraceTargets(count);
            if (count == 0 || m_TraceVersion == ContentVersion)
                return;
            if (m_TraceCompute == null)
            {
                m_TraceCompute = GRRPResources.TerrainTracing;
                kBuildBounds = m_TraceCompute.FindKernel("BuildHeightBounds");
                kReduceBounds = m_TraceCompute.FindKernel("ReduceHeightBounds");
            }
            using (new ProfilingScope(cmd, s_TracePrepare))
            {
                cmd.SetComputeTextureParam(m_TraceCompute, kBuildBounds, ShaderIDs.HeightAtlas, m_HeightAtlas);
                foreach (var entry in m_Entries)
                {
                    int slice = entry.slot;
                    m_TraceLayerData[slice] = entry.heightValid ? entry.layer : -1;
                    if (!entry.heightValid)
                        continue;
                    cmd.SetComputeIntParam(m_TraceCompute, s_TraceSlice, slice);
                    cmd.SetComputeIntParam(m_TraceCompute, s_HeightResolution, entry.heightmapResolution);
                    cmd.SetComputeIntParam(m_TraceCompute, s_BoundsSize, kBoundsSize);
                    cmd.SetComputeTextureParam(m_TraceCompute, kBuildBounds, s_BoundsOutput, m_TraceBounds, 0);
                    cmd.DispatchCompute(m_TraceCompute, kBuildBounds, kBoundsSize / 8, kBoundsSize / 8, 1);
                    for (int mip = 1; mip < kBoundsMips; mip++)
                    {
                        int size = kBoundsSize >> mip;
                        cmd.SetComputeIntParam(m_TraceCompute, s_BoundsSize, size);
                        cmd.SetComputeTextureParam(m_TraceCompute, kReduceBounds, s_BoundsSource, m_TraceBounds, mip - 1);
                        cmd.SetComputeTextureParam(m_TraceCompute, kReduceBounds, s_BoundsOutput, m_TraceBounds, mip);
                        cmd.DispatchCompute(m_TraceCompute, kReduceBounds, (size + 7) / 8, (size + 7) / 8, 1);
                    }

                    cmd.SetRenderTarget(m_TraceAlbedo, 0, CubemapFace.Unknown, slice);
                    cmd.SetViewport(new Rect(0, 0, kAlbedoSize, kAlbedoSize));
                    int pass = entry.material.FindPass("GRRPAlbedo");
                    if (pass >= 0)
                        cmd.DrawProcedural(Matrix4x4.identity, entry.material, pass, MeshTopology.Triangles, 3);
                    else
                        cmd.ClearRenderTarget(false, true, new Color(0.18f, 0.18f, 0.18f));
                }
                cmd.SetBufferData(m_TraceLayers, m_TraceLayerData, 0, 0, count);
            }
            m_TraceVersion = ContentVersion;
        }

        internal void GetTracingResources(bool enabled, out int count, out GraphicsBuffer terrains, out GraphicsBuffer layers,
            out Texture heightAtlas, out Texture bounds, out Texture albedoTex)
        {
            EnsureTraceTargets(0);
            count = enabled && m_TraceVersion == ContentVersion && m_HeightAtlas != null ? m_Entries.Count : 0;
            terrains = m_Terrains;
            layers = m_TraceLayers;
            heightAtlas = count > 0 ? (Texture)m_HeightAtlas : m_TraceBounds;
            bounds = m_TraceBounds;
            albedoTex = m_TraceAlbedo;
        }

        public void BindTracing(CommandBuffer cmd, ComputeShader shader, int kernel, int mask, bool enabled, bool albedo = false)
        {
            EnsureTraceTargets(0);
            int count = enabled && m_TraceVersion == ContentVersion && m_HeightAtlas != null ? m_Entries.Count : 0;
            cmd.SetComputeIntParam(shader, s_TraceCount, count);
            cmd.SetComputeIntParam(shader, s_TraceMask, mask);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.Terrains, m_Terrains);
            cmd.SetComputeBufferParam(shader, kernel, s_TraceLayers, m_TraceLayers);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.HeightAtlas, count > 0 ? m_HeightAtlas : m_TraceBounds);
            cmd.SetComputeTextureParam(shader, kernel, s_TraceBounds, m_TraceBounds);
            if (albedo)
                cmd.SetComputeTextureParam(shader, kernel, s_TraceAlbedo, m_TraceAlbedo);
        }

        void ReleaseTraceTargets()
        {
            CameraRenderer.Release(ref m_TraceBounds);
            CameraRenderer.Release(ref m_TraceAlbedo);
            m_TraceLayers?.Release();
            m_TraceLayers = null;
            m_TraceLayerData = null;
        }
    }
}
