using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Shares non-blocking SDF material and base-map samples between cameras in this world.
    sealed class SdfTextureColors : IDisposable
    {
        const int kSampleSize = 32;
        const int kMaxPending = 8;
        const string kSurfacePass = "GRRPSdfSurface";

        internal struct SurfaceColor
        {
            public Vector3 diffuse, emission;
            public float translucency;
            public bool foliage;
        }

        sealed class Sample
        {
            public Color color = Color.white;
            public uint requestedRevision;
            public bool requested, pending;
        }

        sealed class SurfaceSample
        {
            public SurfaceColor color;
            public int crc, pass;
            public Texture[] textures;
            public uint textureRevision;
            public bool requested, pending, valid;
        }

        readonly Dictionary<(Texture2D texture, float cutoff), Sample> m_Samples = new();
        readonly Dictionary<Material, SurfaceSample> m_SurfaceSamples = new();
        readonly List<(Texture2D, float)> m_Destroyed = new();
        readonly List<Material> m_DestroyedMaterials = new();
        readonly List<string> m_TextureNames = new();
        int m_Pending;
        bool m_Disposed;

        public int Revision { get; private set; }

        public Color Get(Texture2D texture, float cutoff)
        {
            if (!SystemInfo.supportsAsyncGPUReadback)
                return Color.white;
            var key = (texture, cutoff);
            if (!m_Samples.TryGetValue(key, out Sample sample))
                m_Samples.Add(key, sample = new Sample());
            Request(texture, cutoff, sample);
            return sample.color;
        }

        public bool TryGetSurface(Material material, out SurfaceColor color)
        {
            color = default;
            if (!SystemInfo.supportsAsyncGPUReadback)
                return false;
            int pass = material.FindPass(kSurfacePass);
            if (pass < 0 || !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat))
            {
                m_SurfaceSamples.Remove(material);
                return false;
            }

            int crc = material.ComputeCRC();
            if (!m_SurfaceSamples.TryGetValue(material, out SurfaceSample sample) || sample.crc != crc || sample.pass != pass)
            {
                m_TextureNames.Clear();
                material.GetTexturePropertyNames(m_TextureNames);
                var textures = new Texture[m_TextureNames.Count];
                for (int i = 0; i < textures.Length; i++)
                    textures[i] = material.GetTexture(m_TextureNames[i]);
                m_SurfaceSamples[material] = new SurfaceSample { crc = crc, pass = pass, textures = textures };
                return false;
            }
            color = sample.color;
            return sample.valid;
        }

        public void Update()
        {
            foreach (var pair in m_SurfaceSamples)
            {
                Material material = pair.Key;
                if (material == null)
                    m_DestroyedMaterials.Add(material);
                else if (!pair.Value.pending && m_Pending < kMaxPending)
                    RequestSurface(material, pair.Value);
            }
            foreach (Material material in m_DestroyedMaterials)
                m_SurfaceSamples.Remove(material);
            m_DestroyedMaterials.Clear();

            foreach (var pair in m_Samples)
            {
                var (texture, cutoff) = pair.Key;
                if (texture == null)
                    m_Destroyed.Add(pair.Key);
                else
                    Request(texture, cutoff, pair.Value);
            }
            foreach (var key in m_Destroyed)
                m_Samples.Remove(key);
            m_Destroyed.Clear();
        }

        void RequestSurface(Material material, SurfaceSample sample)
        {
            uint revision = 0;
            foreach (Texture texture in sample.textures)
                revision = unchecked(revision * 31u + (texture != null ? texture.updateCount : 0u));
            if (sample.requested && sample.textureRevision == revision)
                return;

            sample.requested = sample.pending = true;
            sample.textureRevision = revision;
            m_Pending++;
            RenderTexture target = null;
            var previous = RenderTexture.active;
            var commands = CommandBufferPool.Get("GRRP SDF Surface");
            try
            {
                target = RenderTexture.GetTemporary(2 * kSampleSize, kSampleSize, 0,
                    RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                commands.SetRenderTarget(target);
                commands.SetViewport(new Rect(0, 0, 2 * kSampleSize, kSampleSize));
                commands.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, -1f));
                commands.DrawProcedural(Matrix4x4.identity, material, sample.pass, MeshTopology.Triangles, 3);
                Graphics.ExecuteCommandBuffer(commands);
                AsyncGPUReadback.Request(target, 0, TextureFormat.RGBAFloat, request =>
                {
                    try
                    {
                        if (m_Disposed || request.hasError || material == null ||
                            !m_SurfaceSamples.TryGetValue(material, out var current) || current != sample)
                            return;
                        if (material.ComputeCRC() != sample.crc)
                        {
                            Revision++;
                            return;
                        }
                        if (TryAverageSurface(request, out var color))
                        {
                            sample.color = color;
                            sample.valid = true;
                            Revision++;
                        }
                    }
                    finally
                    {
                        RenderTexture.ReleaseTemporary(target);
                        sample.pending = false;
                        m_Pending--;
                    }
                });
            }
            catch (Exception e)
            {
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                sample.pending = false;
                m_Pending--;
                Debug.LogWarning($"GRRP: could not sample SDF material '{material.name}': {e.Message}", material);
            }
            finally
            {
                RenderTexture.active = previous;
                CommandBufferPool.Release(commands);
            }
        }

        static bool TryAverageSurface(AsyncGPUReadbackRequest request, out SurfaceColor color)
        {
            color = default;
            var samples = request.GetData<Vector4>();
            if (samples.Length != 2 * kSampleSize * kSampleSize || samples[0].w < 0f)
                return false;

            float weight = 0f, foliageWeight = 0f, transmission = 0f;
            Vector3 diffuse = Vector3.zero, emission = Vector3.zero;
            for (int y = 0; y < kSampleSize; y++)
            {
                int row = y * 2 * kSampleSize;
                for (int x = 0; x < kSampleSize; x++)
                {
                    Vector4 surface = samples[row + x];
                    Vector4 lighting = samples[row + kSampleSize + x];
                    float coverage = Mathf.Clamp01(surface.w);
                    if (!(coverage > 0f))
                        continue;
                    diffuse += (Vector3)surface * coverage;
                    emission += (Vector3)lighting * coverage;
                    if (lighting.w >= 1f)
                    {
                        foliageWeight += coverage;
                        transmission += Mathf.Clamp01(lighting.w - 1f) * coverage;
                    }
                    weight += coverage;
                }
            }
            if (weight > 0f)
            {
                color.diffuse = diffuse / weight;
                color.emission = emission / weight;
                color.foliage = foliageWeight >= 0.5f * weight;
                color.translucency = transmission / weight;
            }
            return true;
        }

        void Request(Texture2D texture, float cutoff, Sample sample)
        {
            uint revision = texture.updateCount;
            if (m_Pending >= kMaxPending || sample.pending || (sample.requested && revision == sample.requestedRevision))
                return;

            sample.requested = sample.pending = true;
            sample.requestedRevision = revision;
            m_Pending++;
            RenderTexture target = null;
            var previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            bool decode = UnityEngine.QualitySettings.activeColorSpace == ColorSpace.Gamma && texture.isDataSRGB;
            try
            {
                target = RenderTexture.GetTemporary(kSampleSize, kSampleSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                try
                {
                    GL.sRGBWrite = false;
                    Graphics.Blit(texture, target);
                }
                finally
                {
                    RenderTexture.active = previous;
                    GL.sRGBWrite = previousSrgbWrite;
                }
                AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
                {
                    try
                    {
                        if (m_Disposed || request.hasError || texture == null || texture.updateCount != revision)
                            return;
                        Color sum = Color.clear;
                        float weight = 0f;
                        foreach (Color32 pixel in request.GetData<Color32>())
                        {
                            Color color = pixel;
                            if (decode)
                                color = color.linear;
                            float w = cutoff > 0f ? (color.a >= cutoff ? color.a : 0f) : 1f;
                            sum += color * w;
                            weight += w;
                        }
                        sample.color = weight > 0f ? sum / weight : Color.white;
                        Revision++;
                    }
                    finally
                    {
                        Complete(target, sample);
                    }
                });
            }
            catch (Exception e)
            {
                Complete(target, sample);
                Debug.LogWarning($"GRRP: could not sample SDF base map '{texture.name}': {e.Message}", texture);
            }
        }

        void Complete(RenderTexture target, Sample sample)
        {
            if (target != null)
                RenderTexture.ReleaseTemporary(target);
            sample.pending = false;
            m_Pending--;
        }

        public void Dispose()
        {
            m_Disposed = true;
            m_Samples.Clear();
            m_SurfaceSamples.Clear();
        }
    }
}
