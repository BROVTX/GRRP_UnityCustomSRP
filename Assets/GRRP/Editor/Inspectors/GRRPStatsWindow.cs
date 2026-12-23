using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    static class GRRPStatusGUI
    {
        public static void Draw()
        {
            GRRPPipeline pipeline = GRRPPipeline.Current;
            if (pipeline == null)
            {
                EditorGUILayout.HelpBox("GRRP is not the active render pipeline. Use Tools > GRRP > Setup Project.", MessageType.Warning);
                return;
            }

            if (pipeline.UsingMeshShaders)
                EditorGUILayout.HelpBox("Mesh shader raster is active (Direct3D 12).", MessageType.Info);
            else
                EditorGUILayout.HelpBox($"Mesh shaders unavailable: {pipeline.NativeState} {pipeline.NativeMessage}. Using the compute rasterizer.", MessageType.Warning);

            EditorGUILayout.LabelField("Instances", $"{pipeline.InstanceCount} active, {pipeline.PendingInstanceCount} loading");
            EditorGUILayout.LabelField("Geometry", $"{pipeline.GeometryResourceCount} meshes, {GeometryBaker.ActiveJobs} building");
            EditorGUILayout.LabelField("Page Pool", $"{pipeline.ResidentPages} / {pipeline.PageCapacity} pages, {pipeline.PendingPageLoads} pending");
            EditorGUILayout.LabelField("Materials", pipeline.ActiveMaterialCount.ToString());
            const double mb = 1024.0 * 1024.0;
            long driver = pipeline.GraphicsDriverBytes;
            string total = SystemInfo.graphicsMemorySize > 0 ? $" / {SystemInfo.graphicsMemorySize:N0} MB" : "";
            EditorGUILayout.LabelField("VRAM", driver > 0 ? $"{driver / mb:N0} MB{total} allocated by Unity" : "unavailable in this build");
            EditorGUI.indentLevel++;
            EditorGUILayout.LabelField("Geometry", $"{pipeline.GeometryResidentBytes / mb:N0} / {pipeline.GeometryPoolBytes / mb:N0} MB resident");
            EditorGUILayout.LabelField("Virtual Shadows", $"{pipeline.VirtualShadowBytes / mb:N0} MB");
            EditorGUI.indentLevel--;
            NativeRaster.RefreshStatus();
            NativeRaster.GetCounters(out uint recorded, out uint skipped, out uint errors);
            EditorGUILayout.LabelField("Native Raster", $"{recorded} passes, {skipped} skipped, {errors} errors");
            if (skipped > 0 || errors > 0)
                EditorGUILayout.HelpBox("Last native message: " + NativeRaster.Message, MessageType.Warning);

            NativeRayTracing.RefreshStatus();
            RayTracingScene rtScene = pipeline.ExistingWorld?.RayTracing;
            if (rtScene != null && rtScene.UsingNativeDXR)
            {
                NativeRayTracingInfo rtInfo = NativeRayTracing.Info;
                string tierLabel = rtInfo.RaytracingTier >= NativeRayTracing.RaytracingTier12 ? "Native DXR 1.2" : "Native DXR 1.1";
                string serBackend = rtInfo.SerMode == NativeRayTracing.SerModeSm69 ? "SM 6.9" : "NVAPI";
                string rtLabel = rtInfo.SerActive ? $"{tierLabel}, SER {serBackend}" : tierLabel;
                EditorGUILayout.LabelField("Ray Tracing", $"{rtLabel} ({rtInfo.BlasCount} BLAS, {rtInfo.TlasInstanceCount} inst)");
                EditorGUI.indentLevel++;
                EditorGUILayout.LabelField("Native AS Memory", $"{rtInfo.BlasAllocatedBytes / mb:0.#} MB BLAS ({rtInfo.BlasSavedBytes / mb:0.#} MB saved), {rtInfo.TlasAllocatedBytes / mb:0.#} MB TLAS");
                EditorGUILayout.LabelField("Native Refits", $"{rtInfo.TlasRefitCount} TLAS, {rtInfo.BlasRefitCount} BLAS ({rtInfo.UpdatableBlasCount} dynamic), {rtInfo.DispatchCount} dispatches");
                EditorGUI.indentLevel--;
                if (rtInfo.ErrorCount > 0)
                    EditorGUILayout.HelpBox("Last native RT message: " + rtInfo.Message, MessageType.Warning);
            }
            else if (rtScene != null && rtScene.Ready)
            {
                EditorGUILayout.LabelField("Ray Tracing", $"Unity DXR 1.1 ({rtScene.InstanceCount} inst, {rtScene.GeometryCount} meshes)");
            }
            else
            {
                EditorGUILayout.LabelField("Ray Tracing", RayTracingScene.Supported ? "Idle" : "Unsupported");
            }
        }
    }

    sealed class GRRPStatsWindow : EditorWindow
    {
        double m_NextRepaint;

        [MenuItem("Window/Rendering/GRRP Stats", priority = 2000)]
        [MenuItem("Tools/GRRP/Stats Window", priority = 60)]
        public static void Open() => GetWindow<GRRPStatsWindow>("GRRP Stats");

        void OnEnable() => EditorApplication.update += Tick;
        void OnDisable() => EditorApplication.update -= Tick;

        void Tick()
        {
            if (EditorApplication.timeSinceStartup < m_NextRepaint)
                return;
            m_NextRepaint = EditorApplication.timeSinceStartup + 0.5;
            Repaint();
        }

        void OnGUI()
        {
            GRRPStyles.Header("Status");
            GRRPStatusGUI.Draw();
            var asset = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline as GRRPAsset;
            if (asset == null)
                return;
            GRRPStyles.Header("Debug");
            EditorGUI.BeginChangeCheck();
            var view = (GRRPDebugView)EditorGUILayout.EnumPopup("Debug View", asset.debugView);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(asset, "GRRP Debug View");
                asset.debugView = view;
                EditorUtility.SetDirty(asset);
                SceneView.RepaintAll();
            }
            EditorGUILayout.Space(6f);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select Pipeline Asset"))
                    Selection.activeObject = asset;
                if (GUILayout.Button("Rescan Scene"))
                    GRRPPipeline.Current?.RescanScene();
            }
        }
    }
}
