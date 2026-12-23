using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GRRP.Editor.Import
{
    internal enum SpecType { Unknown = 0, Attribute = 1, Connection = 2, Expression = 3, Mapper = 4, MapperArg = 5, Prim = 6, PseudoRoot = 7, Relationship = 8, RelationshipTarget = 9, Variant = 10, VariantSet = 11 }

    internal enum CrateType
    {
        Invalid = 0, Bool = 1, UChar = 2, Int = 3, UInt = 4, Int64 = 5, UInt64 = 6, Half = 7, Float = 8, Double = 9, String = 10, Token = 11, AssetPath = 12,
        Matrix2d = 13, Matrix3d = 14, Matrix4d = 15, Quatd = 16, Quatf = 17, Quath = 18, Vec2d = 19, Vec2f = 20, Vec2h = 21, Vec2i = 22, Vec3d = 23, Vec3f = 24, Vec3h = 25, Vec3i = 26,
        Vec4d = 27, Vec4f = 28, Vec4h = 29, Vec4i = 30, Dictionary = 31, TokenListOp = 32, StringListOp = 33, PathListOp = 34, ReferenceListOp = 35, IntListOp = 36, Int64ListOp = 37,
        UIntListOp = 38, UInt64ListOp = 39, PathVector = 40, TokenVector = 41, Specifier = 42, Permission = 43, Variability = 44, VariantSelectionMap = 45, TimeSamples = 46, Payload = 47,
        DoubleVector = 48, LayerOffsetVector = 49, StringVector = 50, ValueBlock = 51, Value = 52, UnregisteredValue = 53, UnregisteredValueListOp = 54, PayloadListOp = 55, TimeCode = 56
    }

    internal readonly struct ValueRep
    {
        public readonly ulong Data;
        public ValueRep(ulong data) { Data = data; }
        public bool IsArray => (Data & (1UL << 63)) != 0;
        public bool IsInlined => (Data & (1UL << 62)) != 0;
        public bool IsCompressed => (Data & (1UL << 61)) != 0;
        public CrateType Type => (CrateType)((Data >> 48) & 0xFF);
        public ulong Payload => Data & ((1UL << 48) - 1);
    }

    internal struct UsdReference { public string AssetPath; public string PrimPath; }

    internal sealed class Spec
    {
        public SpecType Type;
        public readonly Dictionary<string, ValueRep> Fields = new Dictionary<string, ValueRep>();
    }

    internal static class Lz4
    {
        public static int DecompressBlock(byte[] src, int srcOffset, int srcLength, byte[] dst, int dstOffset)
        {
            int ip = srcOffset, end = srcOffset + srcLength, op = dstOffset;
            while (ip < end)
            {
                int token = src[ip++];
                int literal = token >> 4;
                if (literal == 15) { int b; do { b = src[ip++]; literal += b; } while (b == 255); }
                Buffer.BlockCopy(src, ip, dst, op, literal); ip += literal; op += literal;
                if (ip >= end) break;
                int offset = src[ip] | (src[ip + 1] << 8); ip += 2;
                if (offset == 0) throw new InvalidDataException("LZ4: zero offset");
                int match = token & 15;
                if (match == 15) { int b; do { b = src[ip++]; match += b; } while (b == 255); }
                match += 4;
                int from = op - offset;
                if (offset >= match) { Buffer.BlockCopy(dst, from, dst, op, match); op += match; }
                else for (int i = 0; i < match; ++i) dst[op++] = dst[from + i];
            }
            return op - dstOffset;
        }

        public static byte[] DecompressTf(byte[] src, int offset, int length, long uncompressedSize)
        {
            var dst = new byte[uncompressedSize];
            int chunks = src[offset];
            if (chunks == 0) { DecompressBlock(src, offset + 1, length - 1, dst, 0); return dst; }
            int p = offset + 1, total = 0;
            for (int i = 0; i < chunks; ++i)
            {
                int size = BitConverter.ToInt32(src, p); p += 4;
                total += DecompressBlock(src, p, size, dst, total); p += size;
            }
            return dst;
        }

        public static long EncodedIntBufferSize(long count, int intSize) => count == 0 ? 0 : intSize + (count * 2 + 7) / 8 + count * intSize;
    }

    internal sealed class CrateFile
    {
        public readonly string FilePath;
        readonly byte[] data;
        public readonly int VersionMajor, VersionMinor, VersionPatch;
        string[] tokens;
        int[] stringToToken;
        string[] fieldNames; ValueRep[] fieldReps;
        int[] fieldSets;
        string[] paths;
        public readonly Dictionary<string, Spec> Specs = new Dictionary<string, Spec>();

        public CrateFile(string path)
        {
            FilePath = path;
            data = File.ReadAllBytes(path);
            if (data.Length < 88) throw new InvalidDataException("File too small to be USD");
            string ident = Encoding.ASCII.GetString(data, 0, 8);
            if (ident != "PXR-USDC")
            {
                if (Encoding.ASCII.GetString(data, 0, Math.Min(5, data.Length)) == "#usda")
                    throw new InvalidDataException("Text USD (usda) is not supported by the MegaPlants importer. Re-export as binary usd/usdc.");
                if (data[0] == (byte)'P' && data[1] == (byte)'K') throw new InvalidDataException("usdz archives are not supported. Extract the archive first.");
                throw new InvalidDataException("Not a USDC file: " + path);
            }
            VersionMajor = data[8]; VersionMinor = data[9]; VersionPatch = data[10];
            if (VersionMajor == 0 && VersionMinor < 4) throw new InvalidDataException($"USDC version {VersionMajor}.{VersionMinor}.{VersionPatch} is too old");
            long tocOffset = BitConverter.ToInt64(data, 16);
            int pos = (int)tocOffset;
            long sectionCount = BitConverter.ToInt64(data, pos); pos += 8;
            var sections = new Dictionary<string, (long start, long size)>();
            for (long i = 0; i < sectionCount; ++i)
            {
                string name = Encoding.ASCII.GetString(data, pos, 16).TrimEnd('\0'); pos += 16;
                long start = BitConverter.ToInt64(data, pos), size = BitConverter.ToInt64(data, pos + 8); pos += 16;
                sections[name] = (start, size);
            }
            ReadTokens(Section(sections, "TOKENS"));
            ReadStrings(Section(sections, "STRINGS"));
            ReadFields(Section(sections, "FIELDS"));
            ReadFieldSets(Section(sections, "FIELDSETS"));
            ReadPaths(Section(sections, "PATHS"));
            ReadSpecs(Section(sections, "SPECS"));
        }

        static int Section(Dictionary<string, (long start, long size)> s, string name)
        {
            if (!s.TryGetValue(name, out var v)) throw new InvalidDataException("Missing crate section " + name);
            return (int)v.start;
        }

        bool AtLeast(int minor) => VersionMajor > 0 || VersionMinor >= minor;

        long U64(ref int p) { long v = BitConverter.ToInt64(data, p); p += 8; return v; }
        uint U32(ref int p) { uint v = BitConverter.ToUInt32(data, p); p += 4; return v; }

        void ReadTokens(int p)
        {
            long count = U64(ref p), uncompressed = U64(ref p), compressed = U64(ref p);
            byte[] chars = Lz4.DecompressTf(data, p, (int)compressed, uncompressed);
            tokens = new string[count];
            int start = 0, n = 0;
            for (int i = 0; i < chars.Length && n < count; ++i)
                if (chars[i] == 0) { tokens[n++] = Encoding.UTF8.GetString(chars, start, i - start); start = i + 1; }
        }

        void ReadStrings(int p)
        {
            long count = U64(ref p);
            stringToToken = new int[count];
            for (long i = 0; i < count; ++i) stringToToken[i] = (int)U32(ref p);
        }

        void ReadFields(int p)
        {
            long count = U64(ref p);
            int[] tokenIdx = ReadCompressedInts32(ref p, count);
            long repsSize = U64(ref p);
            byte[] reps = Lz4.DecompressTf(data, p, (int)repsSize, count * 8);
            fieldNames = new string[count]; fieldReps = new ValueRep[count];
            for (long i = 0; i < count; ++i) { fieldNames[i] = tokens[tokenIdx[i]]; fieldReps[i] = new ValueRep(BitConverter.ToUInt64(reps, (int)(i * 8))); }
        }

        void ReadFieldSets(int p)
        {
            long count = U64(ref p);
            fieldSets = ReadCompressedInts32(ref p, count);
        }

        void ReadPaths(int p)
        {
            long numPaths = U64(ref p);
            paths = new string[numPaths];
            long encoded = U64(ref p);
            int[] pathIndexes = ReadCompressedInts32(ref p, encoded);
            int[] elementTokens = ReadCompressedInts32(ref p, encoded);
            int[] jumps = ReadCompressedInts32(ref p, encoded);
            var stack = new Stack<(int index, string parent)>();
            stack.Push((0, null));
            while (stack.Count > 0)
            {
                var (cur, parent) = stack.Pop();
                bool hasChild, hasSibling;
                do
                {
                    int i = cur++;
                    string self;
                    if (parent == null) self = "/";
                    else
                    {
                        int t = elementTokens[i];
                        bool isProp = t < 0; string elem = tokens[Math.Abs(t)];
                        self = isProp ? parent + "." + elem : (parent == "/" ? "/" + elem : parent + "/" + elem);
                    }
                    paths[pathIndexes[i]] = self;
                    hasChild = jumps[i] > 0 || jumps[i] == -1;
                    hasSibling = jumps[i] >= 0;
                    if (hasChild)
                    {
                        if (hasSibling) stack.Push((i + jumps[i], parent));
                        parent = self;
                    }
                } while (hasChild || hasSibling);
            }
        }

        void ReadSpecs(int p)
        {
            long count = U64(ref p);
            int[] pathIdx = ReadCompressedInts32(ref p, count);
            int[] fsetIdx = ReadCompressedInts32(ref p, count);
            int[] types = ReadCompressedInts32(ref p, count);
            for (long i = 0; i < count; ++i)
            {
                var spec = new Spec { Type = (SpecType)types[i] };
                for (int f = fsetIdx[i]; f < fieldSets.Length && fieldSets[f] != -1; ++f)
                    spec.Fields[fieldNames[fieldSets[f]]] = fieldReps[fieldSets[f]];
                string path = paths[pathIdx[i]];
                if (path != null) Specs[path] = spec;
            }
        }

        int[] ReadCompressedInts32(ref int p, long count)
        {
            long compressedSize = U64(ref p);
            var result = DecodeInts32(data, p, (int)compressedSize, count);
            p += (int)compressedSize;
            return result;
        }

        static int[] DecodeInts32(byte[] src, int offset, int compressedSize, long count)
        {
            var result = new int[count];
            if (count == 0) return result;
            byte[] enc = Lz4.DecompressTf(src, offset, compressedSize, Lz4.EncodedIntBufferSize(count, 4));
            int common = BitConverter.ToInt32(enc, 0);
            int codes = 4, vals = 4 + (int)((count * 2 + 7) / 8);
            int prev = 0;
            for (long i = 0; i < count; ++i)
            {
                int code = (enc[codes + (int)(i >> 2)] >> (int)((i & 3) * 2)) & 3;
                int delta;
                switch (code)
                {
                    case 0: delta = common; break;
                    case 1: delta = (sbyte)enc[vals]; vals += 1; break;
                    case 2: delta = BitConverter.ToInt16(enc, vals); vals += 2; break;
                    default: delta = BitConverter.ToInt32(enc, vals); vals += 4; break;
                }
                prev += delta; result[i] = prev;
            }
            return result;
        }

        static long[] DecodeInts64(byte[] src, int offset, int compressedSize, long count)
        {
            var result = new long[count];
            if (count == 0) return result;
            byte[] enc = Lz4.DecompressTf(src, offset, compressedSize, Lz4.EncodedIntBufferSize(count, 8));
            long common = BitConverter.ToInt64(enc, 0);
            int codes = 8, vals = 8 + (int)((count * 2 + 7) / 8);
            long prev = 0;
            for (long i = 0; i < count; ++i)
            {
                int code = (enc[codes + (int)(i >> 2)] >> (int)((i & 3) * 2)) & 3;
                long delta;
                switch (code)
                {
                    case 0: delta = common; break;
                    case 1: delta = BitConverter.ToInt16(enc, vals); vals += 2; break;
                    case 2: delta = BitConverter.ToInt32(enc, vals); vals += 4; break;
                    default: delta = BitConverter.ToInt64(enc, vals); vals += 8; break;
                }
                prev += delta; result[i] = prev;
            }
            return result;
        }

        public string Token(int index) => index >= 0 && index < tokens.Length ? tokens[index] : null;
        public string String(int index) => Token(stringToToken[index]);
        public string Path(int index) => index >= 0 && index < paths.Length ? paths[index] : null;

        long ArrayCount(ref int p) => AtLeast(7) ? U64(ref p) : U32(ref p);

        public object Decode(ValueRep rep)
        {
            var t = rep.Type;
            if (rep.IsArray) return DecodeArray(rep);
            if (rep.IsInlined) return DecodeInlined(rep);
            int p = (int)rep.Payload;
            switch (t)
            {
                case CrateType.Int: return BitConverter.ToInt32(data, p);
                case CrateType.UInt: return BitConverter.ToUInt32(data, p);
                case CrateType.Int64: return BitConverter.ToInt64(data, p);
                case CrateType.Float: return BitConverter.ToSingle(data, p);
                case CrateType.Double: return BitConverter.ToDouble(data, p);
                case CrateType.Vec2f: return ReadFloats(p, 2);
                case CrateType.Vec3f: return ReadFloats(p, 3);
                case CrateType.Vec4f: case CrateType.Quatf: return ReadFloats(p, 4);
                case CrateType.Vec2d: return ReadDoubles(p, 2);
                case CrateType.Vec3d: return ReadDoubles(p, 3);
                case CrateType.Vec4d: case CrateType.Quatd: return ReadDoubles(p, 4);
                case CrateType.Vec3h: return ReadHalfs(p, 3);
                case CrateType.Vec4h: case CrateType.Quath: return ReadHalfs(p, 4);
                case CrateType.Matrix4d: return ReadDoubles(p, 16);
                case CrateType.Matrix3d: return ReadDoubles(p, 9);
                case CrateType.TokenVector: { long n = U64(ref p); var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = Token((int)U32(ref p)); return r; }
                case CrateType.PathVector: { long n = U64(ref p); var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = Path((int)U32(ref p)); return r; }
                case CrateType.StringVector: { long n = U64(ref p); var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = String((int)U32(ref p)); return r; }
                case CrateType.DoubleVector: { long n = U64(ref p); var r = new double[n]; for (long i = 0; i < n; ++i) { r[i] = BitConverter.ToDouble(data, p); p += 8; } return r; }
                case CrateType.PathListOp: return ReadListOp(ref p, (ref int q) => Path((int)U32(ref q)));
                case CrateType.TokenListOp: return ReadListOp(ref p, (ref int q) => Token((int)U32(ref q)));
                case CrateType.ReferenceListOp: return ReadListOp(ref p, ReadReference);
                case CrateType.PayloadListOp: return ReadListOp(ref p, ReadPayload);
                case CrateType.Payload: return ReadPayload(ref p);
                default: return null;
            }
        }

        delegate T ItemReader<T>(ref int p);

        ListOp<T> ReadListOp<T>(ref int p, ItemReader<T> read)
        {
            var op = new ListOp<T>();
            byte h = data[p++];
            op.IsExplicit = (h & 1) != 0;
            if ((h & 2) != 0) op.Explicit = ListItems(ref p, read);
            if ((h & 4) != 0) op.Added = ListItems(ref p, read);
            if ((h & 32) != 0) op.Prepended = ListItems(ref p, read);
            if ((h & 64) != 0) op.Appended = ListItems(ref p, read);
            if ((h & 8) != 0) op.Deleted = ListItems(ref p, read);
            if ((h & 16) != 0) op.Ordered = ListItems(ref p, read);
            return op;
        }

        List<T> ListItems<T>(ref int p, ItemReader<T> read)
        {
            long n = U64(ref p); var l = new List<T>((int)n);
            for (long i = 0; i < n; ++i) l.Add(read(ref p));
            return l;
        }

        UsdReference ReadReference(ref int p)
        {
            var r = new UsdReference { AssetPath = String((int)U32(ref p)), PrimPath = Path((int)U32(ref p)) };
            p += 16;
            long dictCount = U64(ref p);
            if (dictCount != 0) throw new InvalidDataException("References with customData are not supported");
            return r;
        }

        UsdReference ReadPayload(ref int p)
        {
            var r = new UsdReference { AssetPath = String((int)U32(ref p)), PrimPath = Path((int)U32(ref p)) };
            if (AtLeast(8)) p += 16;
            return r;
        }

        float[] ReadFloats(int p, int n) { var r = new float[n]; for (int i = 0; i < n; ++i) r[i] = BitConverter.ToSingle(data, p + i * 4); return r; }
        double[] ReadDoubles(int p, int n) { var r = new double[n]; for (int i = 0; i < n; ++i) r[i] = BitConverter.ToDouble(data, p + i * 8); return r; }
        float[] ReadHalfs(int p, int n) { var r = new float[n]; for (int i = 0; i < n; ++i) r[i] = Half(BitConverter.ToUInt16(data, p + i * 2)); return r; }

        public static float Half(ushort h)
        {
            int sign = (h >> 15) & 1, exp = (h >> 10) & 31, man = h & 1023;
            float v;
            if (exp == 0) v = man * (1f / 16777216f);
            else if (exp == 31) v = man == 0 ? float.PositiveInfinity : float.NaN;
            else v = (1f + man / 1024f) * (float)Math.Pow(2, exp - 15);
            return sign == 1 ? -v : v;
        }

        object DecodeInlined(ValueRep rep)
        {
            ulong pl = rep.Payload; uint lo = (uint)pl;
            switch (rep.Type)
            {
                case CrateType.Bool: return lo != 0;
                case CrateType.UChar: return (byte)lo;
                case CrateType.Int: return (int)lo;
                case CrateType.UInt: return lo;
                case CrateType.Int64: return (long)(int)lo;
                case CrateType.Half: return Half((ushort)lo);
                case CrateType.Float: return BitConverter.ToSingle(BitConverter.GetBytes(lo), 0);
                case CrateType.Double: return (double)BitConverter.ToSingle(BitConverter.GetBytes(lo), 0);
                case CrateType.Token: return Token((int)lo);
                case CrateType.String: return String((int)lo);
                case CrateType.AssetPath: return Token((int)lo);
                case CrateType.Specifier: case CrateType.Variability: case CrateType.Permission: return (int)lo;
                case CrateType.Vec2f: case CrateType.Vec3f: case CrateType.Vec4f: case CrateType.Vec2h: case CrateType.Vec3h: case CrateType.Vec4h:
                case CrateType.Vec2d: case CrateType.Vec3d: case CrateType.Vec4d: case CrateType.Vec2i: case CrateType.Vec3i: case CrateType.Vec4i:
                {
                    int n = rep.Type.ToString()[3] - '0';
                    var r = new float[n]; for (int i = 0; i < n; ++i) r[i] = (sbyte)((pl >> (8 * i)) & 0xFF);
                    return r;
                }
                case CrateType.Matrix2d: case CrateType.Matrix3d: case CrateType.Matrix4d:
                {
                    int n = rep.Type == CrateType.Matrix2d ? 2 : rep.Type == CrateType.Matrix3d ? 3 : 4;
                    var r = new double[n * n]; for (int i = 0; i < n; ++i) r[i * n + i] = (sbyte)((pl >> (8 * i)) & 0xFF);
                    return r;
                }
                case CrateType.ValueBlock: return null;
                default: return null;
            }
        }

        object DecodeArray(ValueRep rep)
        {
            var t = rep.Type;
            if (rep.Payload == 0) return EmptyArray(t);
            int p = (int)rep.Payload;
            long n = ArrayCount(ref p);
            switch (t)
            {
                case CrateType.Int: case CrateType.UInt:
                    if (rep.IsCompressed && n >= 16) return ReadCompressedInts32(ref p, n);
                    { var r = new int[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 4)); return r; }
                case CrateType.Int64: case CrateType.UInt64:
                    if (rep.IsCompressed && n >= 16) { long cs = U64(ref p); return DecodeInts64(data, p, (int)cs, n); }
                    { var r = new long[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 8)); return r; }
                case CrateType.Float:
                    if (rep.IsCompressed && n >= 16) return ReadCompressedReals(ref p, n, 4);
                    { var r = new float[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 4)); return r; }
                case CrateType.Double:
                    if (rep.IsCompressed && n >= 16) return ToDoubles(ReadCompressedReals(ref p, n, 8));
                    { var r = new double[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 8)); return r; }
                case CrateType.Half:
                    if (rep.IsCompressed && n >= 16) return ReadCompressedReals(ref p, n, 2);
                    { var r = new float[n]; for (long i = 0; i < n; ++i) r[i] = Half(BitConverter.ToUInt16(data, p + (int)i * 2)); return r; }
                case CrateType.Vec2f: return FloatArray(p, n * 2);
                case CrateType.Vec3f: return FloatArray(p, n * 3);
                case CrateType.Vec4f: case CrateType.Quatf: return FloatArray(p, n * 4);
                case CrateType.Vec2d: return ToFloats(DoubleArray(p, n * 2));
                case CrateType.Vec3d: return ToFloats(DoubleArray(p, n * 3));
                case CrateType.Vec4d: case CrateType.Quatd: return ToFloats(DoubleArray(p, n * 4));
                case CrateType.Vec2h: return HalfArray(p, n * 2);
                case CrateType.Vec3h: return HalfArray(p, n * 3);
                case CrateType.Vec4h: case CrateType.Quath: return HalfArray(p, n * 4);
                case CrateType.Matrix4d: return DoubleArray(p, n * 16);
                case CrateType.Token: { var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = Token((int)U32(ref p)); return r; }
                case CrateType.String: { var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = String((int)U32(ref p)); return r; }
                case CrateType.AssetPath: { var r = new string[n]; for (long i = 0; i < n; ++i) r[i] = Token((int)U32(ref p)); return r; }
                default: return null;
            }
        }

        static object EmptyArray(CrateType t)
        {
            switch (t)
            {
                case CrateType.Int: case CrateType.UInt: return new int[0];
                case CrateType.Int64: case CrateType.UInt64: return new long[0];
                case CrateType.Token: case CrateType.String: case CrateType.AssetPath: return new string[0];
                case CrateType.Matrix4d: case CrateType.Double: return new double[0];
                default: return new float[0];
            }
        }

        float[] ReadCompressedReals(ref int p, long n, int size)
        {
            byte code = data[p++];
            var r = new float[n];
            if (code == (byte)'i')
            {
                int[] ints = ReadCompressedInts32(ref p, n);
                for (long i = 0; i < n; ++i) r[i] = ints[i];
            }
            else if (code == (byte)'t')
            {
                uint lutSize = U32(ref p);
                var lut = new float[lutSize];
                for (uint i = 0; i < lutSize; ++i)
                {
                    lut[i] = size == 4 ? BitConverter.ToSingle(data, p) : size == 8 ? (float)BitConverter.ToDouble(data, p) : Half(BitConverter.ToUInt16(data, p));
                    p += size;
                }
                int[] idx = ReadCompressedInts32(ref p, n);
                for (long i = 0; i < n; ++i) r[i] = lut[idx[i]];
            }
            else throw new InvalidDataException("Unknown real array compression code " + code);
            return r;
        }

        float[] FloatArray(int p, long n) { var r = new float[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 4)); return r; }
        double[] DoubleArray(int p, long n) { var r = new double[n]; Buffer.BlockCopy(data, p, r, 0, (int)(n * 8)); return r; }
        float[] HalfArray(int p, long n) { var r = new float[n]; for (long i = 0; i < n; ++i) r[i] = Half(BitConverter.ToUInt16(data, p + (int)i * 2)); return r; }
        static float[] ToFloats(double[] d) { var r = new float[d.Length]; for (int i = 0; i < d.Length; ++i) r[i] = (float)d[i]; return r; }
        static double[] ToDoubles(float[] d) { var r = new double[d.Length]; for (int i = 0; i < d.Length; ++i) r[i] = d[i]; return r; }
    }

    internal sealed class ListOp<T>
    {
        public bool IsExplicit;
        public List<T> Explicit, Added, Prepended, Appended, Deleted, Ordered;
        public List<T> Effective()
        {
            var r = new List<T>();
            if (Prepended != null) r.AddRange(Prepended);
            if (Explicit != null) r.AddRange(Explicit);
            if (Added != null) r.AddRange(Added);
            if (Appended != null) r.AddRange(Appended);
            if (Deleted != null) r.RemoveAll(Deleted.Contains);
            return r;
        }
    }

    internal sealed class Layer
    {
        public readonly string FilePath;
        public readonly CrateFile Crate;
        public Layer(string path) { FilePath = System.IO.Path.GetFullPath(path); Crate = new CrateFile(FilePath); }
        public Spec GetSpec(string path) => Crate.Specs.TryGetValue(path, out var s) ? s : null;
        public object Get(Spec spec, string field) => spec != null && spec.Fields.TryGetValue(field, out var rep) ? Crate.Decode(rep) : null;
        public bool Has(Spec spec, string field) => spec != null && spec.Fields.ContainsKey(field);
        public object PseudoRootField(string field) => Get(GetSpec("/"), field);
    }
}
