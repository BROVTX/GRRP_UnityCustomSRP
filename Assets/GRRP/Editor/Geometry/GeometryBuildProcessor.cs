using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GRRP.Editor
{
    sealed class GeometryBuildProcessor : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        static readonly List<string> s_Copied = new List<string>();

        public int callbackOrder => 0;

        static string Destination => Path.Combine(Application.dataPath, "StreamingAssets", GeometryCatalog.StreamingFolder);

        public void OnPreprocessBuild(BuildReport report)
        {
            try
            {
                GRRPLayoutValidation.ValidateGeometryHeader();
            }
            catch (InvalidDataException e)
            {
                throw new BuildFailedException(e.Message);
            }

            s_Copied.Clear();
            GeometryCatalog catalog = GRRPProjectSetup.EnsureCatalog();
            catalog.RemoveMissing();
            if (UsesRayTracing())
            {
                bool sourceMeshesOnly = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline is GRRPAsset rtAsset &&
                    rtAsset.RayTracing.UsesSourceMeshes;
                var sources = new List<(Mesh, Material[])>();
                foreach (var entry in catalog.Entries)
                    if (entry.mesh != null && (!sourceMeshesOnly || !entry.mesh.isReadable))
                        sources.Add((entry.mesh, null));
                if (sources.Count > 0)
                    RayTracingGeometryBaker.BakeMissing(sources);
            }
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);

            Directory.CreateDirectory(Destination);
            foreach (var entry in catalog.Entries)
            {
                if (string.IsNullOrEmpty(entry.file))
                    continue;
                string source = Path.Combine(GeometryCatalog.CacheFolder, entry.file);
                if (!File.Exists(source))
                {
                    Debug.LogWarning($"GRRP: cooked geometry for '{(entry.mesh != null ? entry.mesh.name : entry.file)}' is missing; it will use regular rendering in the build. Run Tools > GRRP > Bake Scene Geometry.");
                    continue;
                }
                string target = Path.Combine(Destination, entry.file);
                File.Copy(source, target, true);
                s_Copied.Add(target);
            }
            AssetDatabase.Refresh();
        }

        // Ray tracing geometry is baked for the build when the asset or any volume profile uses it.
        static bool UsesRayTracing()
        {
            if (UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline is GRRPAsset asset &&
                (asset.shadows.technique == ShadowTechnique.RayTraced || asset.RayTracingDebug))
                return true;
            foreach (string guid in AssetDatabase.FindAssets("t:VolumeProfile"))
            {
                var profile = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.VolumeProfile>(AssetDatabase.GUIDToAssetPath(guid));
                if (profile != null && profile.TryGet(out GlobalIllumination gi) && gi.tracing.overrideState &&
                    gi.tracing.value == GlobalIlluminationTracing.Hardware)
                    return true;
            }
            return false;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            foreach (string file in s_Copied)
            {
                if (File.Exists(file))
                    File.Delete(file);
                if (File.Exists(file + ".meta"))
                    File.Delete(file + ".meta");
            }
            s_Copied.Clear();
            if (Directory.Exists(Destination) && Directory.GetFileSystemEntries(Destination).Length == 0)
            {
                Directory.Delete(Destination);
                if (File.Exists(Destination + ".meta"))
                    File.Delete(Destination + ".meta");
            }
            AssetDatabase.Refresh();
        }
    }
}
