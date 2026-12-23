using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GRRP.Editor
{
    sealed class FrameGenBuildProcessor : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        static readonly string[] kRuntimeDlls =
        {
            "GRRPNative.dll",
            "amd_fidelityfx_loader_dx12.dll",
            "amd_fidelityfx_framegeneration_dx12.dll",
            "amd_fidelityfx_dx12.dll",
            "sl.interposer.dll",
            "sl.common.dll",
            "sl.dlss_g.dll",
            "sl.dlss_d.dll",
            "sl.reflex.dll",
            "sl.pcl.dll",
            "nvngx_dlssg.dll",
            "nvngx_dlss.dll",
            "nvngx_dlssd.dll"
        };

        public int callbackOrder => 10;

        static string PluginsDir => Path.Combine(Application.dataPath, "GRRP", "Plugins", "x86_64");

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.StandaloneWindows64)
                return;

            foreach (string dll in kRuntimeDlls)
            {
                string assetPath = "Assets/GRRP/Plugins/x86_64/" + dll;
                if (AssetImporter.GetAtPath(assetPath) is PluginImporter importer)
                {
                    bool dirty = false;
                    if (!importer.GetCompatibleWithPlatform(BuildTarget.StandaloneWindows64))
                    {
                        importer.SetCompatibleWithPlatform(BuildTarget.StandaloneWindows64, true);
                        dirty = true;
                    }
                    if (!string.Equals(importer.GetPlatformData(BuildTarget.StandaloneWindows64, "CPU"), "x86_64", StringComparison.OrdinalIgnoreCase))
                    {
                        importer.SetPlatformData(BuildTarget.StandaloneWindows64, "CPU", "x86_64");
                        dirty = true;
                    }
                    if (dirty)
                        importer.SaveAndReimport();
                }
            }
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.StandaloneWindows64)
                return;

            string exePath = report.summary.outputPath;
            if (string.IsNullOrEmpty(exePath))
                return;

            string buildDir = Path.GetDirectoryName(exePath);
            string exeName = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrEmpty(buildDir) || string.IsNullOrEmpty(exeName))
                return;

            string targetDir = Path.Combine(buildDir, exeName + "_Data", "Plugins", "x86_64");
            if (!Directory.Exists(targetDir))
                Directory.CreateDirectory(targetDir);

            string[] searchDirs =
            {
                PluginsDir,
                Path.Combine(Application.dataPath, "GRRP", "Native~", "ThirdParty", "FidelityFX", "bin"),
                Path.Combine(Application.dataPath, "GRRP", "Native~", "ThirdParty", "Streamline", "bin"),
                Path.Combine(Application.dataPath, "GRRP", "Native~", "ThirdParty", "Streamline", "bin", "x64")
            };

            foreach (string dll in kRuntimeDlls)
            {
                string dst = Path.Combine(targetDir, dll);
                if (File.Exists(dst))
                    continue;
                for (int i = 0; i < searchDirs.Length; i++)
                {
                    string src = Path.Combine(searchDirs[i], dll);
                    if (File.Exists(src))
                    {
                        File.Copy(src, dst, true);
                        break;
                    }
                }
            }
        }
    }
}
