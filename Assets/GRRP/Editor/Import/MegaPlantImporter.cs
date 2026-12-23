using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor.Import
{
    [ScriptedImporter(4, new[] { "usd", "usdc" }, importQueueOffset: 100)]
    public sealed class MegaPlantImporter : ScriptedImporter
    {
        public enum ImportMode { Auto, Tree, Library }

        [Tooltip("Auto treats files ending with _Foliage or _Branches as branch libraries referenced by the trees; libraries produce no mesh.")]
        public ImportMode mode = ImportMode.Auto;

        [Tooltip("Uniform scale applied on top of the USD metersPerUnit.")]
        [Min(0.0001f)] public float scale = 1f;
        [Tooltip("Safety limit for the generated mesh. A full MegaPlants tree is 5-10M triangles.")]
        [Min(10000)] public int triangleBudget = 12_000_000;
        [Tooltip("Thin out leaves instead of failing when the tree exceeds the budget.")]
        public bool autoReduceLeaves = true;
        public bool includeLeaves = true;
        public bool includeDeadBranches = true;
        [Tooltip("Fraction of leaf instances kept before the budget is applied.")]
        [Range(0.02f, 1f)] public float leafDensity = 1f;
        [Tooltip("Smoothing angle for meshes without authored normals.")]
        [Range(0f, 180f)] public float normalSmoothingAngle = 60f;
        public ShadowCastingMode castShadows = ShadowCastingMode.On;

        [Tooltip("UE Dynamic Wind profile. Empty uses <name>_DynamicWind.json next to the USD file.")]
        public TextAsset windProfile;
        [Range(0f, 1f)] public float trunkWind = 0.35f;
        [Range(0f, 1f)] public float mainBranchWind = 0.15f;
        [Range(0f, 1f)] public float smallBranchWind = 0.3f;
        [Range(0f, 1f)] public float twigWind = 0.3f;
        [Range(0f, 1f)] public float leafWind = 0.35f;
        [Range(0.5f, 4f)] public float heightFalloff = 2f;

        [Tooltip("Material for bark slots. Empty generates a GRRP/Lit material from the USD preview surface.")]
        public Material barkMaterial;
        [Tooltip("Material for leaf slots. Empty generates a foliage GRRP/Lit material from the USD preview surface.")]
        public Material foliageMaterial;
        [Tooltip("Finest baked voxel grid for generated foliage materials. Rounds to the nearest supported power of two.")]
        [Range(VoxelBakeSettings.MinResolution, VoxelBakeSettings.MaxResolution)]
        public int voxelResolution = VoxelBakeSettings.MegaPlantDefaultResolution;
        [Range(0f, 1f)] public float smoothness = 0.25f;

        [Tooltip("Store repeated branches and twigs once and place them as GPU instances. A simplified proxy of the whole tree, cut from the cluster LOD hierarchy, is drawn far away and in the Unity fallback.")]
        public bool instancing = true;
        [Tooltip("Instanced prototypes smaller than this stay merged into the shared part.")]
        [Min(100)] public int minPartTriangles = 1500;
        [Tooltip("Triangle count of the far-distance proxy mesh.")]
        [Min(10000)] public int proxyTriangles = 1_000_000;

        public bool IsLibrary => mode == ImportMode.Library || (mode == ImportMode.Auto && IsLibraryName(Path.GetFileNameWithoutExtension(assetPath)));

        static bool IsLibraryName(string name) => name.EndsWith("_Foliage", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_Branches", StringComparison.OrdinalIgnoreCase);

        public string LastError { get; private set; }

        public override void OnImportAsset(AssetImportContext ctx)
        {
            string name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            var root = new GameObject(name);
            ctx.AddObjectToAsset("root", root);
            ctx.SetMainObject(root);
            if (IsLibrary)
                return;

            string fullPath = Path.GetFullPath(ctx.assetPath);
            Stage stage;
            try
            {
                stage = new Stage(fullPath);
            }
            catch (Exception e)
            {
                ctx.LogImportError($"Cannot read {ctx.assetPath}: {e.Message}");
                return;
            }

            var build = new BuildSettings
            {
                scale = scale,
                triangleBudget = triangleBudget,
                autoReduceLeaves = autoReduceLeaves,
                includeLeaves = includeLeaves,
                includeDead = includeDeadBranches,
                leafDensity = leafDensity,
                trunkStrength = trunkWind,
                group1Strength = mainBranchWind,
                group2Strength = smallBranchWind,
                branchStrength = twigWind,
                leafStrength = leafWind,
                heightExponent = heightFalloff,
                normalSmoothAngle = normalSmoothingAngle
            };
            LoadWind(ctx, fullPath, name, build);

            BuildResult result;
            try
            {
                result = MegaPlantBuilder.Build(stage, build, stage.PseudoRoot);
            }
            catch (BudgetException e)
            {
                ctx.LogImportError(e.Message);
                DependOnLayers(ctx, stage, fullPath);
                return;
            }
            catch (OutOfMemoryException)
            {
                ctx.LogImportError("Out of memory. Lower Triangle Budget or Leaf Density.");
                return;
            }
            DependOnLayers(ctx, stage, fullPath);
            foreach (var warning in result.warnings.Distinct().Take(20))
                ctx.LogImportWarning(warning);
            if (result.vertices.Length == 0)
            {
                ctx.LogImportError("No renderable geometry found.");
                return;
            }

            var usedSlots = Enumerable.Range(0, result.submeshes.Count).Where(i => result.submeshes[i].Length > 0).ToList();
            var generated = new Dictionary<string, Material>();
            var materials = new Material[usedSlots.Count];
            for (int i = 0; i < usedSlots.Count; i++)
                materials[i] = ResolveMaterial(ctx, fullPath, result.materials[usedSlots[i]], generated);

            AssemblyResult assembly = null;
            PartMesh proxy = null;
            float proxyError = 0f;
            if (instancing)
            {
                try
                {
                    assembly = MegaPlantBuilder.BuildAssembly(stage, build, stage.PseudoRoot, minPartTriangles);
                    long proxyTarget = Math.Min(proxyTriangles, Math.Max(1, result.triangles / 2));
                    if (assembly.instancedParts > 0 && assembly.uniqueTriangles + proxyTarget < result.triangles * 0.7)
                    {
                        proxy = MegaPlantProxy.Cut(result, usedSlots, proxyTarget, out proxyError, out string message);
                        if (proxy == null)
                            ctx.LogImportWarning($"Instancing disabled: {message}");
                    }
                }
                catch (OutOfMemoryException)
                {
                    ctx.LogImportWarning("Instancing disabled: out of memory while building parts.");
                }
                catch (BudgetException e)
                {
                    ctx.LogImportWarning($"Instancing disabled: {e.Message}");
                }
            }

            Mesh mesh = proxy != null
                ? CreateMesh(name, proxy.vertices, proxy.normals, proxy.colors, proxy.uv0, proxy.submeshes)
                : BuildMesh(name, result, usedSlots);
            ctx.AddObjectToAsset("mesh", mesh);

            root.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = root.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = materials;
            renderer.shadowCastingMode = castShadows;

            if (proxy != null)
                AddAssembly(ctx, fullPath, root, assembly, mesh.bounds, proxyError + result.prototypeError, generated);
        }

        void AddAssembly(AssetImportContext ctx, string fullPath, GameObject root, AssemblyResult assembly, Bounds bounds, float switchError, Dictionary<string, Material> generated)
        {
            var component = root.AddComponent<GRRPAssembly>();
            var parts = new List<GRRPAssembly.Part>();
            var placements = new List<Matrix4x4>();
            for (int p = 0; p < assembly.parts.Count; p++)
            {
                PartMesh part = assembly.parts[p];
                var slots = Enumerable.Range(0, part.submeshes.Count).Where(i => part.submeshes[i].Length > 0).ToList();
                if (slots.Count == 0)
                    continue;
                Mesh mesh = CreateMesh($"{root.name}_Part{p}", part.vertices, part.normals, part.colors, part.uv0, slots.Select(i => part.submeshes[i]).ToList());
                ctx.AddObjectToAsset("part" + p, mesh);
                parts.Add(new GRRPAssembly.Part
                {
                    mesh = mesh,
                    materials = slots.Select(i => ResolveMaterial(ctx, fullPath, assembly.materials[i], generated)).ToArray(),
                    placementStart = placements.Count,
                    placementCount = part.placements.Count
                });
                placements.AddRange(part.placements);
            }
            component.parts = parts.ToArray();
            component.placements = placements.ToArray();
            component.switchError = Mathf.Max(switchError, 1e-4f);
            component.bounds = bounds;
        }

        static Mesh CreateMesh(string name, Vector3[] vertices, Vector3[] normals, Color32[] colors, Vector2[] uv0, List<int[]> submeshes)
        {
            var mesh = new Mesh { name = name, indexFormat = vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetColors(colors);
            mesh.SetUVs(0, uv0);
            mesh.subMeshCount = submeshes.Count;
            for (int s = 0; s < submeshes.Count; s++)
                mesh.SetTriangles(submeshes[s], s, false);
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            return mesh;
        }

        static Mesh BuildMesh(string name, BuildResult result, List<int> usedSlots)
        {
            var mesh = new Mesh { name = name, indexFormat = result.vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(result.vertices);
            mesh.SetNormals(result.normals);
            mesh.SetColors(result.colors);
            mesh.SetUVs(0, result.uv0);
            mesh.subMeshCount = usedSlots.Count;
            for (int s = 0; s < usedSlots.Count; s++)
                mesh.SetTriangles(result.submeshes[usedSlots[s]], s, false);
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            return mesh;
        }

        Material ResolveMaterial(AssetImportContext ctx, string usdPath, MaterialInfo slot, Dictionary<string, Material> generated)
        {
            Material assigned = slot.foliage ? foliageMaterial : barkMaterial;
            if (assigned != null)
                return assigned;
            if (generated.TryGetValue(slot.name, out Material existing))
                return existing;

            var material = new Material(Shader.Find("GRRP/Lit")) { name = slot.name };
            Texture2D albedo = LoadTexture(ctx, usdPath, slot.diffuseTexture);
            Texture2D normal = LoadTexture(ctx, usdPath, slot.normalTexture);
            material.SetColor("_BaseColor", albedo != null ? Color.white : slot.hasDiffuse ? slot.diffuse.gamma : Color.gray);
            material.SetFloat("_Smoothness", smoothness);
            if (albedo != null)
                material.SetTexture("_BaseMap", albedo);
            if (normal != null)
            {
                material.SetTexture("_NormalMap", normal);
                material.EnableKeyword("_NORMALMAP");
            }
            if (slot.foliage)
            {
                material.SetFloat("_Cull", (float)CullMode.Off);
                material.SetFloat("_Foliage", 1f);
                material.SetFloat(VoxelBakeSettings.ResolutionProperty, VoxelBakeSettings.NormalizeResolution(voxelResolution));
                material.SetFloat("_VoxelDistance", 0f);
                material.doubleSidedGI = true;
                if (albedo != null)
                {
                    material.SetFloat("_AlphaClip", 1f);
                    material.EnableKeyword("_ALPHATEST_ON");
                }
            }
            ctx.AddObjectToAsset("material_" + slot.name, material);
            generated.Add(slot.name, material);
            return material;
        }

        static Texture2D LoadTexture(AssetImportContext ctx, string usdPath, string file)
        {
            if (string.IsNullOrEmpty(file))
                return null;
            string path = ProjectRelative(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(usdPath) ?? "", file.Trim('@'))));
            if (path == null)
                return null;
            ctx.DependsOnSourceAsset(path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        void LoadWind(AssetImportContext ctx, string usdPath, string name, BuildSettings build)
        {
            string path = windProfile != null ? Path.GetFullPath(AssetDatabase.GetAssetPath(windProfile)) : Path.Combine(Path.GetDirectoryName(usdPath) ?? "", name + "_DynamicWind.json");
            string relative = ProjectRelative(path);
            if (relative != null)
                ctx.DependsOnSourceAsset(relative);
            if (!File.Exists(path))
                return;
            try
            {
                var json = JsonUtility.FromJson<WindJson>(File.ReadAllText(path));
                if (json?.Joints == null)
                    return;
                foreach (var joint in json.Joints)
                    if (!string.IsNullOrEmpty(joint.JointName) && joint.SimulationGroupIndex >= 0)
                        build.jointGroups[joint.JointName] = joint.SimulationGroupIndex;
                build.groundCover = json.bIsGroundCover;
            }
            catch (Exception e)
            {
                ctx.LogImportWarning($"Cannot read wind profile {path}: {e.Message}");
            }
        }

        static void DependOnLayers(AssetImportContext ctx, Stage stage, string self)
        {
            foreach (var file in stage.LayerFiles.Concat(stage.MissingFiles))
            {
                if (string.Equals(file, self, StringComparison.OrdinalIgnoreCase))
                    continue;
                string relative = ProjectRelative(file);
                if (relative != null)
                    ctx.DependsOnSourceAsset(relative);
            }
        }

        static string ProjectRelative(string fullPath)
        {
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/') + "/";
            fullPath = fullPath.Replace('\\', '/');
            return fullPath.StartsWith(project, StringComparison.OrdinalIgnoreCase) ? fullPath.Substring(project.Length) : null;
        }
    }
}
