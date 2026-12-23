using System;
using UnityEngine;

namespace GRRP.Editor
{
    static class VoxelBakeSettings
    {
        internal const string ResolutionProperty = "_VoxelResolution";
        internal const int MinResolution = 4;
        internal const int MaxResolution = 1 << 8; // One byte per cell coordinate in the cooked format.
        internal const int DefaultResolution = 32;
        internal const int MegaPlantDefaultResolution = 128;

        internal static int NormalizeResolution(float value) =>
            Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(Mathf.Clamp(value, MinResolution, MaxResolution)));

        // The catalog stores one cooked representation per mesh. Pick the largest
        // request among its foliage submeshes, using Unity's last-material fallback.
        internal static int ResolutionForMesh(Mesh mesh, Material[] materials)
        {
            if (materials == null || materials.Length == 0)
                return 0;
            int resolution = 0;
            for (int i = 0; i < Math.Min(mesh.subMeshCount, materials.Length); i++)
            {
                Material material = materials[i];
                if (material == null || !material.HasFloat("_Foliage") || material.GetFloat("_Foliage") <= 0.5f)
                    continue;
                float value = material.HasFloat(ResolutionProperty) ? material.GetFloat(ResolutionProperty) : DefaultResolution;
                resolution = Math.Max(resolution, NormalizeResolution(value));
            }
            return resolution;
        }
    }
}
