using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Lists the renderers of the open scenes that GRRP leaves to the regular Unity raster, with the
    // reason, and selects them. Those renderers also cast their shadows through the cascades.
    static class GRRPUnityRasterReport
    {
        [MenuItem("Tools/GRRP/Find Unity Raster Renderers", priority = 61)]
        static void Run()
        {
            var found = new List<(Renderer renderer, string reason)>();
            foreach (var renderer in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!renderer.enabled || renderer.forceRenderingOff)
                    continue;
                string reason = Reason(renderer);
                if (reason != null)
                    found.Add((renderer, reason));
            }

            var report = new StringBuilder();
            report.AppendLine($"GRRP: {found.Count} renderers use the Unity raster.");
            foreach (var group in found.GroupBy(f => f.reason).OrderByDescending(g => g.Count()))
            {
                report.AppendLine($"  {group.Key}: {group.Count()}");
                foreach (var (renderer, _) in group.Take(20))
                    report.AppendLine($"    {Path(renderer.transform)} (shadows: {renderer.shadowCastingMode})");
            }
            Debug.Log(report.ToString());
            Selection.objects = found.Select(f => (Object)f.renderer.gameObject).ToArray();
        }

        static string Reason(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer)
                return "Skinned mesh";
            if (renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer)
                return "Particles and lines";
            if (renderer is not MeshRenderer)
                return renderer.GetType().Name;
            var filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null)
                return "No mesh";
            foreach (var material in renderer.sharedMaterials)
            {
                if (material == null || material.shader == null)
                    return "Missing material";
                if (material.renderQueue > (int)RenderQueue.GeometryLast)
                    return "Transparent material";
                if (!MaterialRegistry.IsCompatible(material))
                    return "Shader without GRRP passes";
            }
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null || !catalog.TryGet(filter.sharedMesh, out _))
                return "Geometry not baked";
            return "Lower LOD or still loading";
        }

        static string Path(Transform transform)
        {
            string path = transform.name;
            for (Transform parent = transform.parent; parent != null; parent = parent.parent)
                path = parent.name + "/" + path;
            return path;
        }
    }
}
