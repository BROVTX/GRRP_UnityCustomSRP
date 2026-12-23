using System;
using System.Collections.Generic;
using System.IO;

namespace GRRP.Editor.Import
{
    internal struct Mat4
    {
        public double[] m;
        public static Mat4 Identity { get { var r = new Mat4 { m = new double[16] }; r.m[0] = r.m[5] = r.m[10] = r.m[15] = 1; return r; } }
        public static Mat4 From(double[] v) => new Mat4 { m = (double[])v.Clone() };
        public static Mat4 operator *(Mat4 a, Mat4 b)
        {
            var r = new double[16];
            for (int i = 0; i < 4; ++i)
                for (int j = 0; j < 4; ++j)
                    r[i * 4 + j] = a.m[i * 4] * b.m[j] + a.m[i * 4 + 1] * b.m[4 + j] + a.m[i * 4 + 2] * b.m[8 + j] + a.m[i * 4 + 3] * b.m[12 + j];
            return new Mat4 { m = r };
        }
        public void Point(double x, double y, double z, out double ox, out double oy, out double oz)
        {
            ox = x * m[0] + y * m[4] + z * m[8] + m[12];
            oy = x * m[1] + y * m[5] + z * m[9] + m[13];
            oz = x * m[2] + y * m[6] + z * m[10] + m[14];
        }
        public void Dir(double x, double y, double z, out double ox, out double oy, out double oz)
        {
            ox = x * m[0] + y * m[4] + z * m[8];
            oy = x * m[1] + y * m[5] + z * m[9];
            oz = x * m[2] + y * m[6] + z * m[10];
        }
        public double Det3 => m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
        public Mat4 NormalMatrix()
        {
            double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
            double det = Det3; if (Math.Abs(det) < 1e-30) det = 1e-30;
            var inv = new double[] { (e * i - f * h), -(b * i - c * h), (b * f - c * e), -(d * i - f * g), (a * i - c * g), -(a * f - c * d), (d * h - e * g), -(a * h - b * g), (a * e - b * d) };
            var r = Identity;
            for (int row = 0; row < 3; ++row) for (int col = 0; col < 3; ++col) r.m[row * 4 + col] = inv[col * 3 + row] / det;
            return r;
        }
        public Mat4 Inverse()
        {
            var a = new double[16]; Array.Copy(m, a, 16); var inv = Identity.m;
            for (int c = 0; c < 4; ++c)
            {
                int piv = c; for (int r = c + 1; r < 4; ++r) if (Math.Abs(a[r * 4 + c]) > Math.Abs(a[piv * 4 + c])) piv = r;
                if (Math.Abs(a[piv * 4 + c]) < 1e-30) return Identity;
                if (piv != c) for (int k = 0; k < 4; ++k) { (a[c * 4 + k], a[piv * 4 + k]) = (a[piv * 4 + k], a[c * 4 + k]); (inv[c * 4 + k], inv[piv * 4 + k]) = (inv[piv * 4 + k], inv[c * 4 + k]); }
                double s = 1 / a[c * 4 + c]; for (int k = 0; k < 4; ++k) { a[c * 4 + k] *= s; inv[c * 4 + k] *= s; }
                for (int r = 0; r < 4; ++r) if (r != c) { double f = a[r * 4 + c]; if (f == 0) continue; for (int k = 0; k < 4; ++k) { a[r * 4 + k] -= f * a[c * 4 + k]; inv[r * 4 + k] -= f * inv[c * 4 + k]; } }
            }
            return new Mat4 { m = inv };
        }
        public static Mat4 Translate(double x, double y, double z) { var r = Identity; r.m[12] = x; r.m[13] = y; r.m[14] = z; return r; }
        public static Mat4 Scale(double x, double y, double z) { var r = Identity; r.m[0] = x; r.m[5] = y; r.m[10] = z; return r; }
        public static Mat4 Rotate(double x, double y, double z, double w)
        {
            double n = Math.Sqrt(x * x + y * y + z * z + w * w); if (n < 1e-12) return Identity; x /= n; y /= n; z /= n; w /= n;
            var r = Identity;
            r.m[0] = 1 - 2 * (y * y + z * z); r.m[4] = 2 * (x * y - w * z); r.m[8] = 2 * (x * z + w * y);
            r.m[1] = 2 * (x * y + w * z); r.m[5] = 1 - 2 * (x * x + z * z); r.m[9] = 2 * (y * z - w * x);
            r.m[2] = 2 * (x * z - w * y); r.m[6] = 2 * (y * z + w * x); r.m[10] = 1 - 2 * (x * x + y * y);
            return r;
        }
        public static Mat4 RotateAxis(int axis, double degrees)
        {
            double a = degrees * Math.PI / 180, s = Math.Sin(a / 2), c = Math.Cos(a / 2);
            return Rotate(axis == 0 ? s : 0, axis == 1 ? s : 0, axis == 2 ? s : 0, c);
        }
    }

    internal sealed class PrimSource
    {
        public Layer Layer; public string SpecPath; public string ArcSpecRoot; public string ArcComposedRoot;
        public Spec Spec => Layer.GetSpec(SpecPath);
    }

    internal sealed class Prim
    {
        public readonly Stage Stage;
        public readonly string Path;
        public readonly string Name;
        public readonly List<PrimSource> Sources;
        Dictionary<string, Prim> children;
        List<string> childNames;

        public Prim(Stage stage, string path, List<PrimSource> sources)
        {
            Stage = stage; Path = path; Sources = sources;
            Name = path == "/" ? "" : path.Substring(path.LastIndexOf('/') + 1);
        }

        object Field(string field)
        {
            foreach (var s in Sources) { var spec = s.Spec; if (spec != null && spec.Fields.ContainsKey(field)) return s.Layer.Get(spec, field); }
            return null;
        }

        public string TypeName => Field("typeName") as string ?? "";
        public int Specifier
        {
            get
            {
                foreach (var s in Sources) if (s.Layer.Get(s.Spec, "specifier") is int i && i != 1) return i;
                return 1;
            }
        }
        public bool Active { get { var v = Field("active"); return !(v is bool b) || b; } }
        public string Kind => Field("kind") as string;

        public List<string> ChildNames
        {
            get
            {
                if (childNames != null) return childNames;
                childNames = new List<string>(); var seen = new HashSet<string>();
                foreach (var s in Sources)
                    if (s.Layer.Get(s.Spec, "primChildren") is string[] names)
                        foreach (var n in names) if (seen.Add(n)) childNames.Add(n);
                return childNames;
            }
        }

        public Prim Child(string name)
        {
            children ??= new Dictionary<string, Prim>();
            if (children.TryGetValue(name, out var c)) return c;
            var list = new List<PrimSource>();
            foreach (var s in Sources)
            {
                string childSpec = s.SpecPath == "/" ? "/" + name : s.SpecPath + "/" + name;
                if (s.Layer.GetSpec(childSpec) is Spec spec && spec.Type == SpecType.Prim)
                    list.Add(new PrimSource { Layer = s.Layer, SpecPath = childSpec, ArcSpecRoot = s.ArcSpecRoot, ArcComposedRoot = s.ArcComposedRoot });
            }
            string path = Path == "/" ? "/" + name : Path + "/" + name;
            c = list.Count == 0 ? null : new Prim(Stage, path, Stage.ExpandReferences(list, path, 0));
            children[name] = c;
            return c;
        }

        public IEnumerable<Prim> Children { get { foreach (var n in ChildNames) { var c = Child(n); if (c != null) yield return c; } } }

        public bool TryGetAttribute(string name, out object value)
        {
            foreach (var s in Sources)
            {
                var spec = s.Layer.GetSpec(s.SpecPath + "." + name);
                if (spec != null && spec.Fields.ContainsKey("default")) { value = s.Layer.Get(spec, "default"); return true; }
            }
            value = null; return false;
        }
        public object Get(string name) => TryGetAttribute(name, out var v) ? v : null;
        public bool HasProperty(string name) { foreach (var s in Sources) if (s.Layer.GetSpec(s.SpecPath + "." + name) != null) return true; return false; }

        public object PropertyMeta(string name, string field)
        {
            foreach (var s in Sources)
            {
                var spec = s.Layer.GetSpec(s.SpecPath + "." + name);
                if (spec != null && spec.Fields.ContainsKey(field)) return s.Layer.Get(spec, field);
            }
            return null;
        }

        public List<string> PropertyNames
        {
            get
            {
                var r = new List<string>(); var seen = new HashSet<string>();
                foreach (var s in Sources) if (s.Layer.Get(s.Spec, "properties") is string[] names) foreach (var n in names) if (seen.Add(n)) r.Add(n);
                return r;
            }
        }

        public List<Prim> GetTargets(string relName)
        {
            var result = new List<Prim>();
            foreach (var s in Sources)
            {
                var spec = s.Layer.GetSpec(s.SpecPath + "." + relName);
                if (spec == null || !spec.Fields.ContainsKey("targetPaths")) continue;
                if (s.Layer.Get(spec, "targetPaths") is ListOp<string> op)
                    foreach (var t in op.Effective()) { var p = Stage.Resolve(s, StripProperty(t)); if (p != null) result.Add(p); }
                break;
            }
            return result;
        }

        static string StripProperty(string path) { int dot = path.LastIndexOf('.'); int slash = path.LastIndexOf('/'); return dot > slash ? path.Substring(0, dot) : path; }

        public override string ToString() => $"{Path} ({TypeName})";
    }

    internal sealed class Stage
    {
        public readonly Layer RootLayer;
        public readonly Prim PseudoRoot;
        readonly Dictionary<string, Layer> layers = new Dictionary<string, Layer>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<PrimSource>> composeCache = new Dictionary<string, List<PrimSource>>();
        readonly Dictionary<string, Prim> standalone = new Dictionary<string, Prim>();
        public readonly List<string> Warnings = new List<string>();
        public readonly HashSet<string> LayerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> MissingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        readonly string m_RootPath;

        public Stage(string path)
        {
            m_RootPath = System.IO.Path.GetFullPath(path);
            RootLayer = LoadLayer(path);
            PseudoRoot = new Prim(this, "/", new List<PrimSource> { Root(RootLayer) });
        }

        static PrimSource Root(Layer l) => new PrimSource { Layer = l, SpecPath = "/", ArcSpecRoot = "/", ArcComposedRoot = "/" };

        public Layer LoadLayer(string path)
        {
            string full = System.IO.Path.GetFullPath(path);
            if (layers.TryGetValue(full, out var l)) return l;
            l = new Layer(full); layers[full] = l; LayerFiles.Add(full);
            return l;
        }

        public string UpAxis => RootLayer.PseudoRootField("upAxis") as string ?? "Y";
        public double MetersPerUnit { get { var v = RootLayer.PseudoRootField("metersPerUnit"); return v is double d && d > 0 ? d : v is float f && f > 0 ? f : 0.01; } }
        public string DefaultPrim => RootLayer.PseudoRootField("defaultPrim") as string;

        internal List<PrimSource> ExpandReferences(List<PrimSource> sources, string composedPath, int depth)
        {
            if (depth > 32) { Warnings.Add("Reference recursion too deep at " + composedPath); return sources; }
            var result = new List<PrimSource>();
            foreach (var s in sources)
            {
                result.Add(s);
                var spec = s.Spec;
                foreach (var field in new[] { "references", "payload" })
                {
                    if (!s.Layer.Has(spec, field)) continue;
                    var value = s.Layer.Get(spec, field);
                    List<UsdReference> refs = value is ListOp<UsdReference> op ? op.Effective() : value is UsdReference single ? new List<UsdReference> { single } : null;
                    if (refs == null) continue;
                    foreach (var r in refs)
                    {
                        Layer target = s.Layer;
                        if (!string.IsNullOrEmpty(r.AssetPath))
                        {
                            string file = ResolveAsset(s.Layer.FilePath, r.AssetPath);
                            if (!File.Exists(file))
                            {
                                if (MissingFiles.Add(System.IO.Path.GetFullPath(file)))
                                    Warnings.Add($"Referenced file not found: {r.AssetPath} (from {System.IO.Path.GetFileName(s.Layer.FilePath)})");
                                continue;
                            }
                            try { target = LoadLayer(file); }
                            catch (Exception e) { Warnings.Add($"Failed to load {r.AssetPath}: {e.Message}"); continue; }
                        }
                        string primPath = string.IsNullOrEmpty(r.PrimPath) ? (target.PseudoRootField("defaultPrim") is string dp ? "/" + dp : null) : r.PrimPath;
                        if (primPath == null) { Warnings.Add($"Reference without prim path and no defaultPrim in {r.AssetPath}"); continue; }
                        var referenced = ComposeAt(target, primPath, depth + 1);
                        if (referenced == null) { Warnings.Add($"Referenced prim {primPath} not found in {System.IO.Path.GetFileName(target.FilePath)}"); continue; }
                        foreach (var rs in referenced)
                            result.Add(new PrimSource { Layer = rs.Layer, SpecPath = rs.SpecPath, ArcSpecRoot = rs.SpecPath, ArcComposedRoot = composedPath });
                    }
                }
            }
            return result;
        }

        List<PrimSource> ComposeAt(Layer layer, string path, int depth)
        {
            string key = layer.FilePath + "|" + path;
            if (composeCache.TryGetValue(key, out var cached)) return cached;
            composeCache[key] = null;
            var sources = new List<PrimSource> { Root(layer) };
            string current = "/";
            foreach (var name in path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var next = new List<PrimSource>();
                foreach (var s in sources)
                {
                    string childSpec = s.SpecPath == "/" ? "/" + name : s.SpecPath + "/" + name;
                    if (s.Layer.GetSpec(childSpec) is Spec spec && spec.Type == SpecType.Prim)
                        next.Add(new PrimSource { Layer = s.Layer, SpecPath = childSpec, ArcSpecRoot = s.ArcSpecRoot, ArcComposedRoot = s.ArcComposedRoot });
                }
                current = current == "/" ? "/" + name : current + "/" + name;
                if (next.Count == 0) { composeCache[key] = null; return null; }
                sources = ExpandReferences(next, current, depth);
            }
            composeCache[key] = sources;
            return sources;
        }

        public Prim GetPrim(string path)
        {
            Prim p = PseudoRoot;
            foreach (var name in path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)) { p = p.Child(name); if (p == null) return null; }
            return p;
        }

        string ResolveAsset(string layerPath, string assetPath)
        {
            string authored = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(layerPath) ?? "", assetPath);
            if (File.Exists(authored))
                return authored;
            string name = System.IO.Path.GetFileName(assetPath.Replace('\\', '/'));
            foreach (string folder in new[] { System.IO.Path.GetDirectoryName(layerPath), System.IO.Path.GetDirectoryName(m_RootPath) })
            {
                if (string.IsNullOrEmpty(folder))
                    continue;
                string candidate = System.IO.Path.Combine(folder, name);
                if (File.Exists(candidate))
                    return candidate;
                string[] suffixed = Directory.GetFiles(folder, "*_" + name);
                if (suffixed.Length == 1)
                    return suffixed[0];
            }
            return authored;
        }

        internal Prim Resolve(PrimSource source, string target)
        {
            string root = source.ArcSpecRoot;
            if (root == "/" || target == root || target.StartsWith(root + "/", StringComparison.Ordinal))
            {
                string rest = root == "/" ? target : target.Substring(root.Length);
                string composed = source.ArcComposedRoot == "/" ? (rest.Length == 0 ? "/" : rest) : source.ArcComposedRoot + rest;
                var p = GetPrim(composed);
                if (p != null) return p;
            }
            string key = source.Layer.FilePath + "|" + target;
            if (standalone.TryGetValue(key, out var sp)) return sp;
            var srcs = ComposeAt(source.Layer, target, 0);
            sp = srcs == null ? null : new Prim(this, target, srcs);
            standalone[key] = sp;
            if (sp == null) Warnings.Add("Unresolved target " + target);
            return sp;
        }

        public static Mat4 LocalTransform(Prim prim)
        {
            var m = Mat4.Identity;
            if (!(prim.Get("xformOpOrder") is string[] order)) return m;
            foreach (var raw in order)
            {
                bool invert = raw.StartsWith("!invert!", StringComparison.Ordinal);
                string op = invert ? raw.Substring(8) : raw;
                if (op == "!resetXformStack!") { m = Mat4.Identity; continue; }
                var v = prim.Get(op);
                Mat4 o = OpMatrix(op, v);
                if (invert) o = o.Inverse();
                m = o * m;
            }
            return m;
        }

        static Mat4 OpMatrix(string op, object v)
        {
            string kind = op.StartsWith("xformOp:", StringComparison.Ordinal) ? op.Substring(8) : op;
            int colon = kind.IndexOf(':'); if (colon >= 0) kind = kind.Substring(0, colon);
            double[] d = v is double[] dd ? dd : v is float[] ff ? Array.ConvertAll(ff, x => (double)x) : v is float f1 ? new double[] { f1 } : v is double d1 ? new[] { d1 } : null;
            if (d == null) return Mat4.Identity;
            switch (kind)
            {
                case "transform": return d.Length == 16 ? Mat4.From(d) : Mat4.Identity;
                case "translate": return Mat4.Translate(d[0], d[1], d[2]);
                case "scale": return d.Length == 1 ? Mat4.Scale(d[0], d[0], d[0]) : Mat4.Scale(d[0], d[1], d[2]);
                case "orient": return Mat4.Rotate(d[0], d[1], d[2], d[3]);
                case "rotateX": return Mat4.RotateAxis(0, d[0]);
                case "rotateY": return Mat4.RotateAxis(1, d[0]);
                case "rotateZ": return Mat4.RotateAxis(2, d[0]);
                default:
                    if (kind.StartsWith("rotate", StringComparison.Ordinal) && kind.Length == 9)
                    {
                        var r = Mat4.Identity;
                        for (int i = 0; i < 3; ++i) { int axis = kind[6 + i] - 'X'; r = r * Mat4.RotateAxis(axis, d[axis]); }
                        return r;
                    }
                    return Mat4.Identity;
            }
        }
    }
}
