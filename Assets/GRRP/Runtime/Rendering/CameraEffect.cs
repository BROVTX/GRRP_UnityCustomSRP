using System;
using UnityEngine.Rendering;

namespace GRRP
{
    enum CameraEffectStage { BeforeLighting, AfterLighting, AfterOpaque }

    // One instance per camera. BindLighting exposes optional deferred inputs to the lighting kernel.
    abstract class CameraEffect : IDisposable
    {
        public abstract CameraEffectStage Stage { get; }
        // Encloses all GPU work of the effect, so its cost can be measured as a whole.
        public abstract ProfilingSampler Sampler { get; }
        public virtual bool IsDebugView(CameraRenderer renderer) => false;
        // Declares the scene representations the effect traces this frame (SceneTracing.Request).
        // The camera prepares each once and exposes them as CameraRenderer.SceneTracing.
        public virtual void RequestSceneTracing(CameraRenderer renderer, SceneTracing tracing) {}
        public abstract void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer camera);
        public virtual void BindLighting(CommandBuffer cmd, UnityEngine.ComputeShader shader, int kernel) {}
        public virtual void ReleaseRuntimeResources() {}
        public abstract void Dispose();
    }
}
