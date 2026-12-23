using UnityEngine;

namespace GRRP
{
    // Replaces terrain detail layers with arbitrary prefabs when GRRP renders the terrain. Unity's
    // detail prototypes accept one mesh with one material; layers listed here may use any prefab,
    // with several renderers and materials. Paint the layer as usual (a mesh or grass texture
    // layer both work); GRRP places the prefab at every painted instance.
    [RequireComponent(typeof(Terrain))]
    [DisallowMultipleComponent]
    [AddComponentMenu("Rendering/GRRP Terrain Detail Prefabs")]
    public sealed class GRRPTerrainDetailPrefabs : MonoBehaviour
    {
        [Tooltip("Prefab per detail layer, in the order of the terrain detail list. Empty entries keep the layer's own prototype.")]
        public GameObject[] layers = new GameObject[0];

        public GameObject PrefabFor(int layer) => layer >= 0 && layer < layers.Length ? layers[layer] : null;

        // Changes when any override changes, so the terrain system rebuilds its detail instances.
        public int Signature
        {
            get
            {
                int hash = layers.Length;
                foreach (var prefab in layers)
                    hash = hash * 31 + (prefab != null ? prefab.GetInstanceID() : 0);
                return hash;
            }
        }
    }
}
