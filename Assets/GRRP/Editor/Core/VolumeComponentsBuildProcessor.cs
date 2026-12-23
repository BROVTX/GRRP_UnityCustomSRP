using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    // Makes sure the default volume profile lists every GRRP volume component before a build, since
    // players only create the volume components found there.
    sealed class VolumeComponentsBuildProcessor : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            GRRPProjectSetup.EnsureVolumeComponents(GraphicsSettings.defaultRenderPipeline as GRRPAsset);
        }
    }
}
