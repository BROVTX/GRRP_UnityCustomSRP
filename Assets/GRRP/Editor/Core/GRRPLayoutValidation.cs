using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace GRRP.Editor
{
    public static class GRRPLayoutValidation
    {
        [MenuItem("Tools/GRRP/Tests/Validate Binary Layouts")]
        public static void Run()
        {
            Validate();
            Debug.Log("GRRP binary layout validation passed.");
        }

        internal static void Validate()
        {
            string geometry = ReadSource("ShaderLibrary/Geometry/GeometryData.hlsl");
            string lighting = ReadSource("ShaderLibrary/Lighting.hlsl");
            string localShadows = ReadSource("ShaderLibrary/LocalShadows.hlsl");
            string sdf = ReadSource("ShaderLibrary/DistanceFieldTrace.hlsl");
            string builder = ReadSource("Native~/Source/Builder.cpp");
            string plugin = ReadSource("Native~/Source/Plugin.cpp");

            CheckNumber(geometry, "GRRP_LAYOUT_VERSION", GeometryFormat.LayoutVersion);
            CheckNumber(geometry, "GRRP_PAGE_SIZE", GeometryFormat.PageSize);
            CheckNumber(geometry, "GRRP_LIST_COUNT", ClusterRenderer.ListCount);
            CheckNumber(builder, "kLayoutVersion", GeometryFormat.LayoutVersion);
            CheckNumber(builder, "kFileVersion", GeometryFormat.FileVersion);
            CheckNumber(builder, "kPageSize", GeometryFormat.PageSize);
            CheckNumber(builder, "kOutputMagic", GeometryFormat.Magic);
            CheckNumber(plugin, "kLayoutVersion", GeometryFormat.LayoutVersion);
            CheckNumber(plugin, "kAbiVersion", NativeRaster.AbiVersion);
            CheckNumber(plugin, "kPacketMagic", NativeRaster.PacketMagic);
            CheckNumber(plugin, "kSrvCount", NativeRaster.BindingCount);
            CheckNumber(lighting, "GRRP_LIGHT_SHAPE_MASK", PunctualLightFlags.ShapeMask);
            CheckNumber(lighting, "GRRP_LIGHT_RT_LOCAL", PunctualLightFlags.RayTracedLocal);
            CheckNumber(lighting, "GRRP_LIGHT_RT_GLOBAL", PunctualLightFlags.RayTracedGlobal);
            CheckNumber(lighting, "GRRP_LIGHT_RT_MASK", PunctualLightFlags.RayTracedMask);
            CheckNumber(lighting, "GRRP_LIGHT_SHADOW_STRENGTH_SHIFT", (uint)PunctualLightFlags.ShadowStrengthShift);
            CheckNumber(lighting, "GRRP_LIGHT_SHADOW_STRENGTH_MASK", PunctualLightFlags.ShadowStrengthMask);

            CheckLayout<GpuMeshData>(geometry, "GRRPMeshData");
            CheckLayout<GpuNode>(geometry, "GRRPNode");
            CheckLayout<GpuGroup>(geometry, "GRRPGroup");
            CheckLayout<GpuCluster>(geometry, "GRRPCluster");
            CheckLayout<GpuVoxelLevel>(geometry, "GRRPVoxelLevel");
            CheckLayout<GpuInstance>(geometry, "GRRPInstance");
            CheckLayout<GpuMaterialSlot>(geometry, "GRRPMaterialSlot");
            CheckLayout<GpuPunctualLight>(lighting, "GRRPPunctualLight");
            CheckLayout<LocalShadowAtlas.Face>(localShadows, "GRRPLocalShadowFace");
            CheckLayout<GpuTerrain>(geometry, "GRRPTerrain");
            CheckLayout<GpuAssemblyType>(geometry, "GRRPAssemblyType");
            CheckLayout<GpuAssemblyPlacement>(geometry, "GRRPAssemblyPlacement");
            CheckLayout<GpuAssemblyPart>(geometry, "GRRPAssemblyPart");
            CheckLayout<MeshDistanceField.Node>(sdf, "SdfNode");
            CheckLayout<MeshDistanceField.Surface>(sdf, "SdfSurface");
            CheckLayout<SdfMaterialTable.MaterialData>(sdf, "SdfMaterial");

            ValidateGeometryHeader();
            CheckLayout<GeometryFileHeader>(builder, "FileHeader");
            CheckLayout<PageEntry>(builder, "PageEntry");
            CheckLayout<GpuNode>(builder, "GpuNode");
            CheckLayout<GpuGroup>(builder, "GpuGroup");
            CheckLayout<GpuCluster>(builder, "GpuCluster");
            CheckLayout<GpuVoxelLevel>(builder, "GpuVoxelLevel");
            CheckLayout<NativeResourceBinding>(plugin, "ResourceBinding");
            CheckLayout<NativeRasterPacket>(plugin, "RasterPacket");
            CheckLayout<NativeStatus>(plugin, "Status");
        }

        internal static void ValidateGeometryHeader() =>
            Require(Marshal.SizeOf<GeometryFileHeader>() == GeometryFormat.HeaderSize, "GeometryFileHeader has the wrong file header size.");

        static string ReadSource(string path)
        {
            string source = File.ReadAllText(Path.Combine(Application.dataPath, "GRRP", path));
            return Regex.Replace(source, @"//[^\r\n]*|/\*[\s\S]*?\*/", "");
        }

        static void CheckNumber(string source, string name, uint expected)
        {
            Match match = Regex.Match(source, $@"(?:#define[ \t]+|\bconstexpr[ \t]+uint32_t[ \t]+){name}\b[ \t]*(?:=[ \t]*)?(0x[\da-fA-F]+|\d+)[uU]?[ \t]*(?:;|\r?$)", RegexOptions.Multiline);
            Require(match.Success, $"Missing layout constant {name}.");
            string value = match.Groups[1].Value;
            uint actual = value.StartsWith("0x", StringComparison.Ordinal)
                ? uint.Parse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : uint.Parse(value, CultureInfo.InvariantCulture);
            Require(actual == expected, $"{name} is {actual}, expected {expected}.");
        }

        // These structured buffers use 32-bit scalar alignment. The native file and packet
        // structs also contain naturally aligned 64-bit fields and Windows x64 pointers.
        static void CheckLayout<T>(string source, string name) where T : struct
        {
            Type managed = typeof(T);
            Match block = Regex.Match(source, $@"\bstruct\s+{name}\s*\{{([^}}]*)\}}\s*;");
            Require(block.Success, $"Missing declaration for {name}.");
            int offset = 0, alignment = 4, fieldCount = 0;
            foreach (string statement in block.Groups[1].Value.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(statement))
                    continue;

                Match declaration = Regex.Match(statement, @"^\s*(\w+\*?)\s+(.+?)\s*$", RegexOptions.Singleline);
                Require(declaration.Success, $"Unsupported field declaration in {name}: {statement.Trim()}");
                var (type, width, elements) = SourceType(declaration.Groups[1].Value);
                alignment = Math.Max(alignment, width);
                foreach (string entry in declaration.Groups[2].Value.Split(','))
                {
                    Match field = Regex.Match(entry, @"^\s*(\w+)(?:\[(\w+)\])?\s*$");
                    Require(field.Success, $"Unsupported field in {name}: {entry.Trim()}");
                    string fieldName = field.Groups[1].Value;
                    string extent = field.Groups[2].Value;
                    int count = extent == "" ? elements : extent == "kSrvCount" ? NativeRaster.BindingCount : int.Parse(extent, CultureInfo.InvariantCulture);
                    offset = Align(offset, width);

                    if (fieldName == "padding" && name == "GRRPAssemblyPlacement")
                    {
                        for (int i = 0; i < count; i++)
                            CheckField(managed, name, "padding" + i, type, 1, offset + i * width);
                        fieldCount += count;
                    }
                    else
                    {
                        if (name == "SdfNode")
                            fieldName = fieldName == "lo" ? "min" : fieldName == "hi" ? "max" : fieldName;
                        if (name == "FileHeader" && fieldName == "reserved")
                            fieldName = nameof(GeometryFileHeader.impostorClusterPlusOne);
                        if (type == typeof(NativeResourceBinding))
                            CheckField(managed, name, fieldName, typeof(byte), count * Marshal.SizeOf<NativeResourceBinding>(), offset);
                        else
                            CheckField(managed, name, fieldName, type, count, offset);
                        fieldCount++;
                    }
                    int elementSize = type == typeof(NativeResourceBinding) ? Marshal.SizeOf<NativeResourceBinding>() : width;
                    offset += elementSize * count;
                }
            }
            int size = Align(offset, alignment);
            Require(size == Marshal.SizeOf<T>() && fieldCount == managed.GetFields(BindingFlags.Instance | BindingFlags.Public).Length,
                $"{name} has {fieldCount} fields and stride {size}, which differ from {managed.Name}.");
        }

        static (Type type, int alignment, int count) SourceType(string type) => type switch
        {
            "float" => (typeof(float), 4, 1),
            "float2" => (typeof(float), 4, 2),
            "float3" => (typeof(float), 4, 3),
            "float4" => (typeof(float), 4, 4),
            "float4x4" => (typeof(float), 4, 16),
            "uint" or "uint32_t" => (typeof(uint), 4, 1),
            "uint2" => (typeof(uint), 4, 2),
            "uint3" => (typeof(uint), 4, 3),
            "int" or "int32_t" => (typeof(int), 4, 1),
            "uint64_t" => (typeof(ulong), 8, 1),
            "void*" => (typeof(IntPtr), 8, 1),
            "ResourceBinding" => (typeof(NativeResourceBinding), 8, 1),
            "char" => (typeof(byte), 1, 1),
            _ => throw new InvalidDataException($"Unsupported layout field type {type}.")
        };

        static void CheckField(Type managed, string source, string name, Type element, int count, int offset)
        {
            FieldInfo field = managed.GetField(name);
            Require(field != null, $"Missing {managed.Name}.{name} for {source}.");
            var fixedBuffer = field.GetCustomAttribute<FixedBufferAttribute>();
            Type fieldType = fixedBuffer?.ElementType ?? field.FieldType;
            int fieldCount = fixedBuffer?.Length ?? 1;
            if (fieldType == typeof(Vector2) || fieldType == typeof(Vector3) || fieldType == typeof(Vector4) || fieldType == typeof(Matrix4x4))
            {
                fieldCount = Marshal.SizeOf(fieldType) / sizeof(float);
                fieldType = typeof(float);
            }
            int managedOffset = Marshal.OffsetOf(managed, name).ToInt32();
            Require(fieldType == element && fieldCount == count && managedOffset == offset,
                $"{source}.{name} uses {element.Name}[{count}] at offset {offset}; {managed.Name} uses {fieldType.Name}[{fieldCount}] at {managedOffset}.");
        }

        static int Align(int offset, int alignment) => (offset + alignment - 1) / alignment * alignment;

        static void Require(bool valid, string message)
        {
            if (!valid)
                throw new InvalidDataException("GRRP layout validation: " + message);
        }
    }
}
