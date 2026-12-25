using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Serialization;

namespace GRRP
{
    public enum GRRPDebugView
    {
        None,
        Clusters,
        Triangles,
        Instances,
        Materials,
        LodLevels,
        Representation,
        Albedo,
        Normals,
        Roughness,
        Shadows,
        TriangleDensity,
        Overdraw,
        RasterPath,
        [InspectorName("BVH Normals")] BVHNormals,
        [InspectorName("BVH Albedo")] BVHAlbedo
    }

    public enum TriangleDebugMode
    {
        Lit,
        Flat
    }

    public enum RasterBackend
    {
        Automatic,
        MeshShaders,
        Compute
    }

    public enum SoftwareRasterMode
    {
        Off,
        Auto
    }

    public enum SoftwareComputeBackend
    {
        Automatic,
        Unity
    }

    [Serializable]
    public sealed class GeometrySettings
    {
        [Tooltip("Maximum screen-space geometric error in pixels before a finer triangle cluster level is selected.")]
        [Range(0.25f, 8f)] public float pixelError = 2f;
        internal float TrianglePixelError => Mathf.Max(0.25f, pixelError);
        [Tooltip("GPU memory reserved for streamed cluster pages.")]
        [Range(64, 4096)] public int pagePoolMegabytes = 512;
        [Tooltip("Upper bound for page uploads per frame.")]
        [Range(1, 128)] public int streamingMegabytesPerFrame = 24;
        [Tooltip("Capacity of each visible cluster list.")]
        [Range(65536, 4194304)] public int maxVisibleClusters = 1 << 19;
        [Tooltip("CPU time target for registering newly discovered mesh renderers per frame.")]
        [Range(1f, 16f)] public float rendererRegistrationMilliseconds = kDefaultRegistrationMilliseconds;
        [Tooltip("Upper limit on newly registered mesh renderers per frame.")]
        [Range(256, 16384)] public int renderersPerFrame = kDefaultRegistrationCount;
        const float kDefaultRegistrationMilliseconds = 4f;
        const int kDefaultRegistrationCount = 4096;
        internal float RegistrationMilliseconds => rendererRegistrationMilliseconds > 0f ? rendererRegistrationMilliseconds : kDefaultRegistrationMilliseconds;
        internal int RegistrationCount => renderersPerFrame > 0 ? renderersPerFrame : kDefaultRegistrationCount;
        [Tooltip("Minimum interval between SDF tree rebuilds while bulk loading adds objects. Removals and camera jumps update immediately.")]
        [Range(1, 16)] public int sdfBulkUpdateInterval = kDefaultSdfBulkUpdateInterval;
        [Tooltip("Clipmap page visits per camera per frame, including empty pages.")]
        [Range(16, 512)] public int sdfClipmapPagesPerFrame = kDefaultClipmapPages;
        [Tooltip("Total candidate fields per camera per frame. Dense pages are composed in several parts.")]
        [Range(512, 32768)] public int sdfClipmapCandidatesPerFrame = kDefaultClipmapCandidates;
        [Tooltip("Upper bound on CPU BVH node visits for clipmap updates per camera per frame.")]
        [Range(4096, 262144)] public int sdfClipmapNodesPerFrame = kDefaultClipmapNodes;
        const int kDefaultSdfBulkUpdateInterval = 4;
        const int kDefaultClipmapPages = 96;
        const int kDefaultClipmapCandidates = 8192;
        const int kDefaultClipmapNodes = 65536;
        internal int SdfBulkUpdateInterval => sdfBulkUpdateInterval > 0 ? sdfBulkUpdateInterval : kDefaultSdfBulkUpdateInterval;
        internal int ClipmapPages => sdfClipmapPagesPerFrame > 0 ? sdfClipmapPagesPerFrame : kDefaultClipmapPages;
        internal int ClipmapCandidates => sdfClipmapCandidatesPerFrame > 0 ? sdfClipmapCandidatesPerFrame : kDefaultClipmapCandidates;
        internal int ClipmapNodes => sdfClipmapNodesPerFrame > 0 ? sdfClipmapNodesPerFrame : kDefaultClipmapNodes;
        [Tooltip("Allow cluster tessellation for materials that enable it.")]
        public bool tessellation;
        [Tooltip("Show microtriangles and count tessellated fragments in the geometry debug views.")]
        public bool tessellationDebug;
        [Tooltip("Cast shadows from displaced geometry. When disabled, base clusters cast ordinary shadows.")]
        public bool tessellationShadows = true;
        [Tooltip("Target screen-space edge length for tessellated cluster geometry.")]
        [Range(0.75f, 8f)] public float tessellationEdgePixels = 4f;
        internal float TessellationEdgePixels => tessellationEdgePixels > 0f ? Mathf.Clamp(tessellationEdgePixels, 0.75f, 8f) : 1f;
        public bool occlusionCulling = true;
        [Tooltip("Maximum projected diameter in render pixels for baked material impostors in camera views. Zero disables this LOD.")]
        [FormerlySerializedAs("impostorPixels")]
        [Range(0f, 48f)] public float impostorPixelSize = 12f;
        [Tooltip("Position quantization of cooked geometry, in bits across the largest mesh dimension. 14 bits keeps sub-millimeter precision on a 10 m tree. Changing it rebakes geometry.")]
        [Range(10, 16)] public int positionPrecision = 14;
        [Tooltip("Distance multiplier for terrain patch LOD ranges.")]
        [Range(0.5f, 8f)] public float terrainLodDistance = 3f;
        public RasterBackend rasterBackend = RasterBackend.Automatic;
        [Tooltip("Auto rasterizes small opaque and alpha-tested triangles in compute for D3D12 camera views with the native mesh shader backend.")]
        public SoftwareRasterMode softwareRaster = SoftwareRasterMode.Off;
        [Tooltip("Automatic uses D3D12 compute with a 64-bit visibility buffer when available. Unity selects the two-pass compute raster for comparison.")]
        public SoftwareComputeBackend softwareComputeBackend = SoftwareComputeBackend.Automatic;
        [Tooltip("Estimated screen-space triangle extent in render pixels below which Auto tries software rasterization.")]
        [Range(0.5f, 8f)] public float softwareTrianglePixels = 2f;
    }

    public enum VoxelCoverageMode
    {
        Opaque,
        Dithered,
        Stochastic
    }

    [Serializable]
    public sealed class FoliageDenoiseSettings
    {
        public bool enabled;
        [Tooltip("Maximum weight of valid foliage history.")]
        [Range(0f, 0.99f)] public float temporalWeight = 0.9f;
        [Tooltip("Limits history color using nearby foliage from the current frame. At zero, color clamping is disabled.")]
        [Range(0f, 1f)] public float temporalClamp = 0.25f;
        [Tooltip("Spatial filter radius in render pixels. At zero, only temporal filtering and reconstruction are used.")]
        [Range(0, 6)] public int spatialRadius = 2;
        [Tooltip("Stores temporal buffers at half resolution and reconstructs their result at render resolution.")]
        public bool halfResolution = true;
        [Tooltip("Additional voxel-only jitter in render pixels. Zero disables it. Uses the foliage temporal filter to resolve silhouettes.")]
        [Range(0f, 0.5f)] public float subpixelJitter;
        [Tooltip("Blend between the original voxel foliage and the denoised result.")]
        [Range(0f, 1f)] public float strength = 1f;
    }

    [Serializable]
    public sealed class FoliageSettings
    {
        public bool voxelFoliage = true;
        [Tooltip("Uses triangle LODs for all camera foliage. Shadow views can still use voxel foliage.")]
        public bool cameraTriangleFoliageOnly;
        [Tooltip("Scale of the allowed triangle LOD error for foliage instances in camera views. One uses the general Geometry setting.")]
        [Range(0.25f, 1f)] public float triangleErrorScale = 1f;
        internal float TriangleErrorScale => triangleErrorScale > 0f ? Mathf.Clamp(triangleErrorScale, 0.25f, 1f) : 1f;
        [Tooltip("Splats camera view voxels in compute instead of rasterizing their cube faces. Shadow views keep hardware rasterization.")]
        public bool softwareVoxelRaster = true;
        [Tooltip("Traces occupied 4x4x4 voxel bricks in the camera software rasterizer. Sparse or near-clipped clusters use splats.")]
        public bool voxelBrickRaster;
        [Tooltip("Splits software voxel depth work into near and far bins. The near bin writes depth before the far bin is dispatched.")]
        public bool frontToBackVoxelRaster = true;
        [Tooltip("Maximum projected voxel edge in pixels. The coarsest suitable voxel level is used once this threshold is met.")]
        [FormerlySerializedAs("voxelPixelSize")]
        [Range(0.25f, 8f)] public float voxelPixelError = 2f;
        internal float VoxelPixelError => Mathf.Max(0.25f, voxelPixelError);
        [Tooltip("How partially covered voxels are drawn. Opaque keeps voxels above the threshold and is fully stable. Dithered uses a fixed per-voxel pattern that preserves density without temporal noise. Stochastic re-randomizes every frame: smoothest under temporal anti-aliasing but noisy.")]
        public VoxelCoverageMode coverageMode = VoxelCoverageMode.Dithered;
        [Tooltip("Coverage at which a voxel is drawn. In Opaque mode it is a hard cutoff; in Dithered and Stochastic modes the jitter spreads around it. Lower values keep more partially covered voxels.")]
        [FormerlySerializedAs("opaqueThreshold")]
        [Range(0.02f, 0.98f)] public float coverageThreshold = 0.5f;
        [Tooltip("Strength of the per-pixel threshold jitter in Dithered and Stochastic modes. 0 draws partially covered voxels with a hard 50% threshold, 1 spreads coverage fully across pixels.")]
        [Range(0f, 1f)] public float jitterStrength = 1f;
        [Tooltip("Share of a pixel neighborhood that voxels must cover for the HiZ to treat it as solid foliage, so dense canopies occlude what is behind them. 1 keeps occlusion conservative.")]
        [Range(0.5f, 1f)] public float voxelOcclusionCoverage = 0.67f;
        [Tooltip("Occlusion tests software rasterized voxels one by one, so voxels hidden inside a partly visible cluster are skipped. Voxels hidden in the previous frame are retested in the second culling pass.")]
        public bool voxelOcclusionCulling = true;

        // Voxel pixels of a 3x3 neighborhood required by the foliage aware HiZ, 0 when disabled.
        public uint VoxelOcclusionSamples => voxelFoliage && !cameraTriangleFoliageOnly && voxelOcclusionCoverage < 1f ? (uint)Mathf.Clamp(Mathf.CeilToInt(voxelOcclusionCoverage * 9f), 1, 9) : 0u;

        public FoliageDenoiseSettings denoise = new FoliageDenoiseSettings();

        public float PackedCoverage
        {
            get
            {
                uint threshold = (uint)Mathf.RoundToInt(Mathf.Clamp01(coverageThreshold) * 255f);
                uint strength = (uint)Mathf.RoundToInt(Mathf.Clamp01(jitterStrength) * 255f);
                return BitConverter.Int32BitsToSingle((int)((uint)coverageMode | (threshold << 8) | (strength << 16)));
            }
        }
    }

    [Serializable]
    public sealed class ShadowSettings
    {
        public bool enabled = true;
        [Tooltip("Virtual Shadow Maps render the sun into a 16K clipmap per level, allocating 128x128 pages only where visible pixels need them, so shadow texels match screen pixels at every distance. Pages are cached across frames and re-rendered only where casters change. Cascaded Shadow Maps are used as a fallback when mesh shaders are unavailable or non-cluster renderers cast shadows.")]
        public ShadowTechnique technique = ShadowTechnique.VirtualShadowMaps;
        public ShadowFilter filter = ShadowFilter.PCSS;
        [Range(0f, 2f)] public float sunAngularRadius = 0.27f;
        [Range(1f, 24f)] public float blockerSearchRadius = 10f;
        [Tooltip("Stochastic blocker samples around the receiver. The center is checked separately to preserve contact shadows.")]
        [Range(1, 32)] public int blockerSamples = 8;
        [Range(1f, 32f)] public float maxPenumbra = 16f;
        [Tooltip("Distance in meters from the blocker before PCSS penumbra starts to blur. Also used when SMRT falls back to cascades.")]
        [Range(0f, 5f)] public float penumbraOffset = 0f;
        [Tooltip("Stochastic PCSS filter samples. Also used when SMRT falls back to cascades.")]
        [Range(1, 32)] public int penumbraSamples = 8;
        [Range(1, 8)] public int smrtRays = 4;
        [Range(1, 12)] public int smrtSteps = 6;
        [Tooltip("Closes light leaks where blockers at different depths overlap. At zero, the additional depth checks are disabled.")]
        [Range(0f, 1f)] public float smrtGapFill = 1f;
        [Range(0f, 0.99f)] public float filterTemporalWeight = 0.92f;
        [Range(0f, 1f)] public float filterTemporalClamp = 0.3f;
        [Range(0f, 16f)] public float maxDenoiseRadius = 7f;
        public bool filterHalfResolution;
        [Tooltip("Rays towards the sun disk per pixel and frame. The denoiser accumulates them over time.")]
        [Range(1, 64)] public int rayTracedSamples = 1;
        [Tooltip("Maximum distance from a receiver to a shadow caster.")]
        [Min(1f)] public float rayTracedDistance = 500f;
        [Tooltip("Physical pages shared by all clipmap levels. Each page is 128x128 texels and 64 KB.")]
        public VirtualPagePool virtualPagePool = VirtualPagePool._2048;
        [Tooltip("Clipmap level offset. Negative values select finer levels (sharper, more pages), positive values coarser levels.")]
        [Range(-2f, 2f)] public float virtualResolutionBias = 0f;
        [Tooltip("Maximum distance in meters from the camera where World Position Offset (wind) invalidates and animates Virtual Shadow Map pages. Set to 0 for 100% static cached VSM shadows.")]
        [Range(0f, 150f)] public float virtualWpoDistance = 20f;
        [Tooltip("Staggered frame interval for invalidating VSM pages under WPO (wind) instances. 1 = every frame, 4 = 1/4 of nearby instances per frame (~4x faster, smooth with temporal shadow filter).")]
        [Range(1, 8)] public int virtualWpoInterval = 4;
        [Range(1, 4)] public int cascadeCount = 4;
        public ShadowResolution resolution = ShadowResolution._2048;
        [Min(1f)] public float maxDistance = 500f;
        public Vector3 cascadeSplits = new Vector3(0.04f, 0.12f, 0.36f);
        [Range(0f, 4f)] public float depthBias = 1f;
        [Range(0f, 4f)] public float normalBias = 1f;
        [Tooltip("Distance towards the light that still casts into a cascade.")]
        [Min(10f)] public float casterExtent = 250f;
        [Tooltip("View Frustum fits each cascade tightly around the camera frustum slice and renders every cascade every frame. Camera Centered fits cascades around the camera position on a coarse grid: camera rotation never changes them, and a cascade is only re-rendered when the camera crosses a grid cell or the scene, light or settings change.")]
        public ShadowCascadeFit cascadeFit = ShadowCascadeFit.CameraCentered;
        [Tooltip("View Frustum fit: render cascades 3 and 4 every second and fourth frame, reusing the cached result in between.")]
        public bool staggerFarCascades = true;
        [Tooltip("Pixel error multiplier for cluster LOD selection in shadow views.")]
        [Range(1f, 8f)] public float lodBias = 2f;
    }

    public enum ShadowFilter
    {
        PCF = 0,
        PCSS = 1,
        SMRT = 2
    }

    public enum ShadowTechnique
    {
        CascadedShadowMaps,
        VirtualShadowMaps,
        RayTraced
    }

    public enum VirtualPagePool
    {
        _1024 = 1024,
        _2048 = 2048,
        _4096 = 4096
    }

    public enum ShadowCascadeFit
    {
        ViewFrustum,
        CameraCentered
    }

    public enum ShadowResolution
    {
        _1024 = 1024,
        _2048 = 2048,
        _4096 = 4096
    }

    public enum RayTracingBackend
    {
        [InspectorName("Unity DXR 1.1")]
        Unity = 0,
        [InspectorName("Native DXR 1.2")]
        NativeDXR = 1
    }

    public enum RayTracingGeometryMode
    {
        Proxies,
        SourceMeshes
    }

    [Serializable]
    public sealed class RayTracingSettings
    {
        public const int MinProxyMinTriangles = 256;
        public const int MaxProxyMinTriangles = 16000;
        public const float MinProxyCurveExponent = 0.2f;
        public const float MaxProxyCurveExponent = 0.9f;
        public const int MinProxyTriangleBudget = 1000;
        public const int MaxProxyTriangleBudget = 250000;
        const double kProxyDecimationThreshold = 0.9;

        // Ray start biases for prebaked decimated proxies vs exact source meshes.
        public const float DefaultProxyMinRayStart = 0.02f;
        public const float DefaultProxyRayStartPixels = 2.0f;
        public const float DefaultProxySecondaryRayStart = 0.05f;
        public const float DefaultSourceMinRayStart = 0.002f;
        public const float DefaultSourceRayStartPixels = 0.5f;
        public const float DefaultSourceSecondaryRayStart = 0.005f;

        // Streaming admission budget and atlas settings for RayTracingScene.
        public const int DefaultNewGeometriesPerRebuild = 16;
        public const int DefaultRebuildInterval = 4;
        public const int DefaultAlbedoAtlasResolution = 64;

        [Tooltip("Selects where hardware ray tracing runs. Native DXR 1.2 uses GRRP's native D3D12 backend with hardware Shader Execution Reordering (SM 6.9 or NVIDIA NVAPI), static BLAS compaction, and fast BLAS/TLAS refit (automatically falls back to Unity DXR 1.1 if unavailable). Unity DXR 1.1 uses Unity's built-in RayTracingAccelerationStructure.")]
        public RayTracingBackend backend = RayTracingBackend.NativeDXR;
        [Tooltip("Hardware Shader Execution Reordering (SM 6.9 or NVIDIA NVAPI). Groups incoherent secondary rays by hit material and miss status on the GPU to speed up Path Tracing. Available in Native DXR 1.2 mode.")]
        public bool shaderExecutionReordering = true;
        [Tooltip("Compacts static Bottom-Level Acceleration Structures (BLAS) in GPU memory to save ~40-55% BVH VRAM. Available in Native DXR 1.2 mode.")]
        public bool compactStaticBlas = true;
        [Tooltip("Enables incremental in-place TLAS and updatable BLAS refitting for moving or deforming geometry instead of full BVH rebuilds. Available exclusively in Native DXR 1.2 mode.")]
        public bool allowRefit = true;
        [Tooltip("Proxies traces prebaked simplified fallback meshes for fast BVH traversal. SourceMeshes traces the real source meshes directly without proxy simplification (recommended for Path Tracing and DLSS Ray Reconstruction).")]
        public RayTracingGeometryMode geometryMode = RayTracingGeometryMode.Proxies;
        [Tooltip("Meshes at or below this triangle count keep their original triangles in hardware ray tracing.")]
        [Range(MinProxyMinTriangles, MaxProxyMinTriangles)] public int proxyMinTriangles = 1000;
        [Tooltip("Power-law simplification curve exponent: target = min * (source / min)^exponent. Lower values decimate heavy meshes more aggressively (0.45 recommended for low-poly RT proxies; 0.50 is square-root).")]
        [Range(MinProxyCurveExponent, MaxProxyCurveExponent)] public float proxyCurveExponent = 0.45f;
        [Tooltip("Hard upper triangle cap for prebaked ray tracing fallback proxies (outside future RTX Mega Geometry). Leaves stay alpha tested cards.")]
        [Range(MinProxyTriangleBudget, MaxProxyTriangleBudget)] public int proxyTriangleBudget = 24000;
        [Tooltip("Bakes missing ray tracing geometry in the editor when a ray traced effect needs it.")]
        public bool autoBake = true;

        public bool UsesProxies => geometryMode == RayTracingGeometryMode.Proxies;
        public bool UsesSourceMeshes => geometryMode == RayTracingGeometryMode.SourceMeshes;
        public int ClampedMinTriangles => Mathf.Clamp(proxyMinTriangles, MinProxyMinTriangles, MaxProxyMinTriangles);
        public int ClampedTriangleBudget => Mathf.Max(ClampedMinTriangles, Mathf.Clamp(proxyTriangleBudget, MinProxyTriangleBudget, MaxProxyTriangleBudget));
        public float ClampedCurveExponent => Mathf.Clamp(proxyCurveExponent, MinProxyCurveExponent, MaxProxyCurveExponent);

        public void GetRayStartBias(out float minRayStart, out float rayStartPixels, out float secondaryRayStart)
        {
            if (UsesSourceMeshes)
            {
                minRayStart = DefaultSourceMinRayStart;
                rayStartPixels = DefaultSourceRayStartPixels;
                secondaryRayStart = DefaultSourceSecondaryRayStart;
            }
            else
            {
                minRayStart = DefaultProxyMinRayStart;
                rayStartPixels = DefaultProxyRayStartPixels;
                secondaryRayStart = DefaultProxySecondaryRayStart;
            }
        }

        public int EvaluateProxyBudget(long sourceTriangles)
        {
            if (sourceTriangles <= 0)
                return 0;
            if (UsesSourceMeshes)
                return (int)Math.Min(sourceTriangles, (long)int.MaxValue);
            int minTris = ClampedMinTriangles;
            int maxTris = ClampedTriangleBudget;
            if (sourceTriangles <= minTris)
                return (int)sourceTriangles;
            double scaled = minTris * Math.Pow((double)sourceTriangles / minTris, ClampedCurveExponent);
            int target = (int)Math.Round(scaled);
            int upper = (int)Math.Min(sourceTriangles, (long)maxTris);
            return Mathf.Clamp(target, minTris, upper);
        }

        public bool NeedsProxy(long sourceTriangles, out int targetTriangles)
        {
            targetTriangles = EvaluateProxyBudget(sourceTriangles);
            if (UsesSourceMeshes || sourceTriangles <= 0)
                return false;
            int maxTris = ClampedTriangleBudget;
            return targetTriangles < sourceTriangles &&
                (sourceTriangles > maxTris || targetTriangles <= (long)(sourceTriangles * kProxyDecimationThreshold));
        }
    }

    [Serializable]
    public sealed class QualitySettings
    {
        [Range(0.5f, 2f)] public float renderScale = 1f;
        [Range(0, 1024)] public int maxPunctualLights = 256;
    }

    [Serializable]
    sealed class LegacyIndirectLightingSettings
    {
        public bool enabled;
        public float intensity;
        public float traceDistance;
        public float sceneRadius;
        public int downsample;
    }

    [CreateAssetMenu(menuName = "Rendering/GRRP Asset", fileName = "GRRP Asset", order = 0)]
    public sealed class GRRPAsset : RenderPipelineAsset<GRRPPipeline>
    {
        public GeometrySettings geometry = new GeometrySettings();
        public FoliageSettings foliage = new FoliageSettings();
        public ShadowSettings shadows = new ShadowSettings();
        public LocalShadowSettings localShadows = new LocalShadowSettings();
        internal LocalShadowSettings LocalShadows => localShadows ??= new LocalShadowSettings();
        public RayTracingSettings rayTracing = new RayTracingSettings();
        internal RayTracingSettings RayTracing => rayTracing ??= new RayTracingSettings();
        public QualitySettings quality = new QualitySettings();
        public VolumeProfile defaultVolumeProfile;
        public Material defaultMaterialOverride;
        public Material defaultTerrainMaterialOverride;
        public GRRPDebugView debugView = GRRPDebugView.None;
        [Tooltip("Lit shades triangle colors with the scene lighting and shadows. Flat shows unlit triangle colors with a black outline on geometry silhouettes and depth breaks.")]
        public TriangleDebugMode triangleDebugMode = TriangleDebugMode.Flat;

        internal bool RayTracingDebug => debugView == GRRPDebugView.BVHNormals || debugView == GRRPDebugView.BVHAlbedo;
        internal bool LitTriangleDebug => debugView == GRRPDebugView.Triangles && triangleDebugMode == TriangleDebugMode.Lit;

        public override string renderPipelineShaderTag => GRRPPipeline.ShaderTag;

        [SerializeField, HideInInspector, FormerlySerializedAs("indirectLighting")]
        LegacyIndirectLightingSettings m_LegacyIndirectLighting;

        internal bool MigrateIndirectLighting(GlobalIllumination volume)
        {
            var legacy = m_LegacyIndirectLighting;
            if (legacy == null || legacy.sceneRadius < 8f)
                return false;
            volume.enabled.value = legacy.enabled;
            volume.intensity.value = legacy.intensity;
            volume.traceDistance.value = legacy.traceDistance;
            volume.sceneRadius.value = legacy.sceneRadius;
            volume.pixelSpacing.value = legacy.downsample;
            m_LegacyIndirectLighting = null;
            return true;
        }

        [NonSerialized] int m_StructureHash;

        int StructureHash => HashCode.Combine(geometry.pagePoolMegabytes, geometry.streamingMegabytesPerFrame, geometry.maxVisibleClusters);

        protected override void OnValidate()
        {
            int hash = StructureHash;
            if (hash == m_StructureHash && GRRPPipeline.Current != null)
                return;
            m_StructureHash = hash;
            base.OnValidate();
        }

        protected override RenderPipeline CreatePipeline() => new GRRPPipeline(this);

        public override Shader defaultShader => Shader.Find("GRRP/Lit");

        public override Material defaultMaterial => defaultMaterialOverride != null ? defaultMaterialOverride : base.defaultMaterial;

        public override Material defaultTerrainMaterial => defaultTerrainMaterialOverride != null ? defaultTerrainMaterialOverride : base.defaultTerrainMaterial;
    }
}
