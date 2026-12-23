using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    [CustomEditor(typeof(GRRPAsset))]
    sealed class GRRPAssetEditor : UnityEditor.Editor
    {
        static readonly string[] s_CascadeFilters = { "PCF", "PCSS" };

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            GRRPStyles.Header("Status");
            GRRPStatusGUI.Draw();

            GRRPStyles.Header("Geometry");
            SerializedProperty geometry = serializedObject.FindProperty("geometry");
            Field(geometry, "pixelError", "Triangle Pixel Error");
            Field(geometry, "tessellation", "Tessellation");
            using (new EditorGUI.DisabledScope(!geometry.FindPropertyRelative("tessellation").boolValue))
            {
                Field(geometry, "tessellationDebug", "Tessellation Debug");
                Field(geometry, "tessellationShadows", "Tessellation Shadows");
                Field(geometry, "tessellationEdgePixels", "Tessellation Edge Pixels");
            }
            Field(geometry, "impostorPixelSize", "Impostor Pixel Size");
            Field(geometry, "occlusionCulling", "Occlusion Culling");
            Field(geometry, "rasterBackend", "Raster Backend");
            Field(geometry, "softwareRaster", "Software Raster");
            Field(geometry, "softwareComputeBackend", "Software Compute Backend");
            using (new EditorGUI.DisabledScope(geometry.FindPropertyRelative("softwareRaster").intValue == (int)SoftwareRasterMode.Off))
                Field(geometry, "softwareTrianglePixels", "Software Triangle Pixels");
            Field(geometry, "terrainLodDistance", "Terrain LOD Distance");
            Field(geometry, "positionPrecision", "Position Precision (bits)");
            GRRPStyles.SubHeader("Memory");
            Field(geometry, "pagePoolMegabytes", "Page Pool (MB)");
            Field(geometry, "streamingMegabytesPerFrame", "Streaming per Frame (MB)");
            Field(geometry, "maxVisibleClusters", "Visible Cluster Capacity");
            GRRPStyles.SubHeader("Scene Loading");
            Field(geometry, "rendererRegistrationMilliseconds", "Registration Budget (ms)");
            Field(geometry, "renderersPerFrame", "Renderers per Frame");
            Field(geometry, "sdfBulkUpdateInterval", "SDF Bulk Update Interval");
            GRRPStyles.SubHeader("SDF Clipmap Budget");
            Field(geometry, "sdfClipmapPagesPerFrame", "Pages per Frame");
            Field(geometry, "sdfClipmapCandidatesPerFrame", "Candidates per Frame");
            Field(geometry, "sdfClipmapNodesPerFrame", "BVH Nodes per Frame");

            GRRPStyles.Header("Foliage");
            SerializedProperty foliage = serializedObject.FindProperty("foliage");
            Field(foliage, "triangleErrorScale", "Triangle LOD Error Scale");
            GRRPStyles.SubHeader("Voxels");
            Field(foliage, "voxelFoliage", "Enabled");
            using (new EditorGUI.DisabledScope(!foliage.FindPropertyRelative("voxelFoliage").boolValue))
            {
                Field(foliage, "cameraTriangleFoliageOnly", "Triangles Only in Camera");
                Field(foliage, "voxelBrickRaster", "Voxel Brick Raster");
                Field(foliage, "frontToBackVoxelRaster", "Front-to-Back Voxel Raster");
                Field(foliage, "voxelPixelError", "Voxel Pixel Error");
                Field(foliage, "voxelOcclusionCoverage", "Voxel Occlusion Coverage");
                SerializedProperty coverage = foliage.FindPropertyRelative("coverageMode");
                Field(foliage, "coverageMode", "Coverage");
                EditorGUI.indentLevel++;
                Field(foliage, "coverageThreshold", "Threshold");
                if (coverage.hasMultipleDifferentValues || (VoxelCoverageMode)coverage.enumValueIndex != VoxelCoverageMode.Opaque)
                    Field(foliage, "jitterStrength", "Jitter Strength");
                EditorGUI.indentLevel--;

                GRRPStyles.SubHeader("Denoise");
                SerializedProperty denoise = foliage.FindPropertyRelative("denoise");
                Field(denoise, "enabled", "Enabled");
                SerializedProperty denoiseEnabled = denoise.FindPropertyRelative("enabled");
                using (new EditorGUI.DisabledScope(!denoiseEnabled.boolValue && !denoiseEnabled.hasMultipleDifferentValues))
                {
                    Field(denoise, "temporalWeight", "Temporal Weight");
                    Field(denoise, "temporalClamp", "Temporal Color Clamp");
                    Field(denoise, "spatialRadius", "Spatial Radius (pixels)");
                    Field(denoise, "halfResolution", "Half Resolution");
                    Field(denoise, "subpixelJitter", "Subpixel Jitter (pixels)");
                    Field(denoise, "strength", "Strength");
                }
            }

            GRRPStyles.Header("Shadows");
            SerializedProperty shadows = serializedObject.FindProperty("shadows");
            Field(shadows, "enabled", "Enabled");
            using (new EditorGUI.DisabledScope(!shadows.FindPropertyRelative("enabled").boolValue))
            {
                SerializedProperty technique = shadows.FindPropertyRelative("technique");
                Field(shadows, "technique", "Technique");
                var selected = (ShadowTechnique)technique.enumValueIndex;
                if (!technique.hasMultipleDifferentValues && selected == ShadowTechnique.RayTraced)
                    DrawRayTracedShadows(shadows);
                else
                    DrawShadowMaps(shadows, technique);
            }

            GRRPStyles.Header("Local Shadows");
            var local = serializedObject.FindProperty("localShadows");
            Field(local, "enabled", "Enabled");
            using (new EditorGUI.DisabledScope(!local.FindPropertyRelative("enabled").boolValue))
            {
                SerializedProperty localFilter = local.FindPropertyRelative("filter");
                Field(local, "filter", "Filter");
                var localFilterMode = (LocalShadowFilter)localFilter.enumValueIndex;
                if (!localFilter.hasMultipleDifferentValues && localFilterMode == LocalShadowFilter.RayTraced)
                {
                    if (!RayTracingScene.Supported)
                        EditorGUILayout.HelpBox("Ray traced local shadows need inline ray tracing (DXR 1.1 on Direct3D 12). Shadow maps are used as fallback.", MessageType.Info);
                    GRRPStyles.SubHeader("Ray Tracing");
                    Field(local, "rayTracingMode", "Mode");
                    Field(local, "rayTracedLocalSamples", "Local Samples");
                    Field(local, "rayTracedGlobalSamples", "Global Budget (Rays)");
                    GRRPStyles.SubHeader("Denoise");
                    Field(local, "rayTracedDenoiseIterations", "Shadow Spatial Iterations");
                    Field(local, "rayTracedSpecDenoiseIterations", "Specular Spatial Iterations");
                    Field(local, "rayTracedTemporalWeight", "Temporal Weight");
                    Field(local, "rayTracedTemporalClamp", "Temporal Clamp");
                    Field(local, "rayTracedResolution", "Trace Resolution");
                }
                else
                {
                    Field(local, "atlasSize", "Atlas Size");
                    Field(local, "maxShadowedLights", "Maximum Shadowed Lights");
                    Field(local, "depthBias", "Depth Bias");
                    Field(local, "normalBias", "Normal Bias");
                    if (localFilterMode == LocalShadowFilter.PCSS)
                    {
                        Field(local, "blockerSamples", "Blocker Samples");
                        Field(local, "maxFilterRadius", "Maximum Penumbra (texels)");
                        Field(local, "penumbraOffset", "Penumbra Offset (m)");
                        Field(local, "pcssTemporalAccumulation", "Temporal Accumulation");
                        if (local.FindPropertyRelative("pcssTemporalAccumulation").boolValue)
                            Field(local, "pcssHistoryWeight", "History Weight");
                    }
                    else
                        Field(local, "pcfBlurRadius", "Blur Radius (texels)");
                    Field(local, "filterSamples", "Filter Samples");
                }
            }

            GRRPStyles.Header("Ray Tracing");
            SerializedProperty rayTracing = serializedObject.FindProperty("rayTracing");
            if (!RayTracingScene.Supported)
                EditorGUILayout.HelpBox("This device does not support hardware ray tracing (Direct3D 12 DXR 1.1/1.2). Ray traced effects use their software fallback.", MessageType.Info);
            Field(rayTracing, "backend", "Ray Tracing Engine");
            SerializedProperty rtBackendProp = rayTracing.FindPropertyRelative("backend");
            if (rtBackendProp != null && !rtBackendProp.hasMultipleDifferentValues && (RayTracingBackend)rtBackendProp.enumValueIndex == RayTracingBackend.NativeDXR)
            {
                EditorGUI.indentLevel++;
                Field(rayTracing, "shaderExecutionReordering", "Execution Reordering");
                Field(rayTracing, "compactStaticBlas", "Compact Static BLAS");
                Field(rayTracing, "allowRefit", "Incremental BVH Refit");
                EditorGUI.indentLevel--;
                SerializedProperty serProp = rayTracing.FindPropertyRelative("shaderExecutionReordering");
                DrawNativeRayTracingStatus(serProp == null || serProp.boolValue);
            }
            Field(rayTracing, "geometryMode", "Geometry Source");
            var rtGeometryMode = (RayTracingGeometryMode)rayTracing.FindPropertyRelative("geometryMode").enumValueIndex;
            RayTracingScene scene = GRRPPipeline.Current?.ExistingWorld?.RayTracing;
            if (rtGeometryMode == RayTracingGeometryMode.Proxies)
            {
                Field(rayTracing, "proxyMinTriangles", "Keep Original Below");
                Field(rayTracing, "proxyCurveExponent", "Simplification Curve");
                Field(rayTracing, "proxyTriangleBudget", "Max Proxy Triangles");
                DrawRayTracingProxyCurve(((GRRPAsset)target).RayTracing);
                Field(rayTracing, "autoBake", "Bake Automatically");
                if (scene != null && scene.InstanceCount > 0)
                    EditorGUILayout.LabelField("Scene", $"{scene.InstanceCount} instances, {scene.GeometryCount} geometries, {scene.MissingCount} waiting for bake");
                if (GUILayout.Button("Rebake Ray Tracing Proxies", GUILayout.Height(22f)))
                    RayTracingGeometryBaker.BakeOpenScenes();
            }
            else
            {
                if (scene != null && scene.InstanceCount > 0)
                {
                    string status = scene.MissingCount > 0
                        ? $"{scene.InstanceCount} instances, {scene.GeometryCount} meshes ({scene.MissingCount} unreadable)"
                        : $"{scene.InstanceCount} instances, {scene.GeometryCount} meshes";
                    EditorGUILayout.LabelField("Scene", status);
                }
                if (scene != null && GUILayout.Button("Rebuild Ray Tracing BVH", GUILayout.Height(22f)))
                    scene.Invalidate();
            }

            GRRPStyles.Header("Quality");
            SerializedProperty quality = serializedObject.FindProperty("quality");
            Field(quality, "renderScale", "Render Scale");
            Field(quality, "maxPunctualLights", "Max Punctual Lights");

            GRRPStyles.Header("Defaults");
            EditorGUILayout.PropertyField(serializedObject.FindProperty("defaultVolumeProfile"), new GUIContent("Volume Profile"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("defaultMaterialOverride"), new GUIContent("Material"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("defaultTerrainMaterialOverride"), new GUIContent("Terrain Material"));

            GRRPStyles.Header("Debug");
            SerializedProperty debugView = serializedObject.FindProperty("debugView");
            EditorGUILayout.PropertyField(debugView, new GUIContent("Debug View"));
            var view = (GRRPDebugView)debugView.enumValueIndex;
            if ((view == GRRPDebugView.BVHNormals || view == GRRPDebugView.BVHAlbedo) && !RayTracingScene.Supported)
                EditorGUILayout.HelpBox("BVH views require hardware ray tracing (Direct3D 12 DXR 1.1/1.2).", MessageType.Info);
            if (debugView.hasMultipleDifferentValues || view == GRRPDebugView.Triangles)
            {
                EditorGUI.indentLevel++;
                SerializedProperty mode = serializedObject.FindProperty("triangleDebugMode");
                EditorGUILayout.PropertyField(mode, new GUIContent("Shading", mode.tooltip));
                EditorGUI.indentLevel--;
            }
            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space(6f);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Bake Scene Geometry", GUILayout.Height(24f)))
                    GeometryBaker.BakeScene();
                if (GUILayout.Button("Clear Cache", GUILayout.Height(24f)))
                    GeometryBaker.ClearCache();
                if (GUILayout.Button("Stats", GUILayout.Height(24f)))
                    GRRPStatsWindow.Open();
            }
        }

        static void DrawNativeRayTracingStatus(bool serEnabled)
        {
            NativeRayTracing.RefreshStatus();
            NativeRayTracingInfo info = NativeRayTracing.Info;
            const double kBytesPerMegabyte = 1024.0 * 1024.0;
            if (info.State == NativeRayTracingState.Ready)
            {
                string tier = info.RaytracingTier >= NativeRayTracing.RaytracingTier12 ? "DXR 1.2" : "DXR 1.1";
                string serBackend = info.SerMode == NativeRayTracing.SerModeSm69
                    ? "SM 6.9"
                    : info.SerMode == NativeRayTracing.SerModeNvapi
                        ? "NVAPI"
                        : "DXR";
                string ser = info.SerActive
                    ? $"SER active ({serBackend})"
                    : info.SerSupported
                        ? (serEnabled ? $"SER ready ({serBackend})" : $"SER disabled ({serBackend})")
                        : !string.IsNullOrEmpty(info.Message)
                            ? info.Message
                            : info.SerCompiled
                                ? "SER unavailable on GPU driver"
                                : "SER not compiled (run Native~/Build.ps1)";
                double savedMb = info.BlasSavedBytes / kBytesPerMegabyte;
                string dynamicPart = info.UpdatableBlasCount > 0 ? $", {info.UpdatableBlasCount} dynamic" : string.Empty;
                EditorGUILayout.HelpBox(
                    $"{tier} — {ser}. BLAS: {info.BlasCount} ({info.CompactedBlasCount} compacted{dynamicPart}, {savedMb:0.#} MB saved), Refits: {info.TlasRefitCount} TLAS / {info.BlasRefitCount} BLAS.",
                    MessageType.Info);
            }
            else if (info.State == NativeRayTracingState.VersionMismatch || info.State == NativeRayTracingState.Missing)
            {
                EditorGUILayout.HelpBox(
                    $"{info.Message}. Falling back to Unity DXR 1.1 automatically.",
                    MessageType.Warning);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    $"Native DXR 1.2 unavailable ({info.State}): {info.Message}. Falling back to Unity DXR 1.1.",
                    MessageType.Info);
            }
        }

        static void DrawRayTracedShadows(SerializedProperty shadows)
        {
            if (!RayTracingScene.Supported)
                EditorGUILayout.HelpBox("Ray traced shadows need inline ray tracing. This device uses Virtual Shadow Maps instead.", MessageType.Info);
            GRRPStyles.SubHeader("Rays");
            Field(shadows, "rayTracedSamples", "Rays per Pixel");
            Field(shadows, "rayTracedDistance", "Max Ray Distance");
            Field(shadows, "sunAngularRadius", "Sun Angular Radius");
            GRRPStyles.SubHeader("Denoise");
            Field(shadows, "maxDenoiseRadius", "Max Denoise Radius (pixels)");
            Field(shadows, "filterTemporalWeight", "Temporal Weight");
            Field(shadows, "filterTemporalClamp", "Temporal Clamp");
            Field(shadows, "filterHalfResolution", "Half Resolution");
        }

        static void DrawShadowMaps(SerializedProperty shadows, SerializedProperty technique)
        {
            Field(shadows, "maxDistance", "Max Distance");
            SerializedProperty filter = shadows.FindPropertyRelative("filter");
            bool virtualMaps = (ShadowTechnique)technique.enumValueIndex == ShadowTechnique.VirtualShadowMaps;
            if (virtualMaps)
                EditorGUILayout.PropertyField(filter);
            else
                filter.enumValueIndex = EditorGUILayout.Popup("Filter", Mathf.Min(filter.enumValueIndex, 1), s_CascadeFilters);
            if (filter.enumValueIndex != (int)ShadowFilter.PCF)
            {
                GRRPStyles.SubHeader("Soft Shadow Filter");
                Field(shadows, "sunAngularRadius", "Sun Angular Radius");
                Field(shadows, "blockerSearchRadius", "Blocker Search (texels)");
                Field(shadows, "blockerSamples", "Blocker Samples");
                Field(shadows, "maxPenumbra", "Max Penumbra (texels)");
                bool smrt = virtualMaps && filter.enumValueIndex == (int)ShadowFilter.SMRT;
                Field(shadows, "penumbraOffset", smrt ? "Penumbra Offset (m, PCSS Fallback)" : "Penumbra Offset (m)");
                Field(shadows, "penumbraSamples", smrt ? "Penumbra Samples (PCSS Fallback)" : "Penumbra Samples");
                if (smrt)
                {
                    Field(shadows, "smrtRays", "Rays");
                    Field(shadows, "smrtSteps", "Samples per Ray");
                    Field(shadows, "smrtGapFill", "Gap Filling");
                }
                Field(shadows, "maxDenoiseRadius", "Max Denoise Radius (pixels)");
                Field(shadows, "filterTemporalWeight", "Temporal Weight");
                Field(shadows, "filterTemporalClamp", "Temporal Clamp");
                Field(shadows, "filterHalfResolution", "Half Resolution");
            }
            if (technique.hasMultipleDifferentValues || virtualMaps)
            {
                GRRPStyles.SubHeader("Virtual Shadow Maps");
                Field(shadows, "virtualPagePool", "Physical Pages");
                Field(shadows, "virtualResolutionBias", "Resolution Bias");
                Field(shadows, "virtualWpoDistance", "WPO Distance");
                Field(shadows, "virtualWpoInterval", "WPO Update Interval");
                GRRPStyles.SubHeader("Cascade Fallback");
            }
            Field(shadows, "resolution", "Resolution");
            Field(shadows, "cascadeCount", "Cascade Count");
            Field(shadows, "cascadeFit", "Cascade Fit");
            if ((ShadowCascadeFit)shadows.FindPropertyRelative("cascadeFit").enumValueIndex == ShadowCascadeFit.ViewFrustum)
            {
                EditorGUI.indentLevel++;
                Field(shadows, "staggerFarCascades", "Stagger Far Cascades");
                EditorGUI.indentLevel--;
            }
            CascadeSplitGUI.Draw(shadows.FindPropertyRelative("cascadeSplits"), shadows.FindPropertyRelative("cascadeCount").intValue, shadows.FindPropertyRelative("maxDistance").floatValue);
            GRRPStyles.SubHeader("Bias");
            Field(shadows, "depthBias", "Depth Bias");
            Field(shadows, "normalBias", "Normal Bias");
            Field(shadows, "casterExtent", "Caster Extent");
            Field(shadows, "lodBias", "Cluster LOD Bias");
        }

        static void Field(SerializedProperty parent, string name, string label)
        {
            SerializedProperty property = parent.FindPropertyRelative(name);
            if (property != null)
                EditorGUILayout.PropertyField(property, new GUIContent(label, property.tooltip));
        }

        const int kProxyCurveSteps = 40;
        static readonly long[] s_ProxyPreviewSamples = { 5000, 20000, 100000, 500000, 2000000 };
        static readonly Vector3[] s_ProxyCurvePoints = new Vector3[kProxyCurveSteps + 1];
        static readonly System.Text.StringBuilder s_ProxyPreviewBuilder = new System.Text.StringBuilder(128);

        static void DrawRayTracingProxyCurve(RayTracingSettings settings)
        {
            if (settings == null)
                return;
            Rect rect = GUILayoutUtility.GetRect(0f, 68f, GUILayout.ExpandWidth(true));
            rect = EditorGUI.IndentedRect(rect);
            if (Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(rect, new Color(0.12f, 0.13f, 0.15f, 1f));
                Rect plot = new Rect(rect.x + 6f, rect.y + 6f, Mathf.Max(1f, rect.width - 12f), Mathf.Max(1f, rect.height - 12f));
                float maxY = Mathf.Max(RayTracingSettings.MinProxyTriangleBudget, settings.ClampedTriangleBudget);

                Color gridColor = new Color(1f, 1f, 1f, 0.08f);
                for (int i = 1; i <= 3; i++)
                {
                    float y = plot.yMax - plot.height * (i * 0.25f);
                    EditorGUI.DrawRect(new Rect(plot.x, y, plot.width, 1f), gridColor);
                }

                const double kMinLog = 3.0; // 1,000
                const double kMaxLog = 6.30103; // 2,000,000
                for (int i = 0; i <= kProxyCurveSteps; i++)
                {
                    float t = i / (float)kProxyCurveSteps;
                    long src = (long)System.Math.Round(System.Math.Pow(10.0, kMinLog + (kMaxLog - kMinLog) * t));
                    int dst = settings.EvaluateProxyBudget(src);
                    float px = plot.x + t * plot.width;
                    float py = plot.yMax - Mathf.Clamp01(dst / maxY) * plot.height;
                    s_ProxyCurvePoints[i] = new Vector3(px, py, 0f);
                }
                Handles.BeginGUI();
                Handles.color = new Color(0.32f, 0.78f, 1f, 0.95f);
                Handles.DrawAAPolyLine(2.2f, s_ProxyCurvePoints);
                Handles.EndGUI();
            }

            var sb = s_ProxyPreviewBuilder;
            sb.Clear();
            for (int i = 0; i < s_ProxyPreviewSamples.Length; i++)
            {
                long src = s_ProxyPreviewSamples[i];
                int dst = settings.EvaluateProxyBudget(src);
                int pct = Mathf.Max(1, Mathf.RoundToInt(100f * dst / src));
                if (i > 0)
                    sb.Append("  |  ");
                sb.Append(FormatTris(src)).Append(" -> ").Append(FormatTris(dst)).Append(" (").Append(pct).Append("%)");
            }
            EditorGUILayout.LabelField("Curve Preview", sb.ToString(), EditorStyles.miniLabel);
        }

        static string FormatTris(long tris)
        {
            if (tris >= 1000000)
                return $"{tris / 1000000.0:0.#}M";
            if (tris >= 1000)
                return $"{tris / 1000.0:0.#}k";
            return tris.ToString();
        }
    }

    static class GRRPStyles
    {
        static GUIStyle s_Header;
        static GUIStyle s_SubHeader;

        static Color Accent => EditorGUIUtility.isProSkin ? new Color(0.36f, 0.62f, 0.95f) : new Color(0.16f, 0.42f, 0.8f);

        public static void Header(string title)
        {
            s_Header ??= new GUIStyle(EditorStyles.boldLabel) { fontSize = 12, padding = new RectOffset(8, 0, 0, 0), alignment = TextAnchor.MiddleLeft };
            EditorGUILayout.Space(8f);
            Rect rect = GUILayoutUtility.GetRect(1f, 22f, GUILayout.ExpandWidth(true));
            rect.xMin -= 4f;
            EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.05f) : new Color(0f, 0f, 0f, 0.06f));
            EditorGUI.DrawRect(new Rect(rect.x, rect.y, 3f, rect.height), Accent);
            GUI.Label(rect, title, s_Header);
            EditorGUILayout.Space(3f);
        }

        public static void SubHeader(string title)
        {
            s_SubHeader ??= new GUIStyle(EditorStyles.miniBoldLabel) { normal = { textColor = EditorGUIUtility.isProSkin ? new Color(0.7f, 0.7f, 0.7f) : new Color(0.35f, 0.35f, 0.35f) } };
            EditorGUILayout.Space(2f);
            EditorGUILayout.LabelField(title.ToUpperInvariant(), s_SubHeader);
        }
    }

    static class CascadeSplitGUI
    {
        static readonly Color[] s_Colors =
        {
            new Color(0.45f, 0.64f, 0.9f),
            new Color(0.48f, 0.78f, 0.5f),
            new Color(0.92f, 0.72f, 0.38f),
            new Color(0.86f, 0.45f, 0.45f)
        };

        static int s_Dragging = -1;

        public static void Draw(SerializedProperty splits, int count, float maxDistance)
        {
            count = Mathf.Clamp(count, 1, 4);
            Vector3 value = splits.vector3Value;
            float[] ratios = { value.x, value.y, value.z };
            for (int i = 0; i < 3; i++)
                ratios[i] = Mathf.Clamp01(ratios[i]);

            EditorGUILayout.Space(4f);
            Rect bar = GUILayoutUtility.GetRect(1f, 26f, GUILayout.ExpandWidth(true));
            bar = EditorGUI.IndentedRect(bar);
            int handles = count - 1;
            float previous = 0f;
            for (int i = 0; i < count; i++)
            {
                float end = i < handles ? ratios[i] : 1f;
                var segment = new Rect(bar.x + bar.width * previous, bar.y, bar.width * (end - previous), bar.height);
                EditorGUI.DrawRect(segment, s_Colors[i]);
                string label = $"{i}\n{(end - previous) * 100f:0.#}%";
                var style = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleCenter, normal = { textColor = new Color(0.08f, 0.08f, 0.08f) } };
                GUI.Label(segment, label, style);
                previous = end;
            }

            Event e = Event.current;
            for (int i = 0; i < handles; i++)
            {
                var handle = new Rect(bar.x + bar.width * ratios[i] - 3f, bar.y, 6f, bar.height);
                EditorGUI.DrawRect(new Rect(handle.x + 2f, handle.y, 2f, handle.height), new Color(0.1f, 0.1f, 0.1f, 0.9f));
                EditorGUIUtility.AddCursorRect(handle, MouseCursor.ResizeHorizontal);
                if (e.type == EventType.MouseDown && e.button == 0 && handle.Contains(e.mousePosition))
                {
                    s_Dragging = i;
                    e.Use();
                }
            }

            if (s_Dragging >= 0 && s_Dragging < handles)
            {
                if (e.type == EventType.MouseDrag)
                {
                    float min = s_Dragging > 0 ? ratios[s_Dragging - 1] + 0.01f : 0.01f;
                    float max = s_Dragging < handles - 1 ? ratios[s_Dragging + 1] - 0.01f : 0.99f;
                    ratios[s_Dragging] = Mathf.Clamp((e.mousePosition.x - bar.x) / bar.width, min, max);
                    e.Use();
                    GUI.changed = true;
                }
                else if (e.type == EventType.MouseUp)
                {
                    s_Dragging = -1;
                    e.Use();
                }
            }

            EditorGUI.indentLevel++;
            for (int i = 0; i < handles; i++)
            {
                float meters = ratios[i] * maxDistance;
                EditorGUI.BeginChangeCheck();
                meters = EditorGUILayout.FloatField(new GUIContent($"Cascade {i} End (m)", "Distance at which the next cascade starts."), meters);
                if (EditorGUI.EndChangeCheck())
                {
                    float min = i > 0 ? ratios[i - 1] + 0.01f : 0.01f;
                    float max = i < handles - 1 ? ratios[i + 1] - 0.01f : 0.99f;
                    ratios[i] = Mathf.Clamp(meters / Mathf.Max(maxDistance, 0.01f), min, max);
                    GUI.changed = true;
                }
            }
            EditorGUILayout.LabelField($"Cascade {count - 1} End (m)", maxDistance.ToString("0.##"));
            EditorGUI.indentLevel--;

            var result = new Vector3(ratios[0], ratios[1], ratios[2]);
            if (result != value)
                splits.vector3Value = result;
        }
    }
}
