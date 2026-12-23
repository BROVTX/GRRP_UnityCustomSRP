using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    readonly struct RayReconstructionGuides
    {
        public readonly RenderTexture DiffuseAlbedo;
        public readonly RenderTexture SpecularAlbedo;
        public readonly RenderTexture NormalRoughness;
        public readonly RenderTexture SpecularHitDistance;

        public RayReconstructionGuides(
            RenderTexture diffuseAlbedo,
            RenderTexture specularAlbedo,
            RenderTexture normalRoughness,
            RenderTexture specularHitDistance)
        {
            DiffuseAlbedo = diffuseAlbedo;
            SpecularAlbedo = specularAlbedo;
            NormalRoughness = normalRoughness;
            SpecularHitDistance = specularHitDistance;
        }

        public bool Valid =>
            DiffuseAlbedo != null && SpecularAlbedo != null && NormalRoughness != null &&
            DiffuseAlbedo.IsCreated() && SpecularAlbedo.IsCreated() && NormalRoughness.IsCreated();
    }

    sealed class DlssRayReconstruction
    {
        uint m_ViewportId;
        Vector2Int m_QueriedOutput, m_PreferredInput;
        ReconstructionQuality m_QueriedQuality;
        bool m_QueryValid;
        bool m_Active;

        public static bool IsAvailable => NativeDlssRayReconstruction.IsReady;
        public static DlssRRStatus Status => NativeDlssRayReconstruction.GetStatus();
        public bool IsActive => m_Active;

        static ReconstructionQuality EffectiveQuality(in ReconstructionFrame frame)
        {
            if (frame.InputSize == frame.OutputSize)
                return ReconstructionQuality.Native;
            if (frame.OutputSize == frame.DisplaySize)
                return frame.Quality;
            float ratio = Mathf.Max(
                (float)frame.OutputSize.x / Mathf.Max(1, frame.InputSize.x),
                (float)frame.OutputSize.y / Mathf.Max(1, frame.InputSize.y));
            if (ratio <= 1.05f)
                return ReconstructionQuality.Native;
            if (ratio <= 1.6f)
                return ReconstructionQuality.Quality;
            if (ratio <= 1.85f)
                return ReconstructionQuality.Balanced;
            if (ratio <= 2.25f)
                return ReconstructionQuality.Performance;
            return ReconstructionQuality.UltraPerformance;
        }

        public bool TryGetInputSize(Vector2Int output, ReconstructionQuality quality, out Vector2Int input)
        {
            output = CameraReconstruction.AlignEven(output);
            input = output;
            if (!IsAvailable)
                return false;

            if (m_QueriedOutput != output || m_QueriedQuality != quality)
            {
                m_QueriedOutput = output;
                m_QueriedQuality = quality;
                if (NativeDlssRayReconstruction.TryGetOptimalSettings(output, quality, out Vector2Int queried) &&
                    queried.x >= 16 && queried.y >= 16 && queried.x <= output.x && queried.y <= output.y)
                {
                    m_PreferredInput = CameraReconstruction.AlignEven(queried);
                    m_QueryValid = true;
                }
                else if (quality == ReconstructionQuality.Native)
                {
                    m_PreferredInput = output;
                    m_QueryValid = true;
                }
                else
                {
                    m_PreferredInput = output;
                    m_QueryValid = false;
                }
            }
            input = m_PreferredInput;
            return m_QueryValid;
        }

        public bool Render(
            CommandBuffer cmd,
            Camera camera,
            in ReconstructionFrame frame,
            RenderTexture color,
            RenderTexture depth,
            RenderTexture velocity,
            in RayReconstructionGuides guides,
            RenderTexture output,
            in Matrix4x4 view,
            in Matrix4x4 projection,
            in Matrix4x4 nonJitteredViewProj,
            in Matrix4x4 prevViewProj,
            Vector2 jitterPixels,
            uint frameIndex,
            bool reset)
        {
            if (!IsAvailable || !guides.Valid)
                return false;

            if (m_ViewportId == 0u)
                m_ViewportId = NativeDlssRayReconstruction.AllocateViewportId();
            if (m_ViewportId == 0u)
                return false;

            ReconstructionQuality effectiveQuality = EffectiveQuality(frame);
            bool ok = NativeDlssRayReconstruction.Submit(
                cmd,
                m_ViewportId,
                camera,
                effectiveQuality,
                frame.DlssRRPreset,
                color,
                output,
                depth,
                velocity,
                guides.DiffuseAlbedo,
                guides.SpecularAlbedo,
                guides.NormalRoughness,
                guides.SpecularHitDistance,
                view,
                projection,
                nonJitteredViewProj,
                prevViewProj,
                jitterPixels,
                frameIndex,
                reset);
            m_Active |= ok;
            return ok;
        }

        public void Release(CommandBuffer cmd)
        {
            if (m_Active && m_ViewportId != 0u)
                NativeDlssRayReconstruction.ReleaseViewport(cmd, m_ViewportId);
            m_Active = false;
            // Reset viewport ID so re-activation allocates a fresh monotonic ID and never races
            // with a fence-deferred slFreeResources of the previous viewport.
            m_ViewportId = 0u;
        }
    }
}
