using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    public sealed class GRRPWindBakerWindow : EditorWindow
    {
        GRRPVegetationType m_Type = GRRPVegetationType.Bush;

        [MenuItem("Tools/GRRP/Wind Baker")]
        static void Open()
        {
            var win = GetWindow<GRRPWindBakerWindow>("GRRP Wind Baker");
            win.minSize = new Vector2(320f, 160f);
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Batch Wind Data Baker (4 Bytes/Vertex)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Select one or more vegetation GameObjects in the Scene or Prefabs in the Project, choose the vegetation type, and bake minimal per-vertex wind data (Main Bend, Branch Bend, Leaf-Only Flutter, Island Phase).",
                MessageType.Info);

            m_Type = (GRRPVegetationType)EditorGUILayout.EnumPopup("Vegetation Type", m_Type);
            EditorGUILayout.Space(8);

            GameObject[] selected = Selection.gameObjects;
            using (new EditorGUI.DisabledScope(selected == null || selected.Length == 0))
            {
                if (GUILayout.Button($"Bake Selected ({selected?.Length ?? 0})", GUILayout.Height(30)))
                {
                    int baked = 0;
                    foreach (GameObject go in selected)
                    {
                        MeshFilter[] filters = go.GetComponentsInChildren<MeshFilter>(true);
                        foreach (MeshFilter mf in filters)
                        {
                            if (mf.sharedMesh == null) continue;
                            GRRPWindData data = mf.GetComponent<GRRPWindData>();
                            if (data == null)
                                data = Undo.AddComponent<GRRPWindData>(mf.gameObject);
                            data.vegetationType = m_Type;
                            if (GRRPWindBaker.BakeForTarget(data) != null)
                                baked++;
                        }
                    }
                    Debug.Log($"GRRP Wind Baker: Baked wind data for {baked} mesh(es) as {m_Type}.");
                }
            }
        }
    }
}
