using System.Runtime.InteropServices;
using UnityEngine;

namespace GRRP
{
    static class GeometryFormat
    {
        public const uint Magic = 0x45475247u;
        public const uint FileVersion = 1;
        public const uint LayoutVersion = 4;
        public const int PageSize = 131072;
        public const int HeaderSize = 168;
        public const uint Invalid = 0xFFFFFFFFu;
        public const int MaxVoxelLevels = 8;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GeometryFileHeader
    {
        public uint magic;
        public uint version;
        public uint layoutVersion;
        public uint flags;
        public Vector3 center;
        public float radius;
        public Vector3 aabbMin;
        public Vector3 aabbMax;
        public uint nodeCount;
        public uint groupCount;
        public uint clusterCount;
        public uint pageCount;
        public uint rootCount;
        public uint rootPageCount;
        public uint voxelLevelCount;
        public uint submeshCount;
        public uint triangleCount;
        public uint dependencyCount;
        public uint maxDepth;
        public uint impostorClusterPlusOne;
        public ulong nodesOffset;
        public ulong groupsOffset;
        public ulong clustersOffset;
        public ulong voxelLevelsOffset;
        public ulong pagesOffset;
        public ulong dependenciesOffset;
        public ulong dataOffset;
        public ulong fileSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuNode
    {
        public Vector3 center;
        public float radius;
        public float error;
        public uint childOffset;
        public uint childCount;
        public int group;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuGroup
    {
        public Vector3 center;
        public float radius;
        public float error;
        public uint clusterStart;
        public uint clusterCount;
        public uint pageAndDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuCluster
    {
        public Vector3 center;
        public float radius;
        public int refined;
        public uint dataOffset;
        public uint counts;
        public uint page;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuVoxelLevel
    {
        public uint clusterStart;
        public uint clusterCount;
        public float cellSize;
        public uint pageRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PageEntry
    {
        public ulong offset;
        public uint size;
        public uint dependencyStart;
        public uint dependencyCount;
        public uint reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuMeshData
    {
        public Vector3 center;
        public float radius;
        public Vector3 aabbMin;
        public uint nodeOffset;
        public Vector3 aabbMax;
        public uint groupOffset;
        public uint clusterOffset;
        public uint pageTableOffset;
        public uint rootCount;
        public uint pageCount;
        public uint voxelLevelOffset;
        public uint voxelLevelCount;
        public uint rootPageCount;
        public uint impostorClusterPlusOne;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuAssemblyType
    {
        public uint placementStart;
        public uint placementCount;
        public uint partStart;
        public uint ready;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuAssemblyPlacement
    {
        public Vector4 row0;
        public Vector4 row1;
        public Vector4 row2;
        public uint part;
        public uint padding0;
        public uint padding1;
        public uint padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuAssemblyPart
    {
        public uint meshIndex;
        public uint materialOffset;
        public uint padding;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuInstance
    {
        public Vector4 objectToWorld0;
        public Vector4 objectToWorld1;
        public Vector4 objectToWorld2;
        public Vector4 prevObjectToWorld0;
        public Vector4 prevObjectToWorld1;
        public Vector4 prevObjectToWorld2;
        public uint meshIndex;
        public uint materialOffset;
        public uint flags;
        public float voxelDistance;
        public Vector3 boundsCenter;
        public float boundsRadius;
        public Vector4 assemblySphere;
        public Vector4 assemblyParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuMaterialSlot
    {
        public uint flags;
        public uint alphaSlice;
        public float alphaCutoff;
        public uint shadingModel;
        public Vector4 alphaST;
        public Vector4 wpoParams0;
        public Vector4 wpoParams1;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GpuTerrain
    {
        public Vector3 origin;
        public float heightScale;
        public Vector3 size;
        public uint heightSlice;
        public uint resolution;
        public uint materialIndex;
        public uint maxLod;
        public uint flags;
    }

    static class GpuFlags
    {
        public const uint InstanceEnabled = 1u;
        public const uint InstanceShadows = 2u;
        public const uint InstanceResident = 4u;
        public const uint InstanceVoxels = 8u;
        public const uint InstanceStatic = 16u;
        public const uint InstanceAssembly = 32u;
        public const uint InstancePart = 64u;
        public const uint InstanceImpostor = 128u;
        public const int InstanceLayerShift = 8;
        public const uint InstanceFoliage = 1u << 13;
        public const uint InstanceSkinned = 1u << 14;
        public const uint InstanceShadowsOnly = 1u << 15;
        public const uint InstanceWpo = 1u << 16;

        public const uint MaterialMasked = 1u;
        public const uint MaterialTwoSided = 2u;
        public const uint MaterialFoliage = 4u;
        public const uint MaterialImpostor = 8u;
        public const uint MaterialTessellated = 16u;
        public const uint MaterialWpo = 32u;

        public const uint ViewHiZ = 1u;
        public const uint ViewOrtho = 2u;
        public const uint ViewShadow = 4u;
        public const uint ViewPostPass = 8u;
        public const uint ViewVirtual = 16u;
        public const uint ViewNoVoxels = 32u;
    }
}
