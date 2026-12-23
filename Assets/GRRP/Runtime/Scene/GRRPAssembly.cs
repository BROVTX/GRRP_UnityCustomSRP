using System;
using UnityEngine;

namespace GRRP
{
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    public sealed class GRRPAssembly : MonoBehaviour
    {
        [Serializable]
        public struct Part
        {
            public Mesh mesh;
            public Material[] materials;
            public int placementStart;
            public int placementCount;
        }

        [Tooltip("Instanced parts drawn near the camera. The MeshRenderer on this object draws the simplified proxy far away.")]
        public Part[] parts = Array.Empty<Part>();
        public Matrix4x4[] placements = Array.Empty<Matrix4x4>();
        [Tooltip("Geometric error of the proxy against the full-detail parts, in local units. The parts replace the proxy once this error projects above the pixel error.")]
        public float switchError = 0.05f;
        public Bounds bounds;

        public int PartInstanceCount => placements != null ? placements.Length : 0;

        public bool IsValid
        {
            get
            {
                if (parts == null || placements == null || parts.Length == 0)
                    return false;
                foreach (var part in parts)
                    if (part.mesh == null || part.materials == null || part.materials.Length == 0 || part.placementStart < 0 || part.placementStart + part.placementCount > placements.Length)
                        return false;
                return true;
            }
        }
    }
}
