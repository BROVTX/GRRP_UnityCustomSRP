using UnityEngine;

namespace GRRP
{
    static class GRRPResources
    {
        static ComputeShader s_Culling;
        static ComputeShader s_SkinnedClusters;
        static ComputeShader s_HiZ;
        static ComputeShader s_Classify;
        static ComputeShader s_Lighting;
        static ComputeShader s_LocalLighting;
        static ComputeShader s_VolumetricFog;
        static ComputeShader s_VolumetricFogRayTraced;
        static ComputeShader s_GlobalIllumination;
        static ComputeShader s_GlobalIlluminationRayTraced;
        static ComputeShader s_SoftShadowsRayTraced;
        static ComputeShader s_LocalLightsRayTraced;
        static ComputeShader s_LocalLightsDenoise;
        static ComputeShader s_ScreenDepthHierarchy;
        static ComputeShader s_GlobalDistanceField;
        static ComputeShader s_AmbientOcclusion;
        static ComputeShader s_Temporal;
        static ComputeShader s_TemporalUpscale;
        static ComputeShader s_Bloom;
        static ComputeShader s_Exposure;
        static ComputeShader s_ComputeRaster;
        static ComputeShader s_Terrain;
        static ComputeShader s_SoftwareRaster;
        static ComputeShader s_TerrainTracing;
        static ComputeShader s_Ambient;
        static ComputeShader s_Composite;
        static ComputeShader s_Sky;
        static ComputeShader s_VirtualShadows;
        static ComputeShader s_SoftShadows;
        static ComputeShader s_FoliageDenoise;
        static ComputeShader s_Clouds;
        static ComputeShader s_Reflections;
        static ComputeShader s_ReflectionsRayTraced;
        static ComputeShader s_PathTracing;
        static Shader s_Final;
        static Shader s_Utility;
        static Shader s_StatisticsOverlay;

        static ComputeShader Load(ref ComputeShader cache, string name)
        {
            if (cache == null)
                cache = Resources.Load<ComputeShader>("GRRP/" + name);
            return cache;
        }

        static Shader LoadShader(ref Shader cache, string name)
        {
            if (cache == null)
                cache = Shader.Find(name);
            return cache;
        }

        public static ComputeShader Culling => Load(ref s_Culling, "Culling");
        public static ComputeShader SkinnedClusters => Load(ref s_SkinnedClusters, "SkinnedClusters");
        public static ComputeShader HiZ => Load(ref s_HiZ, "HiZ");
        public static ComputeShader Classify => Load(ref s_Classify, "Classify");
        public static ComputeShader GlobalIllumination => Load(ref s_GlobalIllumination, "DistanceFieldGI");
        public static ComputeShader SoftwareRaster => Load(ref s_SoftwareRaster, "SoftwareRaster");
        public static ComputeShader GlobalIlluminationRayTraced => Load(ref s_GlobalIlluminationRayTraced, "GIRayTraced");
        public static ComputeShader SoftShadowsRayTraced => Load(ref s_SoftShadowsRayTraced, "SoftShadowsRayTraced");
        public static ComputeShader LocalLightsRayTraced => Load(ref s_LocalLightsRayTraced, "LocalLightsRayTraced");
        public static ComputeShader LocalLightsDenoise => Load(ref s_LocalLightsDenoise, "LocalLightsDenoise");
        public static ComputeShader ScreenDepthHierarchy => Load(ref s_ScreenDepthHierarchy, "ScreenDepthHierarchy");
        public static ComputeShader GlobalDistanceField => Load(ref s_GlobalDistanceField, "GlobalDistanceField");
        public static ComputeShader AmbientOcclusion => Load(ref s_AmbientOcclusion, "AmbientOcclusion");
        public static ComputeShader VolumetricFog => Load(ref s_VolumetricFog, "VolumetricFog");
        public static ComputeShader VolumetricFogRayTraced => Load(ref s_VolumetricFogRayTraced, "VolumetricFogRayTraced");
        public static ComputeShader Lighting => Load(ref s_Lighting, "Lighting");
        public static ComputeShader LocalLighting => Load(ref s_LocalLighting, "LocalLighting");
        public static ComputeShader Temporal => Load(ref s_Temporal, "Temporal");
        public static ComputeShader TemporalUpscale => Load(ref s_TemporalUpscale, "TemporalUpscale");
        public static ComputeShader Bloom => Load(ref s_Bloom, "Bloom");
        public static ComputeShader Exposure => Load(ref s_Exposure, "Exposure");
        public static ComputeShader ComputeRaster => Load(ref s_ComputeRaster, "ComputeRaster");
        public static ComputeShader TerrainTracing => Load(ref s_TerrainTracing, "TerrainTracing");
        public static ComputeShader Terrain => Load(ref s_Terrain, "Terrain");
        public static ComputeShader Ambient => Load(ref s_Ambient, "Ambient");
        public static ComputeShader Composite => Load(ref s_Composite, "Composite");
        public static ComputeShader Sky => Load(ref s_Sky, "Sky");
        public static ComputeShader VirtualShadows => Load(ref s_VirtualShadows, "VirtualShadows");
        public static ComputeShader SoftShadows => Load(ref s_SoftShadows, "SoftShadows");
        public static ComputeShader FoliageDenoise => Load(ref s_FoliageDenoise, "FoliageDenoise");
        public static ComputeShader Clouds => Load(ref s_Clouds, "Clouds");
        public static ComputeShader Reflections => Load(ref s_Reflections, "Reflections");
        public static ComputeShader ReflectionsRayTraced => Load(ref s_ReflectionsRayTraced, "ReflectionsRayTraced");
        public static ComputeShader PathTracing => Load(ref s_PathTracing, "PathTracing");
        public static Shader Final => LoadShader(ref s_Final, "Hidden/GRRP/Final");
        public static Shader Utility => LoadShader(ref s_Utility, "Hidden/GRRP/Utility");
        public static Shader StatisticsOverlay => LoadShader(ref s_StatisticsOverlay, "Hidden/GRRP/StatisticsOverlay");
    }
}
