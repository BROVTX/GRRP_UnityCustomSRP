using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Batchmode check of the sky in a light scene: renders noon, low sun, sunset and night with
    // volumetric clouds and saves the frames to Logs/grrp_sky.
    static class GRRPSkyTest
    {
        static readonly (string name, float elevation)[] s_Suns =
        {
            ("noon", 60f), ("afternoon", 20f), ("sunset", 2f), ("dusk", -3f), ("twilight", -6f), ("night", -14f), ("night_settled", -14f)
        };

        public static void Run()
        {
            string output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "grrp_sky"));
            Directory.CreateDirectory(output);
            RenderTexture target = null;
            VolumeProfile profile = null;
            try
            {
                EditorSceneManager.OpenScene("Assets/GRRPTest/GRRPTest.unity", OpenSceneMode.Single);
                Light sun = RenderSettings.sun;
                if (sun == null)
                    foreach (var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
                        if (light.type == LightType.Directional)
                            sun = light;
                if (sun == null)
                    throw new InvalidOperationException("GRRPTest has no directional light.");
                sun.color = Color.white;
                sun.useColorTemperature = false;
                Transform sunObject = sun.transform;

                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                profile.hideFlags = HideFlags.DontSave;
                var sky = profile.Add<Sky>(true);
                sky.mode.value = SkyMode.Physical;
                var clouds = profile.Add<Clouds>(true);
                clouds.enabled.value = true;
                // Fast adaptation so each sun angle is judged at the exposure a player would settle on.
                var exposure = profile.Add<Exposure>(true);
                exposure.mode.value = ExposureMode.Automatic;
                exposure.speedUp.value = 60f;
                exposure.speedDown.value = 60f;
                var volume = new GameObject("Sky Test Volume").AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 1000f;
                volume.sharedProfile = profile;

                var camera = new GameObject("Sky Test Camera").AddComponent<Camera>();
                Terrain terrain = Terrain.activeTerrain;
                Vector3 position = new Vector3(50.5f, 0f, 50.9f);
                if (terrain != null)
                    position.y = terrain.SampleHeight(position) + terrain.GetPosition().y + 1.7f;
                camera.transform.SetPositionAndRotation(position, Quaternion.Euler(-10f, 35f, 0f));
                camera.farClipPlane = 5000f;
                target = new RenderTexture(1280, 720, 0, GraphicsFormat.R8G8B8A8_SRGB);
                target.Create();
                camera.targetTexture = target;

                var fence = new uint[1];
                foreach (var (name, elevation) in s_Suns)
                {
                    sunObject.rotation = Quaternion.Euler(elevation, 20f, 0f);
                    foreach (bool cloudy in new[] { false, true })
                    {
                        clouds.enabled.value = cloudy;
                        for (int frame = 0; frame < 60; frame++)
                        {
                            GRRPPipeline.AdvanceFrame();
                            camera.Render();
                            GRRPPipeline.Current.World.Clusters.Counters.GetData(fence, 0, 0, 1);
                        }
                        Save(target, Path.Combine(output, name + (cloudy ? "_clouds" : "") + ".png"));
                    }
                    Vector3 transmittance = SkySystem.SunTransmittance(-sunObject.forward, sky);
                    Debug.Log($"GRRP sky test {name}: sun transmittance {transmittance}");
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorApplication.Exit(1);
            }
            finally
            {
                if (profile != null)
                    UnityEngine.Object.DestroyImmediate(profile);
                if (target != null)
                {
                    RenderTexture.active = null;
                    foreach (var camera in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None))
                        if (camera.targetTexture == target)
                            camera.targetTexture = null;
                    target.Release();
                    UnityEngine.Object.DestroyImmediate(target);
                }
            }
        }

        static void Save(RenderTexture texture, string path)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = texture;
            var image = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
            image.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            image.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(path, image.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(image);
        }
    }
}
