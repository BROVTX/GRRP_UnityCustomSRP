using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    [InitializeOnLoad]
    static class GRRPProjectSetup
    {
        public const string SettingsFolder = "Assets/Settings";
        public const string AssetPath = SettingsFolder + "/GRRP Asset.asset";
        public const string ProfilePath = SettingsFolder + "/GRRP Default Volume Profile.asset";
        public const string CatalogFolder = "Assets/GRRPGenerated/Resources/GRRPProject";
        public const string CatalogPath = CatalogFolder + "/GeometryCatalog.asset";
        const string kLegacyCatalogPath = "Assets/GRRP/Runtime/Resources/GRRP/GeometryCatalog.asset";

        static GRRPProjectSetup()
        {
            EditorApplication.delayCall += () => EnsureSetup(false);
        }

        [MenuItem("Tools/GRRP/Setup Project", priority = 0)]
        static void SetupFromMenu() => EnsureSetup(true);

        public static GRRPAsset EnsureSetup(bool verbose)
        {
            EnsureCatalog();
            GRRPAsset asset = GraphicsSettings.defaultRenderPipeline as GRRPAsset;
            if (asset == null)
            {
                asset = AssetDatabase.LoadAssetAtPath<GRRPAsset>(AssetPath);
                if (asset == null)
                {
                    EnsureFolder(SettingsFolder);
                    asset = ScriptableObject.CreateInstance<GRRPAsset>();
                    AssetDatabase.CreateAsset(asset, AssetPath);
                }
                if (GraphicsSettings.defaultRenderPipeline == null)
                {
                    GraphicsSettings.defaultRenderPipeline = asset;
                    if (verbose)
                        Debug.Log("GRRP: assigned " + AssetPath + " as the render pipeline");
                }
            }

            if (asset.defaultTerrainMaterialOverride == null && Shader.Find("GRRP/Terrain") != null)
            {
                string terrainPath = SettingsFolder + "/GRRP Terrain.mat";
                var terrainMaterial = AssetDatabase.LoadAssetAtPath<Material>(terrainPath);
                if (terrainMaterial == null)
                {
                    EnsureFolder(SettingsFolder);
                    terrainMaterial = new Material(Shader.Find("GRRP/Terrain"));
                    AssetDatabase.CreateAsset(terrainMaterial, terrainPath);
                }
                asset.defaultTerrainMaterialOverride = terrainMaterial;
                EditorUtility.SetDirty(asset);
            }

            if (asset.defaultVolumeProfile == null)
            {
                asset.defaultVolumeProfile = EnsureDefaultProfile();
                EditorUtility.SetDirty(asset);
            }

            EnsureGlobalIllumination(asset);
            EnsureVolumeComponents(asset);
            EnsureDirect3D12(verbose);
            DisableStaticBatching();
            AssetDatabase.SaveAssets();
            return asset;
        }

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }

        public static GeometryCatalog EnsureCatalog()
        {
            var catalog = AssetDatabase.LoadAssetAtPath<GeometryCatalog>(CatalogPath);
            if (catalog == null)
            {
                EnsureFolder(CatalogFolder);
                GeometryCatalog legacy = AssetDatabase.LoadAssetAtPath<GeometryCatalog>(kLegacyCatalogPath);
                if (legacy != null && string.IsNullOrEmpty(AssetDatabase.MoveAsset(kLegacyCatalogPath, CatalogPath)))
                    catalog = legacy;
                else
                {
                    catalog = legacy != null ? Object.Instantiate(legacy) : ScriptableObject.CreateInstance<GeometryCatalog>();
                    AssetDatabase.CreateAsset(catalog, CatalogPath);
                    AssetDatabase.SaveAssetIfDirty(catalog);
                }
            }
            GeometryCatalog.SetInstance(catalog);
            return catalog;
        }

        static VolumeProfile EnsureDefaultProfile()
        {
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(ProfilePath);
            if (profile != null)
                return profile;
            EnsureFolder(SettingsFolder);
            profile = ScriptableObject.CreateInstance<VolumeProfile>();
            AssetDatabase.CreateAsset(profile, ProfilePath);

            var exposure = profile.Add<Exposure>(true);
            exposure.mode.value = ExposureMode.Automatic;
            var tonemapping = profile.Add<Tonemapping>(true);
            tonemapping.mode.value = TonemappingMode.AgX;
            var bloom = profile.Add<Bloom>(true);
            bloom.intensity.value = 0.04f;
            var vignette = profile.Add<Vignette>(true);
            vignette.intensity.value = 0.18f;
            var grain = profile.Add<FilmGrain>(true);
            grain.intensity.value = 0.04f;
            var fog = profile.Add<Fog>(true);
            fog.enabled.value = true;
            fog.density.value = 0.35f;
            profile.Add<ColorGrading>(true);
            profile.Add<ChromaticAberration>(true);

            foreach (var component in profile.components)
            {
                component.name = component.GetType().Name;
                AssetDatabase.AddObjectToAsset(component, profile);
            }
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            return profile;
        }

        static void EnsureGlobalIllumination(GRRPAsset asset)
        {
            VolumeProfile profile = asset.defaultVolumeProfile;
            if (profile == null || !AssetDatabase.IsMainAsset(profile) || profile.Has<GlobalIllumination>())
                return;
            var component = AddVolumeOverride<GlobalIllumination>(profile);
            if (asset.MigrateIndirectLighting(component))
            {
                EditorUtility.SetDirty(component);
                EditorUtility.SetDirty(asset);
            }
        }

        // Players build the volume stack only from the component types of the default volume profile
        // (the editor finds them by reflection), so a type missing there silently does nothing in
        // builds. Adds every volume component GRRP supports to the default profile, without
        // overrides, so the defaults stay those of the component.
        public static void EnsureVolumeComponents(GRRPAsset asset)
        {
            VolumeProfile profile = asset != null ? asset.defaultVolumeProfile : null;
            if (profile == null || !AssetDatabase.IsMainAsset(profile))
                return;
            bool changed = false;
            foreach (System.Type type in TypeCache.GetTypesDerivedFrom<VolumeComponent>())
            {
                if (type.IsAbstract || type.IsGenericType || profile.Has(type) ||
                    !SupportedOnRenderPipelineAttribute.IsTypeSupportedOnRenderPipeline(type, typeof(GRRPAsset)) ||
                    System.Attribute.IsDefined(type, typeof(System.ObsoleteAttribute)))
                    continue;
                VolumeComponent component = profile.Add(type, false);
                component.name = type.Name;
                AssetDatabase.AddObjectToAsset(component, profile);
                changed = true;
            }
            if (!changed)
                return;
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssetIfDirty(profile);
        }

        static T AddVolumeOverride<T>(VolumeProfile profile) where T : VolumeComponent
        {
            var component = profile.Add<T>(true);
            component.name = typeof(T).Name;
            AssetDatabase.AddObjectToAsset(component, profile);
            EditorUtility.SetDirty(profile);
            return component;
        }

        static void DisableStaticBatching()
        {
            // Static batching swaps MeshFilter.sharedMesh for a combined mesh in Play Mode and builds,
            // which hides the source mesh from cooked clusters and distance fields.
            foreach (var target in new[] { BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows })
            {
                if (!PlayerSettings.GetStaticBatchingForPlatform(target))
                    continue;
                PlayerSettings.SetStaticBatchingForPlatform(target, false);
                Debug.Log("GRRP: disabled static batching for " + target + "; GRRP needs the original meshes of static objects.");
            }
        }

        static void EnsureDirect3D12(bool verbose)
        {
            var target = BuildTarget.StandaloneWindows64;
            var apis = PlayerSettings.GetGraphicsAPIs(target);
            if (!PlayerSettings.GetUseDefaultGraphicsAPIs(target) && apis.Length > 0 && apis[0] == UnityEngine.Rendering.GraphicsDeviceType.Direct3D12)
                return;
            PlayerSettings.SetUseDefaultGraphicsAPIs(target, false);
            PlayerSettings.SetGraphicsAPIs(target, new[] { UnityEngine.Rendering.GraphicsDeviceType.Direct3D12 });
            if (verbose || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D12)
                Debug.Log("GRRP: Direct3D 12 is now the Windows graphics API. Restart the Editor to apply it.");
        }
    }
}
