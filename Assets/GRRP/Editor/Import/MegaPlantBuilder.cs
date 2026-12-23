using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace GRRP.Editor.Import
{
    [Serializable]
    internal sealed class WindJson
    {
        [Serializable] public sealed class Joint { public string JointName; public int SimulationGroupIndex; }
        public Joint[] Joints;
        public bool bIsGroundCover;
        public float GustAttenuation;
    }

    internal sealed class BuildSettings
    {
        public float scale = 1;
        public bool includeLeaves = true, includeDead = true, secondaryUV;
        public float leafDensity = 1;
        public long triangleBudget = 2_000_000;
        public bool autoReduceLeaves = true;
        public float trunkStrength = .35f, group1Strength = .15f, group2Strength = .3f, branchStrength = .3f, leafStrength = .35f, heightExponent = 2;
        public float normalSmoothAngle = 60;
        public Dictionary<string, int> jointGroups = new Dictionary<string, int>();
        public bool groundCover;
        public float prototypeError = 0.01f;
    }

    internal sealed class MaterialInfo
    {
        public string name;
        public Color diffuse = new Color(.5f, .5f, .5f);
        public bool hasDiffuse;
        public string diffuseTexture, normalTexture;
        public bool foliage;
    }

    internal sealed class BudgetException : Exception { public BudgetException(string message) : base(message) { } }

    internal sealed class PartMesh
    {
        public Vector3[] vertices, normals;
        public Color32[] colors;
        public Vector2[] uv0;
        public List<int[]> submeshes = new List<int[]>();
        public long triangles;
        public readonly List<Matrix4x4> placements = new List<Matrix4x4>();
    }

    internal sealed class AssemblyResult
    {
        public readonly List<PartMesh> parts = new List<PartMesh>();
        public List<MaterialInfo> materials = new List<MaterialInfo>();
        public long uniqueTriangles;
        public int instancedParts;
        public int placements;
    }

    internal sealed class BuildResult
    {
        public Vector3[] vertices, normals; public Color32[] colors; public Vector2[] uv0, uv1;
        public List<int[]> submeshes = new List<int[]>();
        public List<MaterialInfo> materials = new List<MaterialInfo>();
        public long triangles, fullTriangles; public int instances, rootInstances, leafInstances, skippedInstances;
        public float height, usedLeafDensity = 1, prototypeError;
        public readonly SortedDictionary<string, int> prototypeUse = new SortedDictionary<string, int>();
        public List<string> warnings = new List<string>();
    }

    internal sealed class MegaPlantBuilder
    {
        internal interface IRootSink
        {
            void AppendMesh(MeshSource src, Mat4 m, float[] groups);
            void AppendInstance(Geom child, Mat4 m, float attachY, float group, float phase);
        }

        readonly Stage stage; readonly BuildSettings settings;
        readonly Dictionary<string, MeshSource> meshCache = new Dictionary<string, MeshSource>();
        readonly Dictionary<string, Geom> protoCache = new Dictionary<string, Geom>();
        readonly Dictionary<string, int> materialSlots = new Dictionary<string, int>();
        readonly BuildResult result = new BuildResult();
        float treeHeight = 1, leafDensity = 1, unitScale = 1;
        int prototypeLimit;
        double prototypeError;
        IRootSink sink;

        static readonly int[] s_PrototypeLimits = { 16000, 8000, 4000, 2000, 1000 };

        MegaPlantBuilder(Stage stage, BuildSettings settings) { this.stage = stage; this.settings = settings; }

        public static BuildResult Build(Stage stage, BuildSettings settings, Prim top) => new MegaPlantBuilder(stage, settings).Run(top);

        public static AssemblyResult BuildAssembly(Stage stage, BuildSettings settings, Prim top, int minPartTriangles) => new MegaPlantBuilder(stage, settings).RunAssembly(top, minPartTriangles);

        Mat4 Prepare(Prim top)
        {
            Mat4 upFix = Mat4.Identity;
            if (stage.UpAxis == "Z") upFix = new Mat4 { m = new double[] { 1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1 } };
            unitScale = settings.scale * (float)stage.MetersPerUnit;
            return upFix;
        }

        AssemblyResult RunAssembly(Prim top, int minPartTriangles)
        {
            Mat4 upFix = Prepare(top);
            leafDensity = 1;
            prototypeLimit = 0;
            ResetStats();
            var collector = new AssemblyCollector();
            sink = collector;
            Traverse(top, upFix, 0, null, 0);

            var assembly = new AssemblyResult();
            var shared = new MeshWriter(unitScale);
            var uses = new Dictionary<Geom, List<Mat4>>();
            foreach (var (geom, m) in collector.instances)
            {
                if (!uses.TryGetValue(geom, out var list))
                    uses[geom] = list = new List<Mat4>();
                list.Add(m);
            }
            foreach (var (src, m) in collector.meshes)
                shared.AddMesh(src, m);
            foreach (var pair in uses)
            {
                Geom geom = pair.Key;
                if (pair.Value.Count >= 2 && geom.Triangles >= minPartTriangles)
                {
                    var writer = new MeshWriter(unitScale);
                    writer.AddGeom(geom, Mat4.Identity);
                    PartMesh part = writer.Finish(result.materials.Count);
                    foreach (Mat4 m in pair.Value)
                        part.placements.Add(ToUnity(m, unitScale));
                    assembly.parts.Add(part);
                    assembly.instancedParts++;
                }
                else
                {
                    foreach (Mat4 m in pair.Value)
                        shared.AddGeom(geom, m);
                }
            }
            if (shared.VertexCount > 0)
            {
                PartMesh basePart = shared.Finish(result.materials.Count);
                basePart.placements.Add(Matrix4x4.identity);
                assembly.parts.Insert(0, basePart);
            }
            foreach (var part in assembly.parts)
            {
                assembly.uniqueTriangles += part.triangles;
                assembly.placements += part.placements.Count;
            }
            assembly.materials = result.materials;
            return assembly;
        }

        static Matrix4x4 ToUnity(Mat4 m, float s)
        {
            m.Point(0, 0, 0, out double ox, out double oy, out double oz);
            m.Point(1, 0, 0, out double ax, out double ay, out double az);
            m.Point(0, 1, 0, out double bx, out double by, out double bz);
            m.Point(0, 0, 1, out double cx, out double cy, out double cz);
            var result = new Matrix4x4();
            result.SetColumn(0, new Vector4((float)(ax - ox), (float)-(ay - oy), (float)-(az - oz), 0f));
            result.SetColumn(1, new Vector4((float)-(bx - ox), (float)(by - oy), (float)(bz - oz), 0f));
            result.SetColumn(2, new Vector4((float)-(cx - ox), (float)(cy - oy), (float)(cz - oz), 0f));
            result.SetColumn(3, new Vector4((float)(-ox * s), (float)(oy * s), (float)(oz * s), 1f));
            return result;
        }

        sealed class AssemblyCollector : IRootSink
        {
            public readonly List<(MeshSource src, Mat4 m)> meshes = new List<(MeshSource, Mat4)>();
            public readonly List<(Geom geom, Mat4 m)> instances = new List<(Geom, Mat4)>();
            public void AppendMesh(MeshSource src, Mat4 m, float[] groups) => meshes.Add((src, m));
            public void AppendInstance(Geom child, Mat4 m, float attachY, float group, float phase) => instances.Add((child, m));
        }

        sealed class MeshWriter
        {
            readonly float s;
            readonly List<Vector3> v = new List<Vector3>(), n = new List<Vector3>();
            readonly List<Vector2> uv = new List<Vector2>();
            readonly List<Color32> c = new List<Color32>();
            readonly Dictionary<int, List<int>> idx = new Dictionary<int, List<int>>();

            public MeshWriter(float scale) { s = scale; }

            public int VertexCount => v.Count;

            void Put(Mat4 m, Mat4 nm, double px0, double py0, double pz0, double nx0, double ny0, double nz0, float u, float w, Color32 color)
            {
                m.Point(px0, py0, pz0, out double px, out double py, out double pz);
                nm.Dir(nx0, ny0, nz0, out double qx, out double qy, out double qz);
                double l = Math.Sqrt(qx * qx + qy * qy + qz * qz); if (l > 1e-20) { qx /= l; qy /= l; qz /= l; }
                v.Add(new Vector3((float)(-px * s), (float)(py * s), (float)(pz * s)));
                n.Add(new Vector3((float)-qx, (float)qy, (float)qz));
                uv.Add(new Vector2(u, w));
                c.Add(color);
            }

            void PutTris(int slot, int[] src, int baseVertex, bool mirrored)
            {
                if (!idx.TryGetValue(slot, out var dst))
                    idx[slot] = dst = new List<int>(src.Length);
                for (int t = 0; t + 2 < src.Length; t += 3)
                {
                    dst.Add(src[t] + baseVertex);
                    if (!mirrored) { dst.Add(src[t + 2] + baseVertex); dst.Add(src[t + 1] + baseVertex); }
                    else { dst.Add(src[t + 1] + baseVertex); dst.Add(src[t + 2] + baseVertex); }
                }
            }

            public void AddMesh(MeshSource src, Mat4 m)
            {
                int baseVertex = v.Count; var nm = m.NormalMatrix();
                for (int i = 0; i < src.vertexCount; ++i)
                    Put(m, nm, src.pos[i * 3], src.pos[i * 3 + 1], src.pos[i * 3 + 2], src.nrm[i * 3], src.nrm[i * 3 + 1], src.nrm[i * 3 + 2],
                        src.uv0[i * 2], src.uv0[i * 2 + 1], new Color32(0, 0, 0, 0));
                foreach (var (slot, t) in src.parts) PutTris(slot, t, baseVertex, m.Det3 < 0);
            }

            public void AddGeom(Geom g, Mat4 m)
            {
                int baseVertex = v.Count; var nm = m.NormalMatrix();
                for (int i = 0; i < g.VertexCount; ++i)
                    Put(m, nm, g.pos[i * 3], g.pos[i * 3 + 1], g.pos[i * 3 + 2], g.nrm[i * 3], g.nrm[i * 3 + 1], g.nrm[i * 3 + 2],
                        g.uv0[i * 2], g.uv0[i * 2 + 1], new Color32((byte)Mathf.RoundToInt(Mathf.Clamp01(g.levels[i] / 3f) * 255), 0, 0, (byte)Mathf.RoundToInt(Mathf.Clamp01(g.extra[i]) * 255)));
                foreach (var (slot, t) in g.tris) PutTris(slot, t, baseVertex, m.Det3 < 0);
            }

            public PartMesh Finish(int slotCount)
            {
                var part = new PartMesh { vertices = v.ToArray(), normals = n.ToArray(), uv0 = uv.ToArray(), colors = c.ToArray() };
                for (int slot = 0; slot < slotCount; slot++)
                {
                    int[] tris = idx.TryGetValue(slot, out var list) ? list.ToArray() : new int[0];
                    part.submeshes.Add(tris);
                    part.triangles += tris.Length / 3;
                }
                return part;
            }
        }

        BuildResult Run(Prim top)
        {
            Mat4 upFix = Prepare(top);

            float maxY = 0;
            ForEachRootMesh(top, upFix, (mesh, m) =>
            {
                var src = GetMeshSource(mesh);
                for (int i = 0; i < src.vertexCount; ++i) { m.Point(src.pos[i * 3], src.pos[i * 3 + 1], src.pos[i * 3 + 2], out _, out double y, out _); maxY = Math.Max(maxY, (float)y); }
            });
            treeHeight = maxY > 1e-4f ? maxY : 1;

            leafDensity = Mathf.Clamp01(settings.leafDensity);
            var count = Count(top, upFix);
            result.fullTriangles = count.Triangles;
            if (count.Triangles > settings.triangleBudget)
            {
                long fixedTris = count.Triangles - count.LeafTriangles;
                bool canReduce = settings.autoReduceLeaves && count.LeafTriangles > 0 && fixedTris < settings.triangleBudget;
                float needed = canReduce ? leafDensity * (settings.triangleBudget - fixedTris) / (float)count.LeafTriangles * .97f : 0;
                if (canReduce && needed >= .02f)
                {
                    leafDensity = needed;
                    protoCache.Clear();
                    count = Count(top, upFix);
                }
                else
                {
                    var full = count;
                    foreach (int limit in s_PrototypeLimits)
                    {
                        prototypeLimit = limit;
                        protoCache.Clear();
                        count = Count(top, upFix);
                        if (count.Triangles <= settings.triangleBudget)
                            break;
                    }
                    if (count.Triangles > settings.triangleBudget)
                        throw new BudgetException($"The tree has {full.Triangles:N0} triangles ({fixedTris:N0} without leaves), above the triangle budget of {settings.triangleBudget:N0}, " +
                                                  $"and still {count.Triangles:N0} after simplifying instanced prototypes. Import was stopped to protect memory. Raise Triangle Budget (needs ~{EstimateMB(count.Vertices, count.Triangles):N0} MB of RAM to build).");
                    result.warnings.Add($"Instanced prototypes were simplified to at most {prototypeLimit:N0} triangles to fit the budget ({full.Triangles:N0} -> {count.Triangles:N0} triangles).");
                }
            }
            result.usedLeafDensity = leafDensity;

            ResetStats();
            var writer = new RootSink(this, count);
            sink = writer;
            Traverse(top, upFix, 0, null, 0);
            return Finish(writer);
        }

        static long EstimateMB(long vertices, long triangles) => (vertices * 36 * 3 + triangles * 12 * 3) / (1024 * 1024) + 64;

        RootSink.Counts Count(Prim top, Mat4 upFix)
        {
            ResetStats();
            var counter = new RootSink(this, null);
            sink = counter;
            Traverse(top, upFix, 0, null, 0);
            return counter.counts;
        }

        void ResetStats()
        {
            result.instances = result.rootInstances = result.leafInstances = result.skippedInstances = 0;
            result.prototypeUse.Clear();
        }

        void ForEachRootMesh(Prim prim, Mat4 parent, Action<Prim, Mat4> action)
        {
            if (!Renderable(prim)) return;
            var world = Stage.LocalTransform(prim) * parent;
            if (prim.TypeName == "Mesh") { action(prim, world); return; }
            if (prim.TypeName == "PointInstancer") return;
            foreach (var c in prim.Children) ForEachRootMesh(c, world, action);
        }

        static bool Renderable(Prim prim)
        {
            if (prim.Path == "/") return true;
            if (!prim.Active || prim.Specifier != 0) return false;
            switch (prim.TypeName)
            {
                case "Material": case "Shader": case "NodeGraph": case "Skeleton": case "SkelAnimation": case "GeomSubset": case "BlendShape":
                case "BasisCurves": case "Points": case "Camera": return false;
            }
            if (prim.Get("visibility") is string vis && vis == "invisible") return false;
            if (prim.Get("purpose") is string purpose && (purpose == "guide" || purpose == "proxy")) return false;
            return true;
        }

        void Traverse(Prim prim, Mat4 parent, int level, Geom target, int depth)
        {
            if (depth > 64 || !Renderable(prim)) return;
            var world = Stage.LocalTransform(prim) * parent;
            switch (prim.TypeName)
            {
                case "Mesh": AddMesh(prim, world, target); return;
                case "PointInstancer": AddInstancer(prim, world, level, target, depth); return;
            }
            foreach (var c in prim.Children) Traverse(c, world, level, target, depth + 1);
        }

        void AddInstancer(Prim prim, Mat4 world, int level, Geom target, int depth)
        {
            var protos = prim.GetTargets("prototypes");
            var protoIndices = prim.Get("protoIndices") as int[];
            var positions = prim.Get("positions") as float[];
            if (protoIndices == null || positions == null || protos.Count == 0) return;
            var orient = prim.Get("orientations") as float[];
            var scales = prim.Get("scales") as float[];
            var invisible = new HashSet<long>();
            if (prim.Get("invisibleIds") is long[] inv) foreach (var id in inv) invisible.Add(id);
            else if (prim.Get("invisibleIds") is int[] inv32) foreach (var id in inv32) invisible.Add(id);
            bool root = target == null;
            string[] bindJoints = null; float[] bindWeights = null; int bindSize = 1;
            if (root)
            {
                bindJoints = prim.Get("primvars:unreal:naniteAssembly:bindJoints") as string[];
                bindWeights = prim.Get("primvars:unreal:naniteAssembly:bindJointWeights") as float[];
                bindSize = prim.PropertyMeta("primvars:unreal:naniteAssembly:bindJoints", "elementSize") is int es && es > 0 ? es : 1;
            }

            int childLevel = level + 1;
            var geoms = new Geom[protos.Count]; var skip = new bool[protos.Count];
            for (int p = 0; p < protos.Count; ++p)
            {
                string name = protos[p].Name;
                if (!settings.includeDead && name.IndexOf("Dead", StringComparison.OrdinalIgnoreCase) >= 0) skip[p] = true;
                if (!settings.includeLeaves && childLevel >= 2) skip[p] = true;
                if (!skip[p]) geoms[p] = GetPrototype(protos[p], childLevel, depth);
            }
            for (int i = 0; i < protoIndices.Length; ++i)
            {
                int pi = protoIndices[i];
                if (pi < 0 || pi >= protos.Count || invisible.Contains(i) || positions.Length < (i + 1) * 3) continue;
                if (skip[pi] || geoms[pi] == null || geoms[pi].VertexCount == 0) { result.skippedInstances++; continue; }
                if (childLevel >= 2 && leafDensity < 1 && Hash01(i, protos[pi].Name) >= leafDensity) { result.skippedInstances++; continue; }
                var m = Mat4.Identity;
                if (scales != null && scales.Length >= (i + 1) * 3) m = Mat4.Scale(scales[i * 3], scales[i * 3 + 1], scales[i * 3 + 2]);
                if (orient != null && orient.Length >= (i + 1) * 4) m = m * Mat4.Rotate(orient[i * 4], orient[i * 4 + 1], orient[i * 4 + 2], orient[i * 4 + 3]);
                m = m * Mat4.Translate(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]);
                var instWorld = m * world;
                instWorld.Point(0, 0, 0, out double ax, out double ay, out double az);
                if (root)
                {
                    float group = 0;
                    if (bindJoints != null && bindWeights != null)
                    {
                        float wsum = 0, gsum = 0;
                        for (int k = 0; k < bindSize; ++k)
                        {
                            int idx = i * bindSize + k; if (idx >= bindJoints.Length || idx >= bindWeights.Length) break;
                            float w = bindWeights[idx]; if (w <= 0) continue;
                            wsum += w; gsum += w * JointGroup(bindJoints[idx]);
                        }
                        group = wsum > 0 ? gsum / wsum : 0;
                    }
                    sink.AppendInstance(geoms[pi], instWorld, (float)ay, group, Hash01(i, prim.Path));
                    result.rootInstances++;
                }
                else target.AppendInstance(geoms[pi], instWorld, (float)ax, (float)ay, (float)az);
                result.instances++;
                if (childLevel >= 2) result.leafInstances++;
                result.prototypeUse.TryGetValue(protos[pi].Name, out int used); result.prototypeUse[protos[pi].Name] = used + 1;
            }
        }

        Geom GetPrototype(Prim proto, int level, int depth)
        {
            if (protoCache.TryGetValue(proto.Path, out var g)) return g;
            g = new Geom(level);
            Traverse(proto, Mat4.Identity, level, g, depth + 1);
            g.Finalize(level >= 2 ? settings.leafStrength : settings.branchStrength);
            if (prototypeLimit > 0 && g.Triangles > prototypeLimit)
            {
                string error = g.Simplify(prototypeLimit, settings.prototypeError * Mathf.Sqrt(s_PrototypeLimits[0] / (float)prototypeLimit));
                if (error != null)
                    result.warnings.Add($"Cannot simplify {proto.Path}: {error}");
                else
                    prototypeError = Math.Max(prototypeError, g.SimplifyError);
            }
            protoCache[proto.Path] = g;
            return g;
        }

        internal float TrunkAlpha(float y, float group)
        {
            float h = Mathf.Clamp01(y / treeHeight);
            float boost = group <= 1 ? Mathf.Lerp(0, settings.group1Strength, group) : Mathf.Lerp(settings.group1Strength, settings.group2Strength, group - 1);
            if (settings.groundCover) return Mathf.Clamp01((settings.trunkStrength + boost) * h);
            return settings.trunkStrength * Mathf.Pow(h, settings.heightExponent) + boost * h;
        }

        float JointGroup(string joint)
        {
            if (joint == null) return 0;
            int slash = joint.LastIndexOf('/'); if (slash >= 0) joint = joint.Substring(slash + 1);
            return settings.jointGroups.TryGetValue(joint, out int g) ? g : 0;
        }

        static float Hash01(int i, string salt)
        {
            uint h = 2166136261; foreach (char c in salt) h = (h ^ c) * 16777619; h ^= (uint)i * 2654435761; h ^= h >> 15; h *= 2246822519; h ^= h >> 13;
            return (h & 0xFFFFFF) / 16777216f;
        }

        void AddMesh(Prim prim, Mat4 world, Geom target)
        {
            var src = GetMeshSource(prim);
            if (src.vertexCount == 0) return;
            if (target == null) sink.AppendMesh(src, world, settings.jointGroups.Count > 0 ? VertexGroups(prim, src) : null);
            else target.AppendMesh(src, world);
        }

        float[] VertexGroups(Prim mesh, MeshSource src)
        {
            if (src.groups != null) return src.groups;
            var idx = mesh.Get("primvars:skel:jointIndices") as int[];
            var wts = mesh.Get("primvars:skel:jointWeights") as float[];
            if (idx == null || wts == null) return null;
            int es = mesh.PropertyMeta("primvars:skel:jointIndices", "elementSize") is int e && e > 0 ? e : 1;
            string[] joints = mesh.Get("skel:joints") as string[];
            if (joints == null)
            {
                Prim skel = null;
                var t = mesh.GetTargets("skel:skeleton"); if (t.Count > 0) skel = t[0];
                string parentPath = mesh.Path.Substring(0, Math.Max(1, mesh.Path.LastIndexOf('/')));
                var parent = stage.GetPrim(parentPath);
                if (skel == null && parent != null) { var pt = parent.GetTargets("skel:skeleton"); if (pt.Count > 0) skel = pt[0]; }
                if (skel == null && parent != null) foreach (var c in parent.Children) if (c.TypeName == "Skeleton") { skel = c; break; }
                joints = skel?.Get("joints") as string[];
            }
            if (joints == null) return null;
            var jointGroup = new float[joints.Length];
            for (int j = 0; j < joints.Length; ++j) jointGroup[j] = JointGroup(joints[j]);
            var pointGroup = new float[src.pointCount];
            for (int p = 0; p < src.pointCount; ++p)
            {
                float ws = 0, gs = 0;
                for (int k = 0; k < es; ++k)
                {
                    int a = p * es + k; if (a >= idx.Length || a >= wts.Length) break;
                    int j = idx[a]; if (j < 0 || j >= joints.Length) continue;
                    ws += wts[a]; gs += wts[a] * jointGroup[j];
                }
                pointGroup[p] = ws > 0 ? gs / ws : 0;
            }
            var vg = new float[src.vertexCount];
            for (int v = 0; v < src.vertexCount; ++v) vg[v] = pointGroup[src.point[v]];
            return src.groups = vg;
        }

        internal int MaterialSlot(Prim material)
        {
            string name = material?.Name ?? "Default";
            if (materialSlots.TryGetValue(name, out int slot)) return slot;
            var info = new MaterialInfo { name = name };
            info.foliage = name.IndexOf("TwoSided", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Leaf", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Foliage", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Needle", StringComparison.OrdinalIgnoreCase) >= 0;
            if (material != null) ReadPreviewSurface(material, info);
            slot = result.materials.Count; result.materials.Add(info); materialSlots[name] = slot;
            return slot;
        }

        static void ReadPreviewSurface(Prim material, MaterialInfo info)
        {
            foreach (var shader in Descendants(material, 0))
            {
                if (shader.TypeName != "Shader") continue;
                string id = shader.Get("info:id") as string;
                if (id == "UsdPreviewSurface")
                {
                    if (shader.Get("inputs:diffuseColor") is float[] c && c.Length >= 3) { info.diffuse = new Color(c[0], c[1], c[2]); info.hasDiffuse = true; }
                    if (shader.Get("inputs:opacityThreshold") is float t && t > 0) info.foliage = true;
                }
                else if (id == "UsdUVTexture" && shader.Get("inputs:file") is string file && !string.IsNullOrEmpty(file))
                {
                    if (shader.Name.ToLowerInvariant().Contains("normal")) info.normalTexture = file; else if (info.diffuseTexture == null) info.diffuseTexture = file;
                }
            }
        }

        static IEnumerable<Prim> Descendants(Prim p, int depth)
        {
            if (depth > 16) yield break;
            foreach (var c in p.Children) { yield return c; foreach (var d in Descendants(c, depth + 1)) yield return d; }
        }

        MeshSource GetMeshSource(Prim mesh)
        {
            if (meshCache.TryGetValue(mesh.Path, out var src)) return src;
            src = MeshSource.Build(mesh, this, settings);
            meshCache[mesh.Path] = src;
            return src;
        }

        BuildResult Finish(RootSink writer)
        {
            writer.Complete(result);
            result.prototypeError = (float)prototypeError * unitScale;
            result.height = treeHeight * unitScale;
            result.warnings.AddRange(stage.Warnings);
            return result;
        }

        internal sealed class MeshSource
        {
            public int vertexCount, pointCount, triangleCount;
            public float[] pos, nrm, uv0, uv1;
            public int[] point;
            public float[] groups;
            public readonly List<(int slot, int[] tris)> parts = new List<(int, int[])>();

            public static MeshSource Build(Prim mesh, MegaPlantBuilder builder, BuildSettings settings)
            {
                var r = new MeshSource();
                var points = mesh.Get("points") as float[];
                var counts = mesh.Get("faceVertexCounts") as int[];
                var indices = mesh.Get("faceVertexIndices") as int[];
                if (points == null || counts == null || indices == null) { r.pos = r.nrm = r.uv0 = new float[0]; r.point = new int[0]; return r; }
                int pointCount = points.Length / 3; r.pointCount = pointCount;
                bool leftHanded = mesh.Get("orientation") as string == "leftHanded";
                int faceCount = counts.Length, fvCount = indices.Length;
                var faceStart = new int[faceCount + 1];
                for (int f = 0; f < faceCount; ++f) faceStart[f + 1] = faceStart[f] + Math.Max(0, counts[f]);
                if (faceStart[faceCount] > fvCount) { builder.result.warnings.Add("Broken topology in " + mesh.Path); r.pos = r.nrm = r.uv0 = new float[0]; r.point = new int[0]; return r; }

                var fn = new float[faceCount * 3];
                for (int f = 0; f < faceCount; ++f)
                {
                    double nx = 0, ny = 0, nz = 0; int s0 = faceStart[f], c = counts[f];
                    for (int k = 0; k < c; ++k)
                    {
                        int a = indices[s0 + k], b = indices[s0 + (k + 1) % c];
                        if ((uint)a >= (uint)pointCount || (uint)b >= (uint)pointCount) continue;
                        a *= 3; b *= 3;
                        nx += (points[a + 1] - points[b + 1]) * (points[a + 2] + points[b + 2]);
                        ny += (points[a + 2] - points[b + 2]) * (points[a] + points[b]);
                        nz += (points[a] - points[b]) * (points[a + 1] + points[b + 1]);
                    }
                    if (leftHanded) { nx = -nx; ny = -ny; nz = -nz; }
                    double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (l > 1e-20) { fn[f * 3] = (float)(nx / l); fn[f * 3 + 1] = (float)(ny / l); fn[f * 3 + 2] = (float)(nz / l); }
                }

                var normals = mesh.Get("normals") as float[]; string nInterp = mesh.PropertyMeta("normals", "interpolation") as string ?? "vertex";
                if (normals == null) normals = Primvar(mesh, "primvars:normals", 3, out nInterp);
                float[] fvNormals = null;
                if (normals == null)
                {
                    var adjStart = new int[pointCount + 1];
                    for (int f = 0; f < faceCount; ++f) for (int k = faceStart[f]; k < faceStart[f + 1]; ++k) { int p = indices[k]; if ((uint)p < (uint)pointCount) adjStart[p + 1]++; }
                    for (int p = 0; p < pointCount; ++p) adjStart[p + 1] += adjStart[p];
                    var adj = new int[adjStart[pointCount]]; var fill = (int[])adjStart.Clone();
                    for (int f = 0; f < faceCount; ++f) for (int k = faceStart[f]; k < faceStart[f + 1]; ++k) { int p = indices[k]; if ((uint)p < (uint)pointCount) adj[fill[p]++] = f; }
                    float cosLimit = Mathf.Cos(settings.normalSmoothAngle * Mathf.Deg2Rad);
                    fvNormals = new float[fvCount * 3];
                    for (int f = 0; f < faceCount; ++f)
                        for (int k = faceStart[f]; k < faceStart[f + 1]; ++k)
                        {
                            int p = indices[k]; if ((uint)p >= (uint)pointCount) continue;
                            float sx = 0, sy = 0, sz = 0;
                            for (int a = adjStart[p]; a < adjStart[p + 1]; ++a)
                            {
                                int g = adj[a];
                                if (fn[g * 3] * fn[f * 3] + fn[g * 3 + 1] * fn[f * 3 + 1] + fn[g * 3 + 2] * fn[f * 3 + 2] < cosLimit) continue;
                                sx += fn[g * 3]; sy += fn[g * 3 + 1]; sz += fn[g * 3 + 2];
                            }
                            float l = Mathf.Sqrt(sx * sx + sy * sy + sz * sz);
                            if (l < 1e-12f) { sx = fn[f * 3]; sy = fn[f * 3 + 1]; sz = fn[f * 3 + 2]; l = 1; }
                            fvNormals[k * 3] = sx / l; fvNormals[k * 3 + 1] = sy / l; fvNormals[k * 3 + 2] = sz / l;
                        }
                }

                var st = Primvar(mesh, "primvars:st", 2, out string stInterp) ?? Primvar(mesh, "primvars:UVMap", 2, out stInterp) ?? Primvar(mesh, "primvars:map1", 2, out stInterp);
                float[] st2 = null; string st2Interp = null;
                if (settings.secondaryUV) st2 = Primvar(mesh, "primvars:st2", 2, out st2Interp) ?? Primvar(mesh, "primvars:st1", 2, out st2Interp);

                var faceSlot = new int[faceCount];
                for (int f = 0; f < faceCount; ++f) faceSlot[f] = -1;
                var meshMat = mesh.GetTargets("material:binding");
                foreach (var c in mesh.Children)
                {
                    if (c.TypeName != "GeomSubset") continue;
                    if (c.Get("familyName") is string fam && fam != "materialBind") continue;
                    if (c.Get("elementType") is string et && et != "face") continue;
                    var ids = c.Get("indices") as int[]; if (ids == null) continue;
                    var mats = c.GetTargets("material:binding");
                    int slot = builder.MaterialSlot(mats.Count > 0 ? mats[0] : null);
                    foreach (int f in ids) if ((uint)f < (uint)faceCount) faceSlot[f] = slot;
                }
                int defaultSlot = -1;
                for (int f = 0; f < faceCount; ++f)
                    if (faceSlot[f] < 0) { if (defaultSlot < 0) defaultSlot = builder.MaterialSlot(meshMat.Count > 0 ? meshMat[0] : null); faceSlot[f] = defaultSlot; }

                var map = new Dictionary<VKey, int>(Math.Min(fvCount, 1 << 20));
                var P = new List<float>(); var Nn = new List<float>(); var U = new List<float>(); var U1 = settings.secondaryUV ? new List<float>() : null; var PI = new List<int>();
                var fvVertex = new int[fvCount];
                for (int f = 0; f < faceCount; ++f)
                    for (int k = faceStart[f]; k < faceStart[f + 1]; ++k)
                    {
                        int p = indices[k]; if ((uint)p >= (uint)pointCount) { fvVertex[k] = -1; continue; }
                        float nx, ny, nz;
                        if (fvNormals != null) { nx = fvNormals[k * 3]; ny = fvNormals[k * 3 + 1]; nz = fvNormals[k * 3 + 2]; }
                        else { int ni = Sample(nInterp, p, f, k); if (ni * 3 + 2 < normals.Length) { nx = normals[ni * 3]; ny = normals[ni * 3 + 1]; nz = normals[ni * 3 + 2]; } else { nx = fn[f * 3]; ny = fn[f * 3 + 1]; nz = fn[f * 3 + 2]; } }
                        float u = 0, v = 0, u1 = 0, v1 = 0;
                        if (st != null) { int si = Sample(stInterp, p, f, k); if (si * 2 + 1 < st.Length) { u = st[si * 2]; v = st[si * 2 + 1]; } }
                        if (st2 != null) { int si = Sample(st2Interp, p, f, k); if (si * 2 + 1 < st2.Length) { u1 = st2[si * 2]; v1 = st2[si * 2 + 1]; } }
                        var key = new VKey(p, nx, ny, nz, u, v, u1, v1);
                        if (!map.TryGetValue(key, out int vi))
                        {
                            vi = PI.Count; map[key] = vi; PI.Add(p);
                            P.Add(points[p * 3]); P.Add(points[p * 3 + 1]); P.Add(points[p * 3 + 2]);
                            Nn.Add(nx); Nn.Add(ny); Nn.Add(nz); U.Add(u); U.Add(v); U1?.Add(u1); U1?.Add(v1);
                        }
                        fvVertex[k] = vi;
                    }
                r.vertexCount = PI.Count; r.pos = P.ToArray(); r.nrm = Nn.ToArray(); r.uv0 = U.ToArray(); r.uv1 = U1?.ToArray(); r.point = PI.ToArray();

                var perSlot = new Dictionary<int, List<int>>();
                for (int f = 0; f < faceCount; ++f)
                {
                    int s0 = faceStart[f], c = counts[f]; if (c < 3) continue;
                    if (!perSlot.TryGetValue(faceSlot[f], out var list)) perSlot[faceSlot[f]] = list = new List<int>();
                    for (int k = 1; k + 1 < c; ++k)
                    {
                        int a = fvVertex[s0], b = fvVertex[s0 + k], d = fvVertex[s0 + k + 1];
                        if (a < 0 || b < 0 || d < 0 || a == b || b == d || a == d) continue;
                        if (leftHanded) { list.Add(a); list.Add(d); list.Add(b); } else { list.Add(a); list.Add(b); list.Add(d); }
                    }
                }
                foreach (var kv in perSlot) { r.parts.Add((kv.Key, kv.Value.ToArray())); r.triangleCount += kv.Value.Count / 3; }
                return r;
            }

            static int Sample(string interp, int point, int face, int fv)
            {
                switch (interp)
                {
                    case "faceVarying": return fv;
                    case "uniform": return face;
                    case "constant": return 0;
                    default: return point;
                }
            }

            static float[] Primvar(Prim mesh, string name, int width, out string interp)
            {
                interp = null;
                if (!(mesh.Get(name) is float[] values)) return null;
                interp = mesh.PropertyMeta(name, "interpolation") as string ?? "vertex";
                if (mesh.Get(name + ":indices") is int[] idx && idx.Length > 0)
                {
                    var r = new float[idx.Length * width];
                    for (int i = 0; i < idx.Length; ++i) { int s = idx[i] * width; if (s >= 0 && s + width <= values.Length) Array.Copy(values, s, r, i * width, width); }
                    values = r;
                }
                return values;
            }
        }

        readonly struct VKey : IEquatable<VKey>
        {
            readonly int p; readonly float nx, ny, nz, u, v, u1, v1;
            public VKey(int p, float nx, float ny, float nz, float u, float v, float u1, float v1) { this.p = p; this.nx = nx; this.ny = ny; this.nz = nz; this.u = u; this.v = v; this.u1 = u1; this.v1 = v1; }
            public bool Equals(VKey o) => p == o.p && nx == o.nx && ny == o.ny && nz == o.nz && u == o.u && v == o.v && u1 == o.u1 && v1 == o.v1;
            public override bool Equals(object obj) => obj is VKey k && Equals(k);
            public override int GetHashCode() { unchecked { int h = p * 73856093; h = h * 31 + nx.GetHashCode(); h = h * 31 + ny.GetHashCode(); h = h * 31 + nz.GetHashCode(); h = h * 31 + u.GetHashCode(); h = h * 31 + v.GetHashCode(); h = h * 31 + u1.GetHashCode(); return h * 31 + v1.GetHashCode(); } }
        }

        internal sealed class Geom
        {
            readonly int level;
            readonly List<float> posL = new List<float>(), nrmL = new List<float>(), uv0L = new List<float>(), uv1L = new List<float>();
            readonly List<float> dist = new List<float>(), childExtra = new List<float>();
            readonly List<byte> levelL = new List<byte>();
            readonly List<bool> own = new List<bool>();
            readonly Dictionary<int, List<int>> trisL = new Dictionary<int, List<int>>();
            public float[] pos, nrm, uv0, uv1, extra; public byte[] levels;
            public (int slot, int[] tris)[] tris;
            public long Triangles, LeafTriangles;
            public int VertexCount;
            public double SimplifyError;

            public Geom(int level) { this.level = level; }

            static string BuilderPath => Path.GetFullPath(Path.Combine(Application.dataPath, "GRRP", "Tools~", "GRRPBuilder.exe"));

            public string Simplify(int targetTriangles, float targetError)
            {
                if (!File.Exists(BuilderPath))
                    return "GRRPBuilder.exe is missing";
                string folder = Path.Combine(Path.GetTempPath(), "GRRPSimplify");
                Directory.CreateDirectory(folder);
                string id = Guid.NewGuid().ToString("N");
                string input = Path.Combine(folder, id + ".in");
                string output = Path.Combine(folder, id + ".out");
                try
                {
                    using (var writer = new BinaryWriter(File.Create(input)))
                    {
                        writer.Write(0x4D535247u);
                        writer.Write(1u);
                        writer.Write((uint)VertexCount);
                        writer.Write((uint)tris.Length);
                        writer.Write((uint)targetTriangles);
                        writer.Write(targetError);
                        foreach (float p in pos)
                            writer.Write(p);
                        foreach (var (_, t) in tris)
                        {
                            writer.Write((uint)t.Length);
                            foreach (int index in t)
                                writer.Write((uint)index);
                        }
                    }
                    var info = new ProcessStartInfo(BuilderPath, $"simplify \"{input}\" \"{output}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                    using (var process = Process.Start(info))
                    {
                        string stderr = process.StandardError.ReadToEnd();
                        if (!process.WaitForExit(300000))
                        {
                            process.Kill();
                            return "timed out";
                        }
                        if (process.ExitCode != 0)
                            return stderr.Trim();
                    }

                    var simplified = new (int slot, int[] tris)[tris.Length];
                    using (var reader = new BinaryReader(File.OpenRead(output)))
                    {
                        if (reader.ReadUInt32() != 0x4D535247u || reader.ReadUInt32() != (uint)tris.Length)
                            return "invalid output";
                        SimplifyError = reader.ReadSingle() * Extent();
                        for (int s = 0; s < tris.Length; s++)
                        {
                            var indices = new int[reader.ReadUInt32()];
                            for (int i = 0; i < indices.Length; i++)
                                indices[i] = (int)reader.ReadUInt32();
                            simplified[s] = (tris[s].slot, indices);
                        }
                    }
                    Compact(simplified);
                    return null;
                }
                catch (Exception e)
                {
                    return e.Message;
                }
                finally
                {
                    File.Delete(input);
                    File.Delete(output);
                }
            }

            double Extent()
            {
                double extent = 0;
                for (int axis = 0; axis < 3; axis++)
                {
                    double lo = double.MaxValue, hi = double.MinValue;
                    for (int i = axis; i < pos.Length; i += 3)
                    {
                        lo = Math.Min(lo, pos[i]);
                        hi = Math.Max(hi, pos[i]);
                    }
                    extent = Math.Max(extent, hi - lo);
                }
                return extent;
            }

            void Compact((int slot, int[] tris)[] simplified)
            {
                var remap = new int[VertexCount];
                for (int i = 0; i < remap.Length; i++)
                    remap[i] = -1;
                int count = 0;
                long before = Triangles, after = 0;
                foreach (var (_, t) in simplified)
                {
                    after += t.Length / 3;
                    for (int i = 0; i < t.Length; i++)
                    {
                        if (remap[t[i]] < 0)
                            remap[t[i]] = count++;
                        t[i] = remap[t[i]];
                    }
                }
                float[] Gather(float[] source, int stride)
                {
                    if (source == null)
                        return null;
                    var target = new float[count * stride];
                    for (int v = 0; v < remap.Length; v++)
                        if (remap[v] >= 0)
                            Array.Copy(source, v * stride, target, remap[v] * stride, stride);
                    return target;
                }
                pos = Gather(pos, 3);
                nrm = Gather(nrm, 3);
                uv0 = Gather(uv0, 2);
                uv1 = Gather(uv1, 2);
                extra = Gather(extra, 1);
                var newLevels = new byte[count];
                for (int v = 0; v < remap.Length; v++)
                    if (remap[v] >= 0)
                        newLevels[remap[v]] = levels[v];
                levels = newLevels;
                tris = simplified;
                VertexCount = count;
                LeafTriangles = before > 0 ? LeafTriangles * after / before : 0;
                Triangles = after;
            }

            List<int> Tris(int slot) { if (!trisL.TryGetValue(slot, out var l)) trisL[slot] = l = new List<int>(); return l; }

            void Vertex(Mat4 m, Mat4 nm, float[] p, float[] n, float[] u0, float[] u1, int i)
            {
                m.Point(p[i * 3], p[i * 3 + 1], p[i * 3 + 2], out double px, out double py, out double pz);
                nm.Dir(n[i * 3], n[i * 3 + 1], n[i * 3 + 2], out double qx, out double qy, out double qz);
                double l = Math.Sqrt(qx * qx + qy * qy + qz * qz); if (l > 1e-20) { qx /= l; qy /= l; qz /= l; }
                posL.Add((float)px); posL.Add((float)py); posL.Add((float)pz);
                nrmL.Add((float)qx); nrmL.Add((float)qy); nrmL.Add((float)qz);
                uv0L.Add(u0[i * 2]); uv0L.Add(u0[i * 2 + 1]);
                if (u1 != null) { uv1L.Add(u1[i * 2]); uv1L.Add(u1[i * 2 + 1]); }
            }

            static void AddTris(List<int> dst, int[] src, int baseVertex, bool flip)
            {
                for (int t = 0; t + 2 < src.Length; t += 3)
                {
                    dst.Add(src[t] + baseVertex);
                    if (flip) { dst.Add(src[t + 2] + baseVertex); dst.Add(src[t + 1] + baseVertex); }
                    else { dst.Add(src[t + 1] + baseVertex); dst.Add(src[t + 2] + baseVertex); }
                }
            }

            public void AppendMesh(MeshSource src, Mat4 m)
            {
                int baseVertex = posL.Count / 3; var nm = m.NormalMatrix(); bool flip = m.Det3 < 0;
                for (int i = 0; i < src.vertexCount; ++i)
                {
                    Vertex(m, nm, src.pos, src.nrm, src.uv0, src.uv1, i);
                    float x = posL[posL.Count - 3], y = posL[posL.Count - 2], z = posL[posL.Count - 1];
                    dist.Add(Mathf.Sqrt(x * x + y * y + z * z)); childExtra.Add(0); own.Add(true); levelL.Add((byte)Math.Min(3, level));
                }
                foreach (var (slot, t) in src.parts) AddTris(Tris(slot), t, baseVertex, flip);
                Triangles += src.triangleCount; if (level >= 2) LeafTriangles += src.triangleCount;
            }

            public void AppendInstance(Geom child, Mat4 m, float ax, float ay, float az)
            {
                int baseVertex = posL.Count / 3; var nm = m.NormalMatrix(); bool flip = m.Det3 < 0;
                float attachDist = Mathf.Sqrt(ax * ax + ay * ay + az * az);
                for (int i = 0; i < child.VertexCount; ++i)
                {
                    Vertex(m, nm, child.pos, child.nrm, child.uv0, child.uv1, i);
                    dist.Add(attachDist); childExtra.Add(child.extra[i]); own.Add(false); levelL.Add(child.levels[i]);
                }
                foreach (var (slot, t) in child.tris) AddTris(Tris(slot), t, baseVertex, flip);
                Triangles += child.Triangles; LeafTriangles += child.LeafTriangles;
            }

            public void Finalize(float strength)
            {
                int n = posL.Count / 3; float radius = 1e-4f;
                for (int i = 0; i < n; ++i) if (own[i]) radius = Math.Max(radius, dist[i]);
                extra = new float[n];
                for (int i = 0; i < n; ++i) extra[i] = strength * Mathf.Clamp01(dist[i] / radius) + childExtra[i];
                pos = posL.ToArray(); nrm = nrmL.ToArray(); uv0 = uv0L.ToArray(); uv1 = uv1L.Count == n * 2 && n > 0 ? uv1L.ToArray() : null; levels = levelL.ToArray();
                tris = new (int, int[])[trisL.Count]; int k = 0; foreach (var kv in trisL) tris[k++] = (kv.Key, kv.Value.ToArray());
                VertexCount = n;
                posL.Clear(); posL.TrimExcess(); nrmL.Clear(); nrmL.TrimExcess(); uv0L.Clear(); uv0L.TrimExcess(); uv1L.Clear(); uv1L.TrimExcess();
                dist.Clear(); dist.TrimExcess(); childExtra.Clear(); childExtra.TrimExcess(); own.Clear(); own.TrimExcess(); levelL.Clear(); levelL.TrimExcess(); trisL.Clear();
            }
        }

        internal sealed class RootSink : IRootSink
        {
            internal sealed class Counts
            {
                public long Vertices, Triangles, LeafTriangles;
                public Dictionary<int, long> SlotIndices = new Dictionary<int, long>();
            }

            readonly MegaPlantBuilder b; readonly bool write;
            public readonly Counts counts = new Counts();
            readonly Vector3[] V, N; readonly Color32[] C; readonly Vector2[] U0, U1;
            readonly Dictionary<int, int[]> idx = new Dictionary<int, int[]>(); readonly Dictionary<int, int> cursor = new Dictionary<int, int>();
            int vc;
            readonly float s;

            public RootSink(MegaPlantBuilder builder, Counts planned)
            {
                b = builder; write = planned != null; s = builder.unitScale;
                if (!write) return;
                if (planned.Vertices > int.MaxValue / 4) throw new BudgetException("Too many vertices for a single Unity mesh.");
                int n = (int)planned.Vertices;
                V = new Vector3[n]; N = new Vector3[n]; C = new Color32[n]; U0 = new Vector2[n];
                if (b.settings.secondaryUV) U1 = new Vector2[n];
                foreach (var kv in planned.SlotIndices) { idx[kv.Key] = new int[kv.Value]; cursor[kv.Key] = 0; }
            }

            void Count(int vertices, IEnumerable<(int slot, int[] tris)> parts, long tris, long leafTris)
            {
                counts.Vertices += vertices; counts.Triangles += tris; counts.LeafTriangles += leafTris;
                foreach (var (slot, t) in parts) { counts.SlotIndices.TryGetValue(slot, out long c); counts.SlotIndices[slot] = c + t.Length; }
            }

            void Put(Mat4 m, Mat4 nm, float px0, float py0, float pz0, float nx0, float ny0, float nz0, float u, float v, float u1, float v1, Color32 color)
            {
                m.Point(px0, py0, pz0, out double px, out double py, out double pz);
                nm.Dir(nx0, ny0, nz0, out double qx, out double qy, out double qz);
                double l = Math.Sqrt(qx * qx + qy * qy + qz * qz); if (l > 1e-20) { qx /= l; qy /= l; qz /= l; }
                V[vc] = new Vector3((float)(-px * s), (float)(py * s), (float)(pz * s));
                N[vc] = new Vector3((float)-qx, (float)qy, (float)qz);
                U0[vc] = new Vector2(u, v);
                if (U1 != null) U1[vc] = new Vector2(u1, v1);
                C[vc] = color;
                vc++;
            }

            void PutTris(int slot, int[] src, int baseVertex, bool det)
            {
                var dst = idx[slot]; int c = cursor[slot];
                bool reverse = !det;
                for (int t = 0; t + 2 < src.Length; t += 3)
                {
                    dst[c++] = src[t] + baseVertex;
                    if (reverse) { dst[c++] = src[t + 2] + baseVertex; dst[c++] = src[t + 1] + baseVertex; }
                    else { dst[c++] = src[t + 1] + baseVertex; dst[c++] = src[t + 2] + baseVertex; }
                }
                cursor[slot] = c;
            }

            public void AppendMesh(MeshSource src, Mat4 m, float[] groups)
            {
                if (!write) { Count(src.vertexCount, src.parts, src.triangleCount, 0); return; }
                int baseVertex = vc; var nm = m.NormalMatrix(); bool det = m.Det3 < 0;
                for (int i = 0; i < src.vertexCount; ++i)
                {
                    m.Point(src.pos[i * 3], src.pos[i * 3 + 1], src.pos[i * 3 + 2], out _, out double y, out _);
                    float g = groups != null ? groups[i] : 0;
                    Put(m, nm, src.pos[i * 3], src.pos[i * 3 + 1], src.pos[i * 3 + 2], src.nrm[i * 3], src.nrm[i * 3 + 1], src.nrm[i * 3 + 2],
                        src.uv0[i * 2], src.uv0[i * 2 + 1], src.uv1 != null ? src.uv1[i * 2] : 0, src.uv1 != null ? src.uv1[i * 2 + 1] : 0,
                        Pack(0, g, 0, b.TrunkAlpha((float)y, g)));
                }
                foreach (var (slot, t) in src.parts) PutTris(slot, t, baseVertex, det);
            }

            public void AppendInstance(Geom child, Mat4 m, float attachY, float group, float phase)
            {
                if (!write) { Count(child.VertexCount, child.tris, child.Triangles, child.LeafTriangles); return; }
                int baseVertex = vc; var nm = m.NormalMatrix(); bool det = m.Det3 < 0;
                float attachAlpha = b.TrunkAlpha(attachY, group);
                for (int i = 0; i < child.VertexCount; ++i)
                    Put(m, nm, child.pos[i * 3], child.pos[i * 3 + 1], child.pos[i * 3 + 2], child.nrm[i * 3], child.nrm[i * 3 + 1], child.nrm[i * 3 + 2],
                        child.uv0[i * 2], child.uv0[i * 2 + 1], child.uv1 != null ? child.uv1[i * 2] : 0, child.uv1 != null ? child.uv1[i * 2 + 1] : 0,
                        Pack(child.levels[i], group, phase, attachAlpha + child.extra[i]));
                foreach (var (slot, t) in child.tris) PutTris(slot, t, baseVertex, det);
            }

            static Color32 Pack(float level, float group, float phase, float alpha) =>
                new Color32((byte)Mathf.RoundToInt(Mathf.Clamp01(level / 3f) * 255), (byte)Mathf.RoundToInt(Mathf.Clamp01(group / 2f) * 255),
                    (byte)Mathf.RoundToInt(Mathf.Clamp01(phase) * 255), (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha) * 255));

            public void Complete(BuildResult r)
            {
                if (vc != V.Length) throw new InvalidOperationException($"MegaPlants internal error: vertex count mismatch {vc} != {V.Length}");
                r.vertices = V; r.normals = N; r.colors = C; r.uv0 = U0; r.uv1 = U1;
                for (int slot = 0; slot < r.materials.Count; ++slot)
                {
                    var arr = idx.TryGetValue(slot, out var a) ? a : new int[0];
                    r.submeshes.Add(arr); r.triangles += arr.Length / 3;
                }
            }
        }
    }
}
