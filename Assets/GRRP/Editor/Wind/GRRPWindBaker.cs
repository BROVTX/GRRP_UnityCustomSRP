using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP.Editor
{
    public static class GRRPWindBaker
    {
        static readonly int s_AlphaClipId = Shader.PropertyToID("_AlphaClip");

        static readonly string[] s_WoodKeywords =
        {
            "bark", "trunk", "wood", "branch", "stem", "log", "twig", "stump"
        };

        static readonly string[] s_FoliageKeywords =
        {
            "leaf", "leaves", "foliage", "frond", "needle", "grass", "weed", "fern", "petal", "flower", "blade", "moss", "ivy"
        };

        struct SharedWindBounds
        {
            public bool valid;
            public Vector3 min;
            public Vector3 max;
            public float maxRadius;
        }

        static SharedWindBounds ComputeMeshBounds(Mesh mesh)
        {
            var sb = new SharedWindBounds();
            if (mesh == null)
                return sb;
            using (Mesh.MeshDataArray dataArray = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                Mesh.MeshData src = dataArray[0];
                int vertexCount = src.vertexCount;
                if (vertexCount <= 0)
                    return sb;
                var positions = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
                try
                {
                    src.GetVertices(positions);
                    Vector3 bMin = positions[0];
                    Vector3 bMax = positions[0];
                    for (int i = 1; i < vertexCount; i++)
                    {
                        bMin = Vector3.Min(bMin, positions[i]);
                        bMax = Vector3.Max(bMax, positions[i]);
                    }
                    Vector2 centerXZ = new Vector2(0.5f * (bMin.x + bMax.x), 0.5f * (bMin.z + bMax.z));
                    float maxRadius = 0.01f;
                    for (int i = 0; i < vertexCount; i++)
                    {
                        float r = Vector2.Distance(new Vector2(positions[i].x, positions[i].z), centerXZ);
                        if (r > maxRadius) maxRadius = r;
                    }
                    sb.valid = true;
                    sb.min = bMin;
                    sb.max = bMax;
                    sb.maxRadius = maxRadius;
                }
                finally
                {
                    positions.Dispose();
                }
            }
            return sb;
        }

        public static GRRPWindBakeAsset BakeForTarget(GRRPWindData windData)
        {
            if (windData == null)
                return null;

            var targets = new List<(MeshFilter mf, MeshRenderer mr)>();
            LODGroup lodGroup = windData.GetComponent<LODGroup>();
            if (lodGroup != null)
            {
                LOD[] lods = lodGroup.GetLODs();
                var seen = new HashSet<MeshFilter>();
                for (int l = 0; l < lods.Length; l++)
                {
                    Renderer[] renderers = lods[l].renderers;
                    if (renderers == null) continue;
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        if (renderers[r] is MeshRenderer mr && mr.TryGetComponent(out MeshFilter mf) && mf.sharedMesh != null && seen.Add(mf))
                            targets.Add((mf, mr));
                    }
                }
            }
            if (targets.Count == 0)
            {
                MeshFilter mf = windData.GetComponent<MeshFilter>();
                MeshRenderer mr = windData.GetComponent<MeshRenderer>();
                if (mf == null || mf.sharedMesh == null)
                {
                    mf = windData.GetComponentInChildren<MeshFilter>();
                    mr = mf != null ? mf.GetComponent<MeshRenderer>() : null;
                }
                if (mf != null && mf.sharedMesh != null)
                    targets.Add((mf, mr));
            }
            if (targets.Count == 0)
            {
                Debug.LogWarning($"GRRP Wind Baker: No MeshFilter with a valid mesh found on '{windData.name}'.", windData);
                return null;
            }

            // Compute shared bounds from LOD0 so all LOD meshes bake identical wind weights and phases.
            SharedWindBounds sharedBounds = ComputeMeshBounds(targets[0].mf.sharedMesh);
            GRRPWindBakeAsset primaryAsset = null;
            var updatedMaterials = new HashSet<Material>();

            for (int t = 0; t < targets.Count; t++)
            {
                MeshFilter mf = targets[t].mf;
                MeshRenderer mr = targets[t].mr;
                Mesh mesh = mf.sharedMesh;
                Material[] materials = mr != null ? mr.sharedMaterials : Array.Empty<Material>();

                GRRPWindBakeAsset asset = (t == 0) ? windData.bakedData : null;
                bool created = false;
                if (asset == null || (asset.SourceMesh != null && !ReferenceEquals(asset.SourceMesh, mesh)))
                    asset = FindOrCreateBakeAsset(mesh, out created);

                BakeIntoAsset(mesh, materials, windData.vegetationType, windData.submeshRoles, asset, sharedBounds);
                EditorUtility.SetDirty(asset);
                if (created)
                    AssetDatabase.SaveAssets();
                else
                    AssetDatabase.SaveAssetIfDirty(asset);

                if (t == 0)
                    primaryAsset = asset;

                Mesh bakedMesh = CreateOrUpdateBakedMesh(mesh, asset);
                if (bakedMesh != null)
                {
                    Undo.RecordObject(mf, "Assign GRRP Wind Baked Mesh");
                    mf.sharedMesh = bakedMesh;
                    EditorUtility.SetDirty(mf);
                    GeometryBaker.Invalidate(bakedMesh);
                }

                if (mr != null)
                {
                    Material[] mats = mr.sharedMaterials;
                    for (int i = 0; i < mats.Length; i++)
                    {
                        if (mats[i] != null && mats[i].HasFloat("_WindMaskMode") && updatedMaterials.Add(mats[i]))
                        {
                            Undo.RecordObject(mats[i], "Set Wind Mask Mode to Baked RGBA");
                            mats[i].SetFloat("_WindMaskMode", 3f);
                            EditorUtility.SetDirty(mats[i]);
                        }
                    }
                }
            }

            Undo.RecordObject(windData, "Bake GRRP Wind Data");
            windData.bakedData = primaryAsset;
            EditorUtility.SetDirty(windData);
            SceneView.RepaintAll();
            return primaryAsset;
        }

        public static void BakeIntoAsset(
            Mesh mesh,
            Material[] materials,
            GRRPVegetationType type,
            GRRPWindSubmeshRole[] submeshRoles,
            GRRPWindBakeAsset targetAsset)
        {
            BakeIntoAsset(mesh, materials, type, submeshRoles, targetAsset, default);
        }

        static void BakeIntoAsset(
            Mesh mesh,
            Material[] materials,
            GRRPVegetationType type,
            GRRPWindSubmeshRole[] submeshRoles,
            GRRPWindBakeAsset targetAsset,
            SharedWindBounds sharedBounds)
        {
            if (mesh == null || targetAsset == null)
                return;

            using (Mesh.MeshDataArray dataArray = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                Mesh.MeshData src = dataArray[0];
                int vertexCount = src.vertexCount;
                if (vertexCount <= 0)
                    return;

                var positions = new NativeArray<Vector3>(vertexCount, Allocator.Temp);
                try
                {
                    src.GetVertices(positions);

                    // Use shared LOD0 bounds when baking a LODGroup so all LODs match seamlessly
                    Vector3 bMin;
                    Vector3 bMax;
                    Vector2 centerXZ;
                    float maxRadius;
                    if (sharedBounds.valid)
                    {
                        bMin = sharedBounds.min;
                        bMax = sharedBounds.max;
                        centerXZ = new Vector2(0.5f * (bMin.x + bMax.x), 0.5f * (bMin.z + bMax.z));
                        maxRadius = Mathf.Max(sharedBounds.maxRadius, 0.01f);
                    }
                    else
                    {
                        bMin = positions[0];
                        bMax = positions[0];
                        for (int i = 1; i < vertexCount; i++)
                        {
                            bMin = Vector3.Min(bMin, positions[i]);
                            bMax = Vector3.Max(bMax, positions[i]);
                        }
                        centerXZ = new Vector2(0.5f * (bMin.x + bMax.x), 0.5f * (bMin.z + bMax.z));
                        maxRadius = 0.01f;
                        for (int i = 0; i < vertexCount; i++)
                        {
                            float r = Vector2.Distance(new Vector2(positions[i].x, positions[i].z), centerXZ);
                            if (r > maxRadius) maxRadius = r;
                        }
                    }
                    Vector3 bSize = bMax - bMin;
                    float height = Mathf.Max(bSize.y, 0.01f);

                    // Spatial position welding + Union-Find for connected triangle islands
                    int[] parent = new int[vertexCount];
                    for (int i = 0; i < vertexCount; i++) parent[i] = i;

                    var posWeld = new Dictionary<long, int>(vertexCount);
                    for (int i = 0; i < vertexCount; i++)
                    {
                        Vector3 p = positions[i];
                        long key = HashPos(p);
                        if (posWeld.TryGetValue(key, out int first))
                            Union(parent, first, i);
                        else
                            posWeld.Add(key, i);
                    }

                    int submeshCount = Mathf.Max(1, src.subMeshCount);
                    var submeshResolved = new GRRPWindSubmeshRole[submeshCount];
                    for (int s = 0; s < submeshCount; s++)
                    {
                        GRRPWindSubmeshRole role = (submeshRoles != null && s < submeshRoles.Length)
                            ? submeshRoles[s]
                            : GRRPWindSubmeshRole.Auto;
                        if (role == GRRPWindSubmeshRole.Auto)
                        {
                            Material mat = (materials != null && s < materials.Length) ? materials[s] : null;
                            role = ClassifyMaterial(mat, type);
                        }
                        submeshResolved[s] = role;
                    }

                    // Track per-vertex submesh role (0 = Auto/unresolved, 1 = Wood, 2 = Foliage)
                    byte[] vertRole = new byte[vertexCount];
                    for (int s = 0; s < submeshCount; s++)
                    {
                        SubMeshDescriptor desc = src.GetSubMesh(s);
                        if (desc.topology != MeshTopology.Triangles || desc.indexCount < 3)
                            continue;

                        var indices = new NativeArray<int>(desc.indexCount, Allocator.Temp);
                        try
                        {
                            src.GetIndices(indices, s);
                            byte roleByte = (byte)submeshResolved[s];
                            for (int t = 0; t + 2 < indices.Length; t += 3)
                            {
                                int i0 = indices[t];
                                int i1 = indices[t + 1];
                                int i2 = indices[t + 2];
                                if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                                    continue;
                                Union(parent, i0, i1);
                                Union(parent, i1, i2);
                                if (roleByte != 0)
                                {
                                    vertRole[i0] = roleByte;
                                    vertRole[i1] = roleByte;
                                    vertRole[i2] = roleByte;
                                }
                            }
                        }
                        finally
                        {
                            indices.Dispose();
                        }
                    }

                    // Aggregate connected island stats
                    var islandMap = new Dictionary<int, int>(256);
                    var islandVertCount = new List<int>(256);
                    var islandMinY = new List<float>(256);
                    var islandMaxY = new List<float>(256);
                    var islandMinRad = new List<float>(256);
                    var islandMaxRad = new List<float>(256);
                    var islandWoodVotes = new List<int>(256);
                    var islandFoliageVotes = new List<int>(256);
                    var islandCenterSum = new List<Vector3>(256);

                    int[] vertIsland = new int[vertexCount];
                    for (int i = 0; i < vertexCount; i++)
                    {
                        int root = Find(parent, i);
                        if (!islandMap.TryGetValue(root, out int idx))
                        {
                            idx = islandVertCount.Count;
                            islandMap.Add(root, idx);
                            islandVertCount.Add(0);
                            islandMinY.Add(float.MaxValue);
                            islandMaxY.Add(float.MinValue);
                            islandMinRad.Add(float.MaxValue);
                            islandMaxRad.Add(0f);
                            islandWoodVotes.Add(0);
                            islandFoliageVotes.Add(0);
                            islandCenterSum.Add(Vector3.zero);
                        }
                        vertIsland[i] = idx;
                        Vector3 p = positions[i];
                        float rad = Vector2.Distance(new Vector2(p.x, p.z), centerXZ);
                        islandVertCount[idx]++;
                        if (p.y < islandMinY[idx]) islandMinY[idx] = p.y;
                        if (p.y > islandMaxY[idx]) islandMaxY[idx] = p.y;
                        if (rad < islandMinRad[idx]) islandMinRad[idx] = rad;
                        if (rad > islandMaxRad[idx]) islandMaxRad[idx] = rad;
                        islandCenterSum[idx] += p;
                        if (vertRole[i] == (byte)GRRPWindSubmeshRole.Wood) islandWoodVotes[idx]++;
                        else if (vertRole[i] == (byte)GRRPWindSubmeshRole.Foliage) islandFoliageVotes[idx]++;
                    }

                    int islandCount = islandVertCount.Count;
                    bool[] islandIsWood = new bool[islandCount];
                    float[] islandPhase = new float[islandCount];

                    for (int k = 0; k < islandCount; k++)
                    {
                        Vector3 centroid = islandCenterSum[k] / Mathf.Max(1, islandVertCount[k]);
                        islandPhase[k] = HashIslandPhase(centroid);

                        if (type == GRRPVegetationType.Grass)
                        {
                            islandIsWood[k] = false;
                        }
                        else if (islandWoodVotes[k] > islandFoliageVotes[k])
                        {
                            islandIsWood[k] = true;
                        }
                        else if (islandFoliageVotes[k] > islandWoodVotes[k])
                        {
                            islandIsWood[k] = false;
                        }
                        else
                        {
                            // Geometric fallback for single-material meshes:
                            // large islands anchored near the base are trunks/branches; small detached cards are foliage.
                            bool touchesBase = islandMinY[k] <= bMin.y + height * 0.18f;
                            float iHeight = islandMaxY[k] - islandMinY[k];
                            bool tallStructure = iHeight > height * 0.35f && islandVertCount[k] > vertexCount * 0.08f;
                            islandIsWood[k] = touchesBase || tallStructure;
                        }
                    }

                    // Pack minimal RGBA8 (4 bytes/vertex):
                    //   R = MainBend, G = BranchBend, B = LeafFlutter (0 on wood!), A = IslandPhase
                    byte[] packed = new byte[vertexCount * 4];
                    int woodVerts = 0;
                    int foliageVerts = 0;

                    for (int i = 0; i < vertexCount; i++)
                    {
                        Vector3 p = positions[i];
                        int isl = vertIsland[i];
                        bool isWood = vertRole[i] == (byte)GRRPWindSubmeshRole.Wood
                            || (vertRole[i] == 0 && islandIsWood[isl]);

                        float hNorm = Mathf.Clamp01((p.y - bMin.y) / height);
                        float rad = Vector2.Distance(new Vector2(p.x, p.z), centerXZ);
                        float radNorm = Mathf.Clamp01(rad / maxRadius);

                        float mainBend;
                        float branchBend;
                        float leafFlutter;

                        switch (type)
                        {
                            case GRRPVegetationType.Tree:
                                mainBend = Mathf.Pow(hNorm, 1.6f);
                                branchBend = radNorm * Smoothstep(0.10f, 0.48f, hNorm);
                                break;
                            case GRRPVegetationType.Grass:
                                mainBend = Mathf.Pow(hNorm, 1.5f);
                                branchBend = 0f;
                                break;
                            case GRRPVegetationType.Vine:
                                mainBend = Mathf.Pow(1f - hNorm, 1.35f);
                                branchBend = radNorm * 0.6f;
                                break;
                            default: // Bush
                                mainBend = Mathf.Pow(hNorm, 1.35f);
                                branchBend = radNorm * Smoothstep(0.05f, 0.35f, hNorm);
                                break;
                        }

                        if (isWood)
                        {
                            leafFlutter = 0f;
                            woodVerts++;
                        }
                        else
                        {
                            foliageVerts++;
                            if (type == GRRPVegetationType.Grass)
                            {
                                leafFlutter = Mathf.Pow(hNorm, 2.0f);
                            }
                            else
                            {
                                // Ramp flutter from island attachment edge (closest to trunk) to outer leaf tip
                                float span = Mathf.Max(islandMaxRad[isl] - islandMinRad[isl], 0.02f);
                                float localTip = Mathf.Clamp01((rad - islandMinRad[isl]) / span);
                                leafFlutter = Mathf.Lerp(0.35f, 1.0f, localTip) * Mathf.Lerp(0.45f, 1.0f, hNorm);
                            }
                        }

                        int o = i * 4;
                        packed[o + 0] = ToByte(mainBend);
                        packed[o + 1] = ToByte(branchBend);
                        packed[o + 2] = ToByte(leafFlutter);
                        packed[o + 3] = ToByte(islandPhase[isl]);
                    }

                    targetAsset.SetData(mesh, type, packed, woodVerts, foliageVerts, islandCount);
                }
                finally
                {
                    positions.Dispose();
                }
            }
        }

        static GRRPWindSubmeshRole ClassifyMaterial(Material mat, GRRPVegetationType type)
        {
            if (type == GRRPVegetationType.Grass)
                return GRRPWindSubmeshRole.Foliage;
            if (mat == null)
                return GRRPWindSubmeshRole.Auto;

            // Alpha-clipped materials are almost always leaves/foliage cards
            if ((mat.HasFloat(s_AlphaClipId) && mat.GetFloat(s_AlphaClipId) > 0.5f) ||
                mat.renderQueue >= (int)RenderQueue.AlphaTest)
                return GRRPWindSubmeshRole.Foliage;

            string lower = mat.name.ToLowerInvariant();
            for (int i = 0; i < s_WoodKeywords.Length; i++)
                if (lower.Contains(s_WoodKeywords[i]))
                    return GRRPWindSubmeshRole.Wood;

            for (int i = 0; i < s_FoliageKeywords.Length; i++)
                if (lower.Contains(s_FoliageKeywords[i]))
                    return GRRPWindSubmeshRole.Foliage;

            return GRRPWindSubmeshRole.Auto;
        }

        static Mesh CreateOrUpdateBakedMesh(Mesh sourceMesh, GRRPWindBakeAsset asset)
        {
            uint[] packed = asset != null ? asset.GetPackedUintArray() : null;
            if (sourceMesh == null || packed == null || packed.Length != sourceMesh.vertexCount)
                return null;

            string meshPath = AssetDatabase.GetAssetPath(sourceMesh);
            bool alreadyBaked = !string.IsNullOrEmpty(meshPath) && meshPath.EndsWith("_WindBaked.asset", StringComparison.OrdinalIgnoreCase);
            string dir = (!string.IsNullOrEmpty(meshPath) && meshPath.StartsWith("Assets/"))
                ? Path.GetDirectoryName(meshPath)
                : "Assets/GRRP_WindBakes";
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string baseName = SanitizeFileName(string.IsNullOrEmpty(sourceMesh.name) ? "Mesh" : sourceMesh.name);
            if (baseName.EndsWith("_WindBaked", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - "_WindBaked".Length);
            string outPath = alreadyBaked
                ? meshPath
                : Path.Combine(dir, $"{baseName}_WindBaked.asset").Replace('\\', '/');

            var colors = new Color32[packed.Length];
            for (int i = 0; i < packed.Length; i++)
            {
                uint c = packed[i];
                colors[i] = new Color32((byte)(c & 0xFFu), (byte)((c >> 8) & 0xFFu), (byte)((c >> 16) & 0xFFu), (byte)((c >> 24) & 0xFFu));
            }

            Mesh dst = AssetDatabase.LoadAssetAtPath<Mesh>(outPath);
            if (dst != null)
            {
                if (!ReferenceEquals(dst, sourceMesh))
                {
                    Mesh temp = UnityEngine.Object.Instantiate(sourceMesh);
                    EditorUtility.CopySerialized(temp, dst);
                    UnityEngine.Object.DestroyImmediate(temp);
                }
                dst.colors32 = colors;
                dst.UploadMeshData(false);
                EditorUtility.SetDirty(dst);
                AssetDatabase.SaveAssetIfDirty(dst);
                return dst;
            }

            dst = UnityEngine.Object.Instantiate(sourceMesh);
            dst.name = $"{baseName}_WindBaked";
            dst.colors32 = colors;
            dst.UploadMeshData(false);
            AssetDatabase.CreateAsset(dst, outPath);
            AssetDatabase.SaveAssets();
            return dst;
        }

        static GRRPWindBakeAsset FindOrCreateBakeAsset(Mesh mesh, out bool created)
        {
            string meshPath = AssetDatabase.GetAssetPath(mesh);
            string dir = (!string.IsNullOrEmpty(meshPath) && meshPath.StartsWith("Assets/"))
                ? Path.GetDirectoryName(meshPath)
                : "Assets/GRRP_WindBakes";

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string safeName = SanitizeFileName(string.IsNullOrEmpty(mesh.name) ? "Mesh" : mesh.name);
            string assetPath = Path.Combine(dir, $"{safeName}_WindBake.asset").Replace('\\', '/');

            GRRPWindBakeAsset existing = AssetDatabase.LoadAssetAtPath<GRRPWindBakeAsset>(assetPath);
            if (existing != null)
            {
                created = false;
                return existing;
            }

            var createdAsset = ScriptableObject.CreateInstance<GRRPWindBakeAsset>();
            AssetDatabase.CreateAsset(createdAsset, assetPath);
            created = true;
            return createdAsset;
        }

        static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < invalid.Length; i++)
                name = name.Replace(invalid[i], '_');
            return name.Trim();
        }

        static long HashPos(Vector3 p)
        {
            long x = Mathf.RoundToInt(p.x * 1000f);
            long y = Mathf.RoundToInt(p.y * 1000f);
            long z = Mathf.RoundToInt(p.z * 1000f);
            unchecked
            {
                return (x * 73856093L) ^ (y * 19349663L) ^ (z * 83492791L);
            }
        }

        // Purely spatial hash (independent of island index and LOD topology) so leaf clusters
        // at the same 3D position keep the same flutter phase across all LOD levels.
        static float HashIslandPhase(Vector3 centroid)
        {
            unchecked
            {
                uint h = (uint)(Mathf.RoundToInt(centroid.x * 4f) * 73856093
                    ^ Mathf.RoundToInt(centroid.y * 4f) * 19349663
                    ^ Mathf.RoundToInt(centroid.z * 4f) * 83492791);
                h ^= h >> 16;
                h *= 0x7feb352du;
                h ^= h >> 15;
                return 0.04f + 0.96f * ((h & 0xFFFFu) / 65535f);
            }
        }

        static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        static void Union(int[] parent, int a, int b)
        {
            int ra = Find(parent, a);
            int rb = Find(parent, b);
            if (ra != rb)
                parent[rb] = ra;
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(edge1 - edge0, 1e-5f));
            return t * t * (3f - 2f * t);
        }

        static byte ToByte(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(v) * 255f), 0, 255);
    }
}
