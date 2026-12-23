using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    sealed class GeometryReimportWatcher : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (importedAssets.Length == 0)
                return;
            GeometryCatalog catalog = GeometryCatalog.Instance;
            if (catalog == null || catalog.Entries.Count == 0)
                return;

            var imported = new HashSet<string>(importedAssets);
            var stale = new List<Mesh>();
            foreach (var entry in catalog.Entries)
                if (entry.mesh != null && !string.IsNullOrEmpty(entry.file) && imported.Contains(AssetDatabase.GetAssetPath(entry.mesh)))
                    stale.Add(entry.mesh);
            if (stale.Count == 0)
                return;

            foreach (var mesh in stale)
                GeometryBaker.Invalidate(mesh);
            EditorApplication.delayCall += () =>
            {
                foreach (var mesh in stale)
                    GRRPPipeline.Current?.ReevaluateMesh(mesh);
            };
        }
    }
}
