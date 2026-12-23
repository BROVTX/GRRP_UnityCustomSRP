using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    public class LitShaderGUI : ShaderGUI
    {
        enum SurfaceType
        {
            Opaque,
            Transparent
        }

        static readonly GUIContent s_Surface = new GUIContent("Surface", "Opaque surfaces use the mesh shader cluster path. Transparent surfaces are drawn with forward lighting.");
        static readonly GUIContent s_AlphaClip = new GUIContent("Alpha Clip", "Discard pixels below the cutoff. Clipped clusters are rasterized with alpha testing.");
        static readonly GUIContent s_TwoSided = new GUIContent("Two Sided");
        static readonly GUIContent s_Foliage = new GUIContent("Foliage", "Wrapped diffuse and light transmission. Enables voxel representations for distant instances.");

        static readonly GUIContent s_VoxelResolution = new GUIContent("Voxel Resolution",
            "Cells along the longest side at the finest baked level. For a mesh shared by multiple foliage materials, the largest request is used. Rebake after changing this setting.");
        static readonly int[] s_VoxelResolutions = MakeVoxelResolutions();
        static readonly GUIContent[] s_VoxelResolutionLabels = System.Array.ConvertAll(s_VoxelResolutions, n => new GUIContent(n.ToString()));

        static int[] MakeVoxelResolutions()
        {
            var resolutions = new List<int>();
            for (int value = VoxelBakeSettings.MinResolution; value <= VoxelBakeSettings.MaxResolution; value *= 2)
                resolutions.Add(value);
            return resolutions.ToArray();
        }

        public override void OnGUI(MaterialEditor editor, MaterialProperty[] properties)
        {
            Material material = editor.target as Material;
            MaterialProperty Find(string name) => FindProperty(name, properties, false);

            EditorGUILayout.LabelField("Surface Options", EditorStyles.boldLabel);
            MaterialProperty surface = Find("_Surface");
            MaterialProperty alphaClip = Find("_AlphaClip");
            MaterialProperty cull = Find("_Cull");
            EditorGUI.BeginChangeCheck();
            var surfaceType = (SurfaceType)EditorGUILayout.EnumPopup(s_Surface, (SurfaceType)surface.floatValue);
            bool clip = EditorGUILayout.Toggle(s_AlphaClip, alphaClip.floatValue > 0.5f);
            bool twoSided = EditorGUILayout.Toggle(s_TwoSided, Mathf.Approximately(cull.floatValue, 0f));
            if (EditorGUI.EndChangeCheck())
            {
                editor.RegisterPropertyChangeUndo("Surface Options");
                surface.floatValue = (float)surfaceType;
                alphaClip.floatValue = clip ? 1f : 0f;
                cull.floatValue = twoSided ? (float)CullMode.Off : (float)CullMode.Back;
                foreach (Object target in editor.targets)
                    UpdateKeywords((Material)target);
            }
            if (clip)
                editor.ShaderProperty(Find("_Cutoff"), "Alpha Cutoff");

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Surface Inputs", EditorStyles.boldLabel);
            editor.TexturePropertySingleLine(new GUIContent("Base Map"), Find("_BaseMap"), Find("_BaseColor"));
            editor.ShaderProperty(Find("_VertexColor"), new GUIContent("Vertex Color Tint", "Multiplies albedo by mesh vertex colors. Keep off for meshes that store wind or other data in vertex colors."));
            EditorGUI.BeginChangeCheck();
            editor.TexturePropertySingleLine(new GUIContent("Normal Map"), Find("_NormalMap"), Find("_NormalMap").textureValue != null ? Find("_NormalScale") : null);
            editor.TexturePropertySingleLine(new GUIContent("Mask Map", "R: metallic, G: occlusion, A: smoothness"), Find("_MaskMap"));
            editor.ShaderProperty(Find("_Metallic"), "Metallic");
            editor.ShaderProperty(Find("_Smoothness"), "Smoothness");
            if (Find("_MaskMap").textureValue != null)
                editor.ShaderProperty(Find("_OcclusionStrength"), "Occlusion");
            editor.ShaderProperty(Find("_Specular"), "Specular");
            bool emission = editor.EmissionEnabledProperty();
            if (emission)
                editor.TexturePropertyWithHDRColor(new GUIContent("Emission"), Find("_EmissionMap"), Find("_EmissionColor"), false);
            editor.TextureScaleOffsetProperty(Find("_BaseMap"));
            if (EditorGUI.EndChangeCheck())
                foreach (Object target in editor.targets)
                    UpdateKeywords((Material)target);

            MaterialProperty windStrength = Find("_WindStrength");
            if (windStrength != null)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Wind (Material Scale)", EditorStyles.boldLabel);
                editor.ShaderProperty(windStrength, new GUIContent("Flexibility / Strength", "Per-material sway amplitude in world meters, multiplied by the Environment/Wind Volume strength."));
                editor.ShaderProperty(Find("_WindSpeed"), new GUIContent("Speed Scale", "Per-material wind wave speed, multiplied by the Environment/Wind Volume speed."));
                editor.ShaderProperty(Find("_WindTurbulence"), new GUIContent("Turbulence Scale", "Per-material leaf and tip flutter, multiplied by the Environment/Wind Volume turbulence."));
                MaterialProperty maskMode = Find("_WindMaskMode");
                if (maskMode != null)
                {
                    EditorGUI.BeginChangeCheck();
                    int mode = EditorGUILayout.Popup(new GUIContent("Wind Mask", "How vertex flexibility is weighted: automatic mesh height (Y), vertex color R, UV.y, or Baked Wind RGBA (GRRP Wind Baker)."),
                        Mathf.Clamp(Mathf.RoundToInt(maskMode.floatValue), 0, 3),
                        new[] { "Height (Auto Y)", "Vertex Color R", "UV.y", "Baked Wind RGBA (Vertex Color)" });
                    if (EditorGUI.EndChangeCheck())
                    {
                        editor.RegisterPropertyChangeUndo("Wind Mask");
                        maskMode.floatValue = mode;
                    }
                }
                MaterialProperty phaseSpread = Find("_WindPhaseSpread");
                if (phaseSpread != null)
                    editor.ShaderProperty(phaseSpread, new GUIContent("Phase Variation", "Desynchronizes neighboring instances across wind wave phases."));
            }

            EditorGUILayout.Space();
            MaterialProperty tessellation = Find("_Tessellation");
            if (surfaceType == SurfaceType.Opaque && tessellation != null)
            {
                EditorGUILayout.LabelField("Displacement", EditorStyles.boldLabel);
                using (var change = new EditorGUI.ChangeCheckScope())
                {
                    editor.ShaderProperty(tessellation, new GUIContent("Tessellation", "Generates displaced microtriangles in the cluster Visibility Buffer. Requires resident base clusters and the native D3D12 backend."));
                    if (tessellation.floatValue > 0.5f || tessellation.hasMixedValue)
                    {
                        MaterialProperty height = Find("_DisplacementMap");
                        editor.TexturePropertySingleLine(new GUIContent("Height Map", "Linear height in the red channel."), height);
                        editor.TextureScaleOffsetProperty(height);
                        editor.ShaderProperty(Find("_DisplacementHeight"), new GUIContent("Height Amplitude", "In mesh-local units. Negative values invert the height."));
                        editor.ShaderProperty(Find("_DisplacementCenter"), new GUIContent("Height Center", "The height value that leaves the surface in place."));
                    }
                    if (change.changed && GRRPPipeline.Current?.ExistingWorld?.Scene is SceneSystem scene)
                        foreach (Object target in editor.targets)
                            scene.NotifyTessellationEdit((Material)target);
                }
                EditorGUILayout.Space();
            }
            EditorGUILayout.LabelField("Foliage", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            MaterialProperty foliage = Find("_Foliage");
            bool isFoliage = EditorGUILayout.Toggle(s_Foliage, foliage.floatValue > 0.5f);
            if (EditorGUI.EndChangeCheck())
            {
                editor.RegisterPropertyChangeUndo("Foliage");
                foliage.floatValue = isFoliage ? 1f : 0f;
            }
            MaterialProperty impostor = Find(MaterialRegistry.ImpostorProperty);
            if (impostor != null)
                editor.ShaderProperty(impostor, new GUIContent("Bake Distant Impostor",
                    "Includes this material in the mesh's multi-view impostor. Rebake the geometry after changing this option."));
            if (isFoliage)
            {
                editor.ShaderProperty(Find("_Translucency"), "Translucency");
                if (impostor != null)
                {
                    MaterialProperty resolution = Find(VoxelBakeSettings.ResolutionProperty);
                    using (var change = new EditorGUI.ChangeCheckScope())
                    {
                        bool mixed = EditorGUI.showMixedValue;
                        EditorGUI.showMixedValue = resolution.hasMixedValue;
                        int selected = EditorGUILayout.IntPopup(s_VoxelResolution, VoxelBakeSettings.NormalizeResolution(resolution.floatValue),
                            s_VoxelResolutionLabels, s_VoxelResolutions);
                        EditorGUI.showMixedValue = mixed;
                        if (change.changed)
                        {
                            editor.RegisterPropertyChangeUndo("Voxel Resolution");
                            resolution.floatValue = selected;
                        }
                    }
                    editor.ShaderProperty(Find("_VoxelDistance"), new GUIContent("Voxel Min Distance", "Optional minimum camera distance for voxels. 0 switches purely by projected voxel size."));
                }
            }
            if (impostor != null)
            {
                using (new EditorGUI.DisabledScope(GeometryBaker.ActiveJobs != 0))
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Bake Voxels"))
                        BakeSelected(editor, GeometryBaker.BakeStage.Voxels);
                    if (GUILayout.Button("Bake Impostors"))
                        BakeSelected(editor, GeometryBaker.BakeStage.Impostors);
                }
            }

            EditorGUILayout.Space();
            editor.RenderQueueField();
            editor.EnableInstancingField();
        }

        static void BakeSelected(MaterialEditor editor, GeometryBaker.BakeStage stage)
        {
            var selected = new HashSet<Material>();
            foreach (Object target in editor.targets)
                selected.Add((Material)target);
            EditorApplication.delayCall += () => GeometryBaker.BakeScene(selected, stage);
        }

        public override void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            Texture main = material.HasTexture("_MainTex") ? material.GetTexture("_MainTex") : null;
            Color color = material.HasColor("_Color") ? material.GetColor("_Color") : Color.white;
            base.AssignNewShaderToMaterial(material, oldShader, newShader);
            if (main != null && material.GetTexture("_BaseMap") == null)
                material.SetTexture("_BaseMap", main);
            if (oldShader != null && oldShader.name != newShader.name && material.HasColor("_BaseColor"))
                material.SetColor("_BaseColor", color);
            UpdateKeywords(material);
        }

        public override void ValidateMaterial(Material material) => UpdateKeywords(material);

        public static void UpdateKeywords(Material material)
        {
            bool transparent = material.GetFloat("_Surface") > 0.5f;
            bool clip = material.GetFloat("_AlphaClip") > 0.5f;
            CoreUtils.SetKeyword(material, "_ALPHATEST_ON", clip);
            CoreUtils.SetKeyword(material, "_NORMALMAP", material.GetTexture("_NormalMap") != null);
            CoreUtils.SetKeyword(material, "_MASKMAP", material.GetTexture("_MaskMap") != null);
            bool emission = material.globalIlluminationFlags != MaterialGlobalIlluminationFlags.EmissiveIsBlack && material.GetColor("_EmissionColor").maxColorComponent > 0f;
            CoreUtils.SetKeyword(material, "_EMISSION", emission);
            CoreUtils.SetKeyword(material, "_ALPHAPREMULTIPLY_ON", transparent);

            if (transparent)
            {
                material.SetOverrideTag("RenderType", "Transparent");
                material.SetFloat("_SrcBlend", (float)BlendMode.One);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0f);
                material.renderQueue = (int)RenderQueue.Transparent;
            }
            else
            {
                material.SetOverrideTag("RenderType", clip ? "TransparentCutout" : "Opaque");
                material.SetFloat("_SrcBlend", (float)BlendMode.One);
                material.SetFloat("_DstBlend", (float)BlendMode.Zero);
                material.SetFloat("_ZWrite", 1f);
                material.renderQueue = clip ? (int)RenderQueue.AlphaTest : (int)RenderQueue.Geometry;
            }
        }
    }
}
