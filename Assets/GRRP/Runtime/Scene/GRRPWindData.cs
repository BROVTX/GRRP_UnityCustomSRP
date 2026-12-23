using UnityEngine;

namespace GRRP
{
    // Attach to a tree, bush, grass, or vine GameObject/Prefab to classify vegetation
    // and reference its minimal baked per-vertex wind data (GRRPWindBakeAsset).
    [DisallowMultipleComponent]
    [AddComponentMenu("GRRP/Wind Data")]
    public sealed class GRRPWindData : MonoBehaviour
    {
        public GRRPVegetationType vegetationType = GRRPVegetationType.Bush;
        public GRRPWindSubmeshRole[] submeshRoles;
        public GRRPWindBakeAsset bakedData;

        public uint[] GetPackedData(Mesh mesh, out int version)
        {
            if (bakedData != null && bakedData.Matches(mesh))
            {
                version = (bakedData.GetInstanceID() * 397) ^ bakedData.Version;
                return bakedData.GetPackedUintArray();
            }
            version = 0;
            return null;
        }
    }
}
