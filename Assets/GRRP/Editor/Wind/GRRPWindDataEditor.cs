using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    [CustomEditor(typeof(GRRPWindData))]
    sealed class GRRPWindDataEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var data = (GRRPWindData)target;
            serializedObject.Update();

            EditorGUILayout.PropertyField(serializedObject.FindProperty("vegetationType"), new GUIContent("Vegetation Type"));

            // Submesh role overrides (from LOD0 / primary MeshFilter)
            MeshFilter mf = data.GetComponent<MeshFilter>();
            MeshRenderer mr = data.GetComponent<MeshRenderer>();
            if (mf == null)
            {
                mf = data.GetComponentInChildren<MeshFilter>();
                mr = mf != null ? mf.GetComponent<MeshRenderer>() : null;
            }

            if (mf != null && mf.sharedMesh != null)
            {
                int subCount = Mathf.Max(1, mf.sharedMesh.subMeshCount);
                SerializedProperty rolesProp = serializedObject.FindProperty("submeshRoles");
                if (rolesProp.arraySize != subCount)
                    rolesProp.arraySize = subCount;

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("Submesh Classification (Wood = 0 Flutter)", EditorStyles.boldLabel);
                Material[] mats = mr != null ? mr.sharedMaterials : null;
                for (int i = 0; i < subCount; i++)
                {
                    string matName = (mats != null && i < mats.Length && mats[i] != null) ? mats[i].name : $"Submesh {i}";
                    EditorGUILayout.PropertyField(rolesProp.GetArrayElementAtIndex(i), new GUIContent($"[{i}] {matName}"));
                }

                // Multi-material wind consistency check (e.g. Megaplant branches + leaves)
                if (mats != null && mats.Length > 1)
                    DrawMultiMaterialWarning(mats);
            }

            EditorGUILayout.Space(4);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("bakedData"), new GUIContent("Baked Wind Asset"));

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space(6);
            LODGroup lodGroup = data.GetComponent<LODGroup>();
            string bakeLabel = lodGroup != null
                ? "Bake Wind Data — All LODs (4 B/vertex)"
                : "Bake Wind Data (4 B/vertex)";
            if (GUILayout.Button(bakeLabel, GUILayout.Height(28)))
            {
                GRRPWindBaker.BakeForTarget(data);
            }

            if (data.bakedData != null)
            {
                GRRPWindBakeAsset b = data.bakedData;
                float kb = b.ByteSize / 1024f;
                int total = Mathf.Max(1, b.VertexCount);
                float woodPct = 100f * b.WoodVertexCount / total;
                float folPct = 100f * b.FoliageVertexCount / total;
                EditorGUILayout.HelpBox(
                    $"Baked ({b.VegetationType}) — {b.VertexCount:N0} verts ({kb:F1} KB)\n" +
                    $"Wood (no flutter): {woodPct:F0}%  |  Foliage: {folPct:F0}%  |  Islands: {b.IslandCount:N0}",
                    MessageType.Info);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    "Not baked yet. Click 'Bake Wind Data' to lock trunk/branch thickness and assign per-leaf flutter & phase.",
                    MessageType.None);
            }
        }

        static void DrawMultiMaterialWarning(Material[] mats)
        {
            var windMats = new List<Material>();
            int nonWindCount = 0;
            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m == null) continue;
                if (m.HasFloat("_WindStrength"))
                    windMats.Add(m);
                else
                    nonWindCount++;
            }

            if (windMats.Count > 0 && nonWindCount > 0)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.HelpBox(
                    "Mixed shaders detected: some submeshes use GRRP/WindLit while others do not. " +
                    "Assign GRRP/WindLit to BOTH branches and leaves so leaves stay attached to swaying branches (baked Wood has 0 flutter).",
                    MessageType.Warning);
            }

            if (windMats.Count > 1)
            {
                Material refMat = windMats[0];
                float refStr = refMat.GetFloat("_WindStrength");
                float refSpd = refMat.GetFloat("_WindSpeed");
                float refPhase = refMat.HasFloat("_WindPhaseSpread") ? refMat.GetFloat("_WindPhaseSpread") : 1f;
                float refMask = refMat.HasFloat("_WindMaskMode") ? refMat.GetFloat("_WindMaskMode") : 0f;
                bool mismatch = false;
                for (int i = 1; i < windMats.Count; i++)
                {
                    Material m = windMats[i];
                    if (!Mathf.Approximately(m.GetFloat("_WindStrength"), refStr) ||
                        !Mathf.Approximately(m.GetFloat("_WindSpeed"), refSpd) ||
                        (m.HasFloat("_WindPhaseSpread") && !Mathf.Approximately(m.GetFloat("_WindPhaseSpread"), refPhase)) ||
                        (m.HasFloat("_WindMaskMode") && !Mathf.Approximately(m.GetFloat("_WindMaskMode"), refMask)))
                    {
                        mismatch = true;
                        break;
                    }
                }
                if (mismatch)
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.HelpBox(
                        "Submesh WindLit materials have different Strength, Speed, Phase, or Mask Mode. " +
                        "Sync them so branches and leaves move in lockstep.",
                        MessageType.Warning);
                    if (GUILayout.Button($"Sync Wind Params from '{refMat.name}'"))
                    {
                        for (int i = 1; i < windMats.Count; i++)
                        {
                            Material m = windMats[i];
                            Undo.RecordObject(m, "Sync GRRP Wind Material Params");
                            m.SetFloat("_WindStrength", refStr);
                            m.SetFloat("_WindSpeed", refSpd);
                            if (m.HasFloat("_WindPhaseSpread")) m.SetFloat("_WindPhaseSpread", refPhase);
                            if (m.HasFloat("_WindMaskMode")) m.SetFloat("_WindMaskMode", refMask);
                            EditorUtility.SetDirty(m);
                        }
                    }
                }
            }
        }
    }
}
