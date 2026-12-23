using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Profiling;

namespace GRRP
{
    // Statistics GRRP provides out of the box.
    static class BuiltinStatistics
    {
        const string Frame = "Frame";
        const string Gpu = "GPU Passes";
        const string Scene = "Scene";
        const string Memory = "Memory";
        const string Rendering = "Rendering";

        static readonly Color Green = new Color(0.46f, 0.9f, 0.52f);
        static readonly Color Cyan = new Color(0.42f, 0.82f, 1f);
        static readonly Color Yellow = new Color(1f, 0.83f, 0.38f);
        static readonly Color Orange = new Color(1f, 0.6f, 0.32f);
        static readonly Color Violet = new Color(0.78f, 0.6f, 1f);
        static readonly Color Pink = new Color(1f, 0.5f, 0.7f);
        static readonly Color Teal = new Color(0.36f, 0.9f, 0.8f);
        static readonly Color Blue = new Color(0.5f, 0.62f, 1f);
        static readonly Color Gray = new Color(0.85f, 0.87f, 0.9f);

        public static IEnumerable<StatisticDefinition> Create()
        {
            yield return StatisticDefinition.Number("frame.fps", "FPS", Frame,
                "Frames per second, from the time between rendered frames.",
                StatisticUnit.FramesPerSecond, Green, f => f.DeltaTime > 0f ? 1f / f.DeltaTime : float.NaN, f => f.TargetFrameRate)
                .WithFormat(FormatFps);
            yield return StatisticDefinition.Number("frame.time", "Frame Time", Frame,
                "Time between rendered frames.",
                StatisticUnit.Milliseconds, Cyan, f => f.DeltaTime > 0f ? f.DeltaTime * 1000f : float.NaN, f => f.BudgetMilliseconds);
            yield return StatisticDefinition.Number("frame.cpu.main", "CPU Main Thread", Frame,
                "Main thread work per frame. Needs Frame Timing Stats in the Player settings.",
                StatisticUnit.Milliseconds, Yellow, f => f.FrameTimingMilliseconds(t => t.cpuMainThreadFrameTime), f => f.BudgetMilliseconds)
                .Requires(StatisticRequirements.FrameTiming);
            yield return StatisticDefinition.Number("frame.cpu.render", "CPU Render Thread", Frame,
                "Render thread work per frame. Needs Frame Timing Stats in the Player settings.",
                StatisticUnit.Milliseconds, Orange, f => f.FrameTimingMilliseconds(t => t.cpuRenderThreadFrameTime), f => f.BudgetMilliseconds)
                .Requires(StatisticRequirements.FrameTiming);
            yield return StatisticDefinition.Number("frame.gpu", "GPU Frame", Frame,
                "GPU time of the frame. Uses Frame Timing Stats when available, otherwise the GPU time of all GRRP cameras.",
                StatisticUnit.Milliseconds, Violet, GpuFrame, f => f.BudgetMilliseconds, Profiling.Frame)
                .Requires(StatisticRequirements.FrameTiming);

            yield return Pass("gpu.raster", "Culling & Raster", "Cluster culling, HiZ and visibility rasterization.", Cyan, Profiling.ClusterCulling);
            yield return Pass("gpu.raster.visibility.cull", "Visibility Cull",
                "Camera culling and indirect argument generation across both visibility passes.", Green, Profiling.VisibilityCull);
            yield return Pass("gpu.raster.visibility.mesh", "Mesh Visibility Raster",
                "Native mesh raster for camera visibility across both passes.", Blue, Profiling.MeshVisibilityRaster);
            yield return Pass("gpu.raster.visibility.merge", "Software Raster Merge",
                "Native merge of software depth and visibility, including any triangle fallbacks.", Orange, Profiling.SoftwareRasterMerge);
            yield return Pass("gpu.raster.visibility.hiz", "Visibility HiZ",
                "Depth pyramid built between the two camera visibility passes.", Teal, Profiling.VisibilityHiZ);
            yield return Pass("gpu.raster.visibility.tessellation", "Visibility Tessellation",
                "Camera tessellation culling and rasterization of displaced geometry.", Violet, Profiling.VisibilityTessellation);
            yield return Pass("gpu.raster.software", "Software Raster",
                "Total time of the software rasterizer, including its subpasses below.", Cyan, SoftwareRasterizer.RasterSampler);
            yield return Pass("gpu.raster.software.clear", "Software Raster Clear",
                "Clearing the shared software depth and visibility targets.", Gray, SoftwareRasterizer.ClearSampler);
            yield return Pass("gpu.raster.voxel.bricks", "Voxel Brick Raster",
                "Depth and visibility of the brick path, including its local splat fallback.", Green, SoftwareRasterizer.VoxelBrickSampler);
            yield return Pass("gpu.raster.voxel.bricks.depth", "Voxel Brick Depth",
                "Brick depth raster, including the local splat fallback and ordered depth when enabled.", Green, SoftwareRasterizer.VoxelBrickDepthSampler);
            yield return Pass("gpu.raster.voxel.bricks.visibility", "Voxel Brick Visibility",
                "Brick visibility raster, including the local splat fallback.", Teal, SoftwareRasterizer.VoxelBrickVisibilitySampler);
            yield return Pass("gpu.raster.voxel.order", "Voxel Depth Binning",
                "Building the near and far bins for software voxel depth.", Orange, SoftwareRasterizer.VoxelOrderSampler);
            yield return Pass("gpu.raster.voxel.depth", "Voxel Splat Depth",
                "Voxel depth splats, including retest depth when front-to-back raster is enabled.", Green, SoftwareRasterizer.VoxelDepthSampler);
            yield return Pass("gpu.raster.voxel.visibility", "Voxel Splat Visibility",
                "Main voxel visibility splats across both camera passes.", Teal, SoftwareRasterizer.VoxelVisibilitySampler);
            yield return Pass("gpu.raster.voxel.retest", "Voxel Retests",
                "Retest preparation and visibility, plus retest depth when front-to-back raster is disabled.", Yellow, SoftwareRasterizer.VoxelRetestSampler);
            yield return Pass("gpu.raster.software.impostors", "Software Impostors",
                "Impostor depth and visibility in the software rasterizer.", Violet, SoftwareRasterizer.ImpostorSampler);
            yield return Pass("gpu.gbuffer", "Geometry", "Visibility, material resolve and the GBuffer, including culling and raster.", Blue, Profiling.GBuffer);
            yield return Pass("gpu.shadows", "Shadows", "Shadow maps and virtual shadow pages.", Gray, Profiling.Shadows);
            yield return Pass("gpu.gi", "Global Illumination", "Probe tracing, temporal accumulation and filtering of indirect light.", Yellow, Profiling.GlobalIllumination);
            yield return Pass("gpu.ao", "Ambient Occlusion", "Horizon based ambient occlusion and its denoising.", Teal, Profiling.AmbientOcclusion);
            yield return Pass("gpu.softshadows", "Soft Shadows", "Soft or ray traced sun shadows and their denoising.", Pink, Profiling.SoftShadows);
            yield return Pass("gpu.reflections", "Reflections", "Traced specular reflections, their temporal and spatial filter.", Teal, Profiling.Reflections);
            yield return Pass("gpu.clouds", "Clouds", "Volumetric cloud ray march, cloud shadows and accumulation.", Cyan, Profiling.Clouds);
            yield return Pass("gpu.foliage", "Voxel Foliage", "Temporal resolve of voxel foliage.", Green, Profiling.VoxelFoliage);
            yield return Pass("gpu.lighting", "Deferred Lighting", "Direct and indirect lighting of the GBuffer.", Orange, Profiling.Lighting);
            yield return Pass("gpu.sky", "Sky", "Sky and skybox drawing.", Blue, Profiling.Sky);
            yield return Pass("gpu.transparent", "Transparent", "Forward transparent objects.", Violet, Profiling.Transparent);
            yield return Pass("gpu.reconstruction", "Anti-aliasing & Upscaling", "Temporal anti-aliasing, DLSS or FSR.", Cyan, Profiling.Reconstruction);
            yield return Pass("gpu.post", "Post Processing", "Exposure, bloom, tonemapping and the final blit.", Pink, Profiling.Post);

            yield return StatisticDefinition.Number("scene.instances", "Instances", Scene,
                "Mesh instances rendered by GRRP.",
                StatisticUnit.Count, Gray, f => f.Pipeline != null ? f.Pipeline.InstanceCount : float.NaN);
            yield return StatisticDefinition.Number("scene.loading", "Loading Instances", Scene,
                "Instances whose geometry is still being built or streamed.",
                StatisticUnit.Count, Orange, f => f.Pipeline != null ? f.Pipeline.PendingInstanceCount : float.NaN);
            yield return StatisticDefinition.Number("scene.clusters", "Visible Clusters", Scene,
                "Clusters that passed culling for the Game camera, in both culling passes and all raster lists.",
                StatisticUnit.Count, Cyan, f => ClusterCount(f, counts => counts.total)).Requires(StatisticRequirements.VisibleClusters);
            yield return StatisticDefinition.Number("scene.voxels", "Visible Voxel Clusters", Scene,
                "Voxel foliage clusters that passed culling for the Game camera.",
                StatisticUnit.Count, Green, f => ClusterCount(f, counts => counts.voxels)).Requires(StatisticRequirements.VisibleClusters);
            yield return StatisticDefinition.Number("scene.softwareCandidates", "Software Triangle Candidates", Scene,
                "Triangle clusters routed to the software rasterizer for the Game camera.",
                StatisticUnit.Count, Blue, f => ClusterCount(f, counts => counts.softwareCandidates)).Requires(StatisticRequirements.VisibleClusters);
            yield return StatisticDefinition.Number("scene.softwareFallbacks", "Software Triangle Fallbacks", Scene,
                "Software triangle candidates resubmitted to the hardware rasterizer.",
                StatisticUnit.Count, Orange, f => ClusterCount(f, counts => counts.softwareFallbacks)).Requires(StatisticRequirements.VisibleClusters);
            yield return StatisticDefinition.Number("scene.materials", "Materials", Scene,
                "Materials in use by GRRP geometry.",
                StatisticUnit.Count, Violet, f => f.Pipeline != null ? f.Pipeline.ActiveMaterialCount : float.NaN);

            yield return StatisticDefinition.Number("memory.graphics", "Graphics Memory", Memory,
                "Graphics memory allocated by Unity, against the memory of the GPU.",
                StatisticUnit.Bytes, Teal, f => Profiler.GetAllocatedMemoryForGraphicsDriver() is long bytes && bytes > 0 ? bytes : float.NaN,
                f => SystemInfo.graphicsMemorySize > 0 ? SystemInfo.graphicsMemorySize * 1024f * 1024f : float.NaN);
            yield return StatisticDefinition.Number("memory.geometry", "Geometry Pages", Memory,
                "Resident geometry pages against the size of the page pool.",
                StatisticUnit.Count, Blue, f => f.Pipeline != null ? f.Pipeline.ResidentPages : float.NaN,
                f => f.Pipeline != null && f.Pipeline.PageCapacity > 0 ? f.Pipeline.PageCapacity : float.NaN);
            yield return StatisticDefinition.Number("memory.pageloads", "Pending Page Loads", Memory,
                "Geometry pages requested but not yet resident.",
                StatisticUnit.Count, Orange, f => f.Pipeline != null ? f.Pipeline.PendingPageLoads : float.NaN);
            yield return StatisticDefinition.Number("memory.shadows", "Virtual Shadow Memory", Memory,
                "Physical page pool of virtual shadow maps.",
                StatisticUnit.Bytes, Gray, f => f.Pipeline != null ? f.Pipeline.VirtualShadowBytes : float.NaN);
            yield return StatisticDefinition.Number("memory.total", "Allocated Memory", Memory,
                "Memory allocated by Unity on the CPU.",
                StatisticUnit.Bytes, Yellow, f => Profiler.GetTotalAllocatedMemoryLong());
            yield return StatisticDefinition.Number("memory.managed", "Managed Heap", Memory,
                "Memory used by the managed (C#) heap.",
                StatisticUnit.Bytes, Pink, f => Profiler.GetMonoUsedSizeLong());

            yield return StatisticDefinition.Text("render.resolution", "Resolution", Rendering,
                "Internal and output resolution of the Game camera.", Gray, Resolution, "2560\u00d71440 \u2192 3840\u00d72160 (67%)");
            yield return StatisticDefinition.Text("render.raster", "Raster Path", Rendering,
                "Whether geometry is rasterized with mesh shaders or the compute fallback.", Gray,
                f => f.Pipeline == null ? "GRRP inactive" : f.Pipeline.UsingMeshShaders ? "Mesh shaders" : "Compute fallback", "Mesh shaders");
            yield return StatisticDefinition.Text("render.gpu", "GPU", Rendering,
                "Name of the graphics device.", Gray, f => SystemInfo.graphicsDeviceName);
            yield return StatisticDefinition.Text("render.api", "Graphics API", Rendering,
                "Graphics API and driver version.", Gray, f => SystemInfo.graphicsDeviceVersion);
        }

        static string FormatFps(StatisticFrame frame, float value, float maximum)
        {
            if (float.IsNaN(value) || !NativeFrameGen.IsOpen)
                return null;
            FrameGenStatus fg = NativeFrameGen.GetStatus();
            if (!fg.IsOpen || fg.State != FrameGenState.Ready || fg.ActiveBackend == FrameGenBackend.Off || fg.PresentedFps <= 0.5f)
                return null;
            string backend = fg.ActiveBackend == FrameGenBackend.DLSSG ? "DLSS-G" : "FSR";
            int real = Mathf.RoundToInt(fg.RealFps > 0.5f ? fg.RealFps : value);
            int presented = Mathf.RoundToInt(fg.PresentedFps);
            return real.ToString(CultureInfo.InvariantCulture) + "->" + presented.ToString(CultureInfo.InvariantCulture) + " FPS(" + backend + ")";
        }

        static StatisticDefinition Pass(string id, string name, string description, Color color, UnityEngine.Rendering.ProfilingSampler sampler)
        {
            return StatisticDefinition.GpuTime(id, name, Gpu, description + " GPU time.", color, sampler);
        }

        static float GpuFrame(StatisticFrame frame)
        {
            float timing = frame.FrameTimingMilliseconds(t => t.gpuFrameTime);
            return float.IsNaN(timing) ? frame.GpuMilliseconds(Profiling.Frame) : timing;
        }

        static float ClusterCount(StatisticFrame frame, Func<VisibleClusterCounts, int> select)
        {
            GRRPWorld world = frame.Pipeline?.ExistingWorld;
            if (world == null || !world.Clusters.VisibleCounts.valid)
                return float.NaN;
            return select(world.Clusters.VisibleCounts);
        }

        static string Resolution(StatisticFrame frame)
        {
            CameraRenderer camera = frame.Camera;
            if (camera == null || camera.Width <= 0)
                return "n/a";
            string input = camera.Width + "×" + camera.Height;
            bool upscaled = camera.OutputWidth != camera.Width || camera.OutputHeight != camera.Height;
            bool downsampled = camera.DisplayWidth > 0 && (camera.OutputWidth != camera.DisplayWidth || camera.OutputHeight != camera.DisplayHeight);
            if (!upscaled && !downsampled)
                return input;
            if (downsampled)
            {
                int outPercent = Mathf.RoundToInt(100f * camera.OutputWidth / Mathf.Max(1, camera.DisplayWidth));
                if (!upscaled)
                    return input + " → " + camera.DisplayWidth + "×" + camera.DisplayHeight + " (" + outPercent + "%)";
                return input + " → " + camera.OutputWidth + "×" + camera.OutputHeight + " (" + outPercent + "%) → " + camera.DisplayWidth + "×" + camera.DisplayHeight;
            }
            int percent = Mathf.RoundToInt(100f * camera.Width / Mathf.Max(1, camera.OutputWidth));
            return input + " → " + camera.OutputWidth + "×" + camera.OutputHeight + " (" + percent + "%)";
        }
    }
}
