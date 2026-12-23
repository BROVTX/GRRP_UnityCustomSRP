using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using UnityEngine;

namespace GRRP
{
    sealed partial class TerrainSystem
    {
        sealed class DetailLoad
        {
            public TreePart[][] parts;
            public List<Matrix4x4>[] placements;
            public Vector2Int[] patches;
            public int patch, patchSize, layer, instance;
            public int[] layers;
            public DetailInstanceTransform[] transforms;
        }

        void ClearDetails(Entry entry)
        {
            foreach (var batch in entry.details)
                m_Scene.RemoveBatch(batch);
            entry.details.Clear();
            entry.detailLoad = null;
        }

        static int DetailSignature(TerrainData data, GRRPTerrainDetailPrefabs overrides)
        {
            int signature = HashCode.Combine(data.GetInstanceID(), data.detailResolution, data.detailResolutionPerPatch,
                data.detailPrototypes.Length, data.size);
#if UNITY_EDITOR
            signature = signature * 31 + UnityEditor.EditorUtility.GetDirtyCount(data);
#endif
            return signature * 17 + (overrides != null ? overrides.Signature : 0);
        }

        void SyncDetails(Entry entry, Vector3 cameraPosition, ref int budget, long deadline)
        {
            Terrain terrain = entry.terrain;
            TerrainData data = terrain.terrainData;
            Matrix4x4 origin = terrain.transform.localToWorldMatrix;
            terrain.TryGetComponent(out GRRPTerrainDetailPrefabs overrides);
            int signature = DetailSignature(data, overrides);
            float density = terrain.detailObjectDensity;

            if (entry.detailsDirty || entry.detailSignature != signature || m_Scene.BatchSourcesChanged(entry.detailSources, entry.detailEpoch) ||
                entry.detailOrigin != origin || entry.detailDensity != density)
            {
                if (budget <= 0 || Stopwatch.GetTimestamp() >= deadline)
                    return;
                ClearDetails(entry);
                entry.detailsDirty = false;
                entry.detailSignature = signature;
                entry.detailEpoch = m_Scene.BatchSourceVersion;
                entry.detailOrigin = origin;
                entry.detailDensity = density;
                entry.detailLoad = density > 0f ? BeginDetails(data, overrides, cameraPosition - terrain.GetPosition()) : null;
                entry.detailSources.Clear();
                if (entry.detailLoad != null)
                    RecordVegetationSources(entry.detailLoad.parts, entry.detailSources);
            }

            entry.detailEpoch = m_Scene.BatchSourceVersion;
            DetailLoad load = entry.detailLoad;
            if (load == null || budget <= 0 || Stopwatch.GetTimestamp() >= deadline)
                return;

            Vector3 position = terrain.GetPosition();
            while (load.patch < load.patches.Length && budget > 0 && Stopwatch.GetTimestamp() < deadline)
            {
                Vector2Int patch = load.patches[load.patch];
                if (load.layers == null)
                {
                    int x = patch.x * load.patchSize;
                    int y = patch.y * load.patchSize;
                    int width = Mathf.Min(load.patchSize, data.detailWidth - x);
                    int height = Mathf.Min(load.patchSize, data.detailHeight - y);
                    load.layers = data.GetSupportedLayers(x, y, width, height);
                }

                if (load.layer == load.layers.Length)
                {
                    load.patch++;
                    load.layer = 0;
                    load.layers = null;
                    continue;
                }

                int layer = load.layers[load.layer];
                if ((uint)layer >= (uint)load.parts.Length || load.parts[layer].Length == 0)
                {
                    load.layer++;
                    continue;
                }

                load.transforms ??= data.ComputeDetailInstanceTransforms(patch.x, patch.y, layer, density, out _);
                if (load.instance == load.transforms.Length)
                {
                    load.transforms = null;
                    load.instance = 0;
                    load.layer++;
                    continue;
                }

                var placements = load.placements[layer] ??= new List<Matrix4x4>();
                int partCount = load.parts[layer].Length;
                int limit = Mathf.Min(load.transforms.Length, load.instance + Mathf.Max(1, budget / partCount));
                for (; load.instance < limit; load.instance++)
                {
                    var instance = load.transforms[load.instance];
                    placements.Add(Matrix4x4.TRS(position + new Vector3(instance.posX, instance.posY, instance.posZ),
                        Quaternion.AngleAxis(instance.rotationY * Mathf.Rad2Deg, Vector3.up),
                        new Vector3(instance.scaleXZ, instance.scaleY, instance.scaleXZ)));
                    budget -= partCount;
                }
            }

            FlushPlacements(terrain.gameObject, load.parts, load.placements, entry.details);
            if (load.patch == load.patches.Length)
                entry.detailLoad = null;
        }

        DetailLoad BeginDetails(TerrainData data, GRRPTerrainDetailPrefabs overrides, Vector3 camera)
        {
            DetailPrototype[] prototypes = data.detailPrototypes;
            if (prototypes.Length == 0 || data.detailWidth == 0 || data.detailHeight == 0)
                return null;
            var parts = new TreePart[prototypes.Length][];
            bool any = false;
            for (int i = 0; i < parts.Length; i++)
            {
                GameObject prefab = overrides != null ? overrides.PrefabFor(i) : null;
                if (prefab == null && prototypes[i].usePrototypeMesh)
                    prefab = prototypes[i].prototype;
                parts[i] = GetVegetationParts(prefab);
                any |= parts[i].Length != 0;
            }
            if (!any)
                return null;

            int patchSize = Mathf.Max(1, data.detailResolutionPerPatch);
            int columns = (data.detailWidth + patchSize - 1) / patchSize;
            int rows = (data.detailHeight + patchSize - 1) / patchSize;
            var patches = new Vector2Int[columns * rows];
            var distance = new float[patches.Length];
            Vector3 size = data.size;
            float stepX = size.x * patchSize / data.detailWidth;
            float stepZ = size.z * patchSize / data.detailHeight;
            for (int i = 0; i < patches.Length; i++)
            {
                var patch = new Vector2Int(i % columns, i / columns);
                patches[i] = patch;
                float dx = (patch.x + 0.5f) * stepX - camera.x;
                float dz = (patch.y + 0.5f) * stepZ - camera.z;
                distance[i] = dx * dx + dz * dz;
            }
            Array.Sort(distance, patches);
            return new DetailLoad { parts = parts, placements = new List<Matrix4x4>[parts.Length], patches = patches, patchSize = patchSize };
        }
    }
}
