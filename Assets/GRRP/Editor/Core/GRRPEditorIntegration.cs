using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    [InitializeOnLoad]
    static class GRRPEditorIntegration
    {
        static GRRPEditorIntegration()
        {
            HandleUtility.pickGameObjectCustomPasses += Pick;
            Selection.selectionChanged += SyncSelection;
            GRRPPipeline.Created += _ => SyncSelection();
            EditorApplication.delayCall += SyncSelection;
            EditorSceneManager.sceneSaving += (_, _) => GRRPPipeline.Current?.RestoreTerrainRendering();
            EditorSceneManager.sceneSaved += _ => GRRPPipeline.Current?.InvalidateTerrain();
            Undo.undoRedoPerformed += () => GRRPPipeline.Current?.InvalidateTerrain();
            ObjectChangeEvents.changesPublished += OnChangesPublished;
            EditorApplication.update += RepaintWhileLoading;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnEditorQuitting;
        }

        static void OnBeforeAssemblyReload()
        {
            NativeDlssRayReconstruction.ReleaseAllViewports(flushRenderThread: false);
            NativeRayTracing.ReleaseScene(flushRenderThread: false);
        }

        static void OnEditorQuitting()
        {
            NativeDlssRayReconstruction.ReleaseAllViewports(flushRenderThread: false);
            NativeRayTracing.ReleaseScene(flushRenderThread: false);
        }

        static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode)
            {
                if (GRRPPipeline.Current != null)
                {
                    GRRPPipeline.Current.ReleaseCameraRenderers();
                }
                else
                {
                    NativeDlssRayReconstruction.ReleaseAllViewports(flushRenderThread: true);
                    NativeRayTracing.ReleaseScene(flushRenderThread: true);
                }
            }
            else if (state == PlayModeStateChange.EnteredPlayMode || state == PlayModeStateChange.EnteredEditMode)
            {
                GRRPPipeline.Current?.RescanScene();
            }
        }

        static double s_NextRepaint;
        static double s_LastProgress;
        static long s_LastState;

        static void RepaintWhileLoading()
        {
            GRRPPipeline pipeline = GRRPPipeline.Current;
            double now = EditorApplication.timeSinceStartup;
            if (pipeline == null || EditorApplication.isPlaying || now < s_NextRepaint)
                return;
            bool pendingScene = pipeline.EditorViewHasPendingWork;
            if (!pendingScene && !pipeline.Streaming && GeometryBaker.ActiveJobs == 0)
                return;
            long state = pipeline.ResidentPages * 1000003L + pipeline.PendingPageLoads * 1009L + pipeline.InstanceCount + GeometryBaker.ActiveJobs * 7919L;
            if (state != s_LastState)
            {
                s_LastState = state;
                s_LastProgress = now;
            }
            else if (!pendingScene && now - s_LastProgress > 1.0)
                return;
            s_NextRepaint = now + 0.015;
            SceneView.RepaintAll();
            EditorApplication.QueuePlayerLoopUpdate();
        }

        static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            for (int i = 0; i < stream.length; i++)
            {
                if (stream.GetEventType(i) != ObjectChangeKind.ChangeAssetObjectProperties)
                    continue;
                stream.GetChangeAssetObjectPropertiesEvent(i, out var data);
                if (EditorUtility.EntityIdToObject(data.instanceId) is TerrainData)
                {
                    GRRPPipeline.Current?.InvalidateTerrain();
                    return;
                }
            }
        }

        static void SyncSelection()
        {
            GRRPPipeline pipeline = GRRPPipeline.Current;
            if (pipeline == null)
                return;
            pipeline.SetSelection(new List<GameObject>(Selection.gameObjects));
            SceneView.RepaintAll();
        }

        static GameObject Pick(Camera camera, int layers, Vector2 position, GameObject[] ignore, GameObject[] filter, out int materialIndex)
        {
            materialIndex = -1;
            GRRPPipeline pipeline = GRRPPipeline.Current;
            if (pipeline == null || camera == null || !pipeline.TryGetCameraVisibility(camera, out RenderTexture instanceMap))
                return null;

            Rect rect = camera.pixelRect;
            Vector2 pixel = HandleUtility.GUIPointToScreenPixelCoordinate(position) - rect.position;
            if (pixel.x < 0f || pixel.y < 0f || pixel.x >= rect.width || pixel.y >= rect.height)
                return null;
            int x = Mathf.Min(instanceMap.width - 1, Mathf.FloorToInt(pixel.x * instanceMap.width / rect.width));
            int y = Mathf.Min(instanceMap.height - 1, Mathf.FloorToInt((rect.height - pixel.y) * instanceMap.height / rect.height));

            var request = AsyncGPUReadback.Request(instanceMap, 0, x, 1, y, 1, 0, 1);
            request.WaitForCompletion();
            if (request.hasError)
                return null;
            uint index = request.GetData<uint>()[0];
            if (index == uint.MaxValue)
                return null;

            GameObject picked = pipeline.PickInstance(index);
            if (picked == null || (layers & (1 << picked.layer)) == 0)
                return null;
            if (ignore != null && System.Array.IndexOf(ignore, picked) >= 0)
                return null;
            if (filter != null && filter.Length > 0 && System.Array.IndexOf(filter, picked) < 0)
                return null;
            materialIndex = 0;
            return picked;
        }
    }
}
