using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    static class ComputeRasterizer
    {
        public static void Raster(CommandBuffer cmd, ClusterRenderer clusters, in ClusterView view, in ClusterTargets targets, int viewSlot, int pass, bool clear, bool depthOnly,
            GraphicsBuffer viewConstants, GraphicsBuffer rasterArgs, GeometryRegistry geometry, SceneSystem scene, MaterialRegistry materials, TerrainSystem terrain)
        {
        }
    }
}
