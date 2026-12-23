#ifndef GRRP_GEOMETRY_DATA_INCLUDED
#define GRRP_GEOMETRY_DATA_INCLUDED

#define GRRP_LAYOUT_VERSION 4

#define GRRP_PAGE_SIZE 131072
#define GRRP_CLUSTER_HEADER_SIZE 32
#define GRRP_NORMAL_BITS 22u
#define GRRP_VOXEL_STRIDE 16
#define GRRP_VOXEL_HEADER_SIZE 16
#define GRRP_MAX_CLUSTER_VERTICES 64
#define GRRP_MAX_CLUSTER_TRIANGLES 128
#define GRRP_MAX_VOXELS_PER_CLUSTER 32
#define GRRP_TERRAIN_PATCH_QUADS 8
#define GRRP_TERRAIN_PATCH_VERTICES 81
#define GRRP_TERRAIN_PATCH_TRIANGLES 128
#define GRRP_INVALID 0xFFFFFFFFu

#define GRRP_LIST_OPAQUE 0
#define GRRP_LIST_MASKED 1
#define GRRP_LIST_VOXEL 2
#define GRRP_VOXEL_GBUFFER_MARKER (1.0 / 3.0)
#define GRRP_CLUSTER_GBUFFER_MARKER (2.0 / 3.0)
#define GRRP_LIST_TERRAIN 3
#define GRRP_LIST_SW_OPAQUE 4
#define GRRP_LIST_SW_MASKED 5
#define GRRP_LIST_IMPOSTOR 6
#define GRRP_LIST_TESSELLATED 7
#define GRRP_LIST_COUNT 8

#define GRRP_CLUSTER_FLAG_VOXEL 1u

#define GRRP_INSTANCE_ENABLED 1u
#define GRRP_INSTANCE_SHADOWS 2u
#define GRRP_INSTANCE_RESIDENT 4u
#define GRRP_INSTANCE_VOXELS 8u
#define GRRP_INSTANCE_STATIC 16u
#define GRRP_INSTANCE_ASSEMBLY 32u
#define GRRP_INSTANCE_PART 64u
#define GRRP_INSTANCE_IMPOSTOR 128u
#define GRRP_INSTANCE_FOLIAGE (1u << 13)
#define GRRP_INSTANCE_SKINNED (1u << 14)
#define GRRP_INSTANCE_SHADOWS_ONLY (1u << 15)
#define GRRP_INSTANCE_WPO (1u << 16)

#define GRRP_MATERIAL_MASKED 1u
#define GRRP_MATERIAL_TWO_SIDED 2u
#define GRRP_MATERIAL_FOLIAGE 4u
#define GRRP_MATERIAL_IMPOSTOR 8u
#define GRRP_MATERIAL_TESSELLATED 16u
#define GRRP_MATERIAL_WPO 32u

#define GRRP_VIEW_HIZ 1u
#define GRRP_VIEW_ORTHO 2u
#define GRRP_VIEW_SHADOW 4u
#define GRRP_VIEW_POST_PASS 8u
#define GRRP_VIEW_VIRTUAL 16u
#define GRRP_VIEW_NO_VOXELS 32u

struct GRRPMeshData
{
    float3 center;
    float radius;
    float3 aabbMin;
    uint nodeOffset;
    float3 aabbMax;
    uint groupOffset;
    uint clusterOffset;
    uint pageTableOffset;
    uint rootCount;
    uint pageCount;
    uint voxelLevelOffset;
    uint voxelLevelCount;
    uint rootPageCount;
    uint impostorClusterPlusOne;
};

struct GRRPNode
{
    float3 center;
    float radius;
    float error;
    uint childOffset;
    uint childCount;
    int group;
};

struct GRRPGroup
{
    float3 center;
    float radius;
    float error;
    uint clusterStart;
    uint clusterCount;
    uint pageAndDepth;
};

struct GRRPCluster
{
    float3 center;
    float radius;
    int refined;
    uint dataOffset;
    uint counts;
    uint page;
};

struct GRRPVoxelLevel
{
    uint clusterStart;
    uint clusterCount;
    float cellSize;
    uint pageRange;
};

struct GRRPInstance
{
    float4 objectToWorld0;
    float4 objectToWorld1;
    float4 objectToWorld2;
    float4 prevObjectToWorld0;
    float4 prevObjectToWorld1;
    float4 prevObjectToWorld2;
    uint meshIndex;
    uint materialOffset;
    uint flags;
    float voxelDistance;
    float3 boundsCenter;
    float boundsRadius;
    float4 assemblySphere;
    float4 assemblyParams; // switch error, assembly type, root owner, displacement radius in local space
};

struct GRRPAssemblyType
{
    uint placementStart;
    uint placementCount;
    uint partStart;
    uint ready;
};

struct GRRPAssemblyPlacement
{
    float4 row0;
    float4 row1;
    float4 row2;
    uint part;
    uint3 padding;
};

struct GRRPAssemblyPart
{
    uint meshIndex;
    uint materialOffset;
    uint padding;
    uint flags;
};

uint GRRPOwnerInstance(GRRPInstance instance, uint index)
{
    return (instance.flags & GRRP_INSTANCE_PART) != 0 ? asuint(instance.assemblyParams.z) : index;
}

struct GRRPMaterialSlot
{
    uint flags;
    uint alphaSlice;
    float alphaCutoff;
    uint shadingModel;
    float4 alphaST;
    float4 wpoParams0;
    float4 wpoParams1;
};

struct GRRPTerrain
{
    float3 origin;
    float heightScale;
    float3 size;
    uint heightSlice;
    uint resolution;
    uint materialIndex;
    uint maxLod;
    uint flags;
};

struct GRRPRasterRange
{
    uint offset;
    uint count;
    uint view;
    uint list;
};

uint GRRPClusterVertexCount(uint counts) { return counts & 0xFFu; }
uint GRRPClusterTriangleCount(uint counts) { return (counts >> 8) & 0xFFu; }
uint GRRPClusterSubmesh(uint counts) { return (counts >> 16) & 0xFFu; }
uint GRRPClusterFlags(uint counts) { return counts >> 24; }

uint GRRPGroupPage(uint pageAndDepth) { return pageAndDepth & 0xFFFFFFu; }
uint GRRPGroupDepth(uint pageAndDepth) { return pageAndDepth >> 24; }

uint GRRPEntryInstance(uint2 entry) { return entry.x & 0x00FFFFFFu; }
uint GRRPEntryLevel(uint2 entry) { return (entry.x >> 24) & 0xFu; }
// Bit 28 marks a software triangle entry. The material list remains in bits 30..31.
#define GRRP_ENTRY_SOFTWARE_TRIANGLE (1u << 28)
#define GRRP_ENTRY_IMPOSTOR (1u << 29)
bool GRRPEntryImpostor(uint2 entry) { return (entry.x & GRRP_ENTRY_IMPOSTOR) != 0; }
bool GRRPEntrySoftwareTriangle(uint2 entry) { return (entry.x & GRRP_ENTRY_SOFTWARE_TRIANGLE) != 0; }
uint GRRPEntryList(uint2 entry) { return entry.x >> 30; }
uint2 GRRPMakeEntry(uint instance, uint list, uint cluster) { return uint2(instance | (list << 30), cluster); }

uint GRRPPackVisibility(uint visibleIndex, uint triangleIndex) { return ((visibleIndex + 1u) << 7) | (triangleIndex & 0x7Fu); }
uint GRRPVisibilityIndex(uint packed) { return (packed >> 7) - 1u; }
uint GRRPVisibilityTriangle(uint packed) { return packed & 0x7Fu; }

float3 GRRPTransformPoint(float4 r0, float4 r1, float4 r2, float3 p)
{
    return float3(dot(r0.xyz, p) + r0.w, dot(r1.xyz, p) + r1.w, dot(r2.xyz, p) + r2.w);
}

float3 GRRPTransformDirection(float4 r0, float4 r1, float4 r2, float3 d)
{
    return float3(dot(r0.xyz, d), dot(r1.xyz, d), dot(r2.xyz, d));
}

float3 GRRPPositionRelative(float3 local, float3 translation, float3 origin)
{
    // Subtract the origins before adding the vertex offset.
    precise float3 position = (translation - origin) + local;
    return position;
}

float3 GRRPTransformPointRelative(float4 r0, float4 r1, float4 r2, float3 p, float3 origin)
{
    return GRRPPositionRelative(GRRPTransformDirection(r0, r1, r2, p), float3(r0.w, r1.w, r2.w), origin);
}

float3 GRRPTransformNormal(float4 r0, float4 r1, float4 r2, float3 n)
{
    float3 c0 = float3(r0.x, r1.x, r2.x);
    float3 c1 = float3(r0.y, r1.y, r2.y);
    float3 c2 = float3(r0.z, r1.z, r2.z);
    float3 x = cross(c1, c2);
    float3 y = cross(c2, c0);
    float3 z = cross(c0, c1);
    return x * n.x + y * n.y + z * n.z;
}

float GRRPMaxScale(float4 r0, float4 r1, float4 r2)
{
    float3 c0 = float3(r0.x, r1.x, r2.x);
    float3 c1 = float3(r0.y, r1.y, r2.y);
    float3 c2 = float3(r0.z, r1.z, r2.z);
    return sqrt(max(dot(c0, c0), max(dot(c1, c1), dot(c2, c2))));
}

float2 GRRPOctWrap(float2 v)
{
    return (1.0 - abs(v.yx)) * float2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
}

float3 GRRPDecodeOct(float2 e)
{
    float3 n = float3(e.x, e.y, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

float2 GRRPUnpackSnorm16x2(uint v)
{
    int2 i = int2(int(v << 16) >> 16, int(v) >> 16);
    return max(float2(i) / 32767.0, -1.0);
}

float3 GRRPUnpackNormal(uint packed)
{
    return GRRPDecodeOct(GRRPUnpackSnorm16x2(packed));
}

float3 GRRPDecodeNormal(uint packed)
{
    float2 oct = float2(packed & 2047u, (packed >> 11) & 2047u) / 2047.0 * 2.0 - 1.0;
    return GRRPDecodeOct(oct);
}

// Tangent frame of a triangle from its object-space positions and uvs; w is the bitangent sign.
float4 GRRPTriangleTangent(float3 p0, float3 p1, float3 p2, float2 uv0, float2 uv1, float2 uv2, float3 normal)
{
    float3 e1 = p1 - p0;
    float3 e2 = p2 - p0;
    float2 d1 = uv1 - uv0;
    float2 d2 = uv2 - uv0;
    float det = d1.x * d2.y - d2.x * d1.y;
    if (abs(det) < 1e-12)
    {
        float3 t = normalize(cross(normal, abs(normal.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));
        return float4(t, 1.0);
    }
    float inv = 1.0 / det;
    float3 tangent = (e1 * d2.y - e2 * d1.y) * inv;
    float3 bitangent = (e2 * d1.x - e1 * d2.x) * inv;
    tangent = tangent - normal * dot(normal, tangent);
    float len = length(tangent);
    tangent = len > 1e-12 ? tangent / len : normalize(cross(normal, float3(0, 1, 0)) + 1e-6);
    return float4(tangent, dot(cross(normal, tangent), bitangent) < 0.0 ? -1.0 : 1.0);
}

float4 GRRPUnpackColor(uint packed)
{
    return float4(packed & 0xFFu, (packed >> 8) & 0xFFu, (packed >> 16) & 0xFFu, packed >> 24) / 255.0;
}

uint3 GRRPUnpackTriangle(uint packed)
{
    return uint3(packed & 0xFFu, (packed >> 8) & 0xFFu, (packed >> 16) & 0xFFu);
}

uint4 GRRPUnpackVoxelCell(uint packed)
{
    return uint4(packed & 0xFFu, (packed >> 8) & 0xFFu, (packed >> 16) & 0xFFu, packed >> 24);
}

float GRRPProjectedError(float3 center, float radius, float error, float3 viewPosition, float lodScale, float nearPlane, bool ortho)
{
    if (ortho)
        return error * lodScale;
    float distance = max(length(center - viewPosition) - radius, nearPlane);
    return error * lodScale / distance;
}

#endif
