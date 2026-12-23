#ifndef GRRP_GEOMETRY_FETCH_INCLUDED
#define GRRP_GEOMETRY_FETCH_INCLUDED

#include "GeometryData.hlsl"

#ifndef GRRP_REGISTER
#define GRRP_REGISTER(r)
#endif

StructuredBuffer<uint2> _GRRPVisible GRRP_REGISTER(t0);
StructuredBuffer<GRRPCluster> _GRRPClusters GRRP_REGISTER(t1);
StructuredBuffer<GRRPMeshData> _GRRPMeshes GRRP_REGISTER(t2);
StructuredBuffer<GRRPInstance> _GRRPInstances GRRP_REGISTER(t3);
StructuredBuffer<uint> _GRRPPageTable GRRP_REGISTER(t4);
ByteAddressBuffer _GRRPPagePool GRRP_REGISTER(t5);
StructuredBuffer<GRRPMaterialSlot> _GRRPMaterials GRRP_REGISTER(t6);
StructuredBuffer<uint> _GRRPInstanceMaterials GRRP_REGISTER(t7);
Texture2DArray<float> _GRRPAlphaAtlas GRRP_REGISTER(t8);
StructuredBuffer<GRRPTerrain> _GRRPTerrains GRRP_REGISTER(t9);
Texture2DArray<float> _GRRPHeightAtlas GRRP_REGISTER(t10);
StructuredBuffer<float4> _GRRPTerrainLods GRRP_REGISTER(t11);

struct GRRPVertex
{
    float3 position;
    float3 normal;
    float2 uv;
    float4 color;
};

uint GRRPClusterAddress(GRRPCluster cluster, GRRPMeshData mesh)
{
    uint slot = _GRRPPageTable[mesh.pageTableOffset + cluster.page];
    return slot * GRRP_PAGE_SIZE + cluster.dataOffset;
}

struct GRRPClusterCodec
{
    uint stream;
    int3 positionBase;
    float positionStep;
    int2 uvBase;
    float uvStep;
    uint colorBase;
    uint fieldBits;
    uint colorBits;
    uint stride;
    uint triangles;
    uint indexBits;
    uint deltaBits;
    uint triangleStride;
};

uint GRRPFieldBits(uint fieldBits, uint field) { return (fieldBits >> (field * 5u)) & 31u; }
uint GRRPColorBits(uint colorBits, uint channel) { return (colorBits >> (channel * 4u)) & 15u; }

GRRPClusterCodec GRRPLoadCodec(uint address, uint vertexCount)
{
    uint4 a = _GRRPPagePool.Load4(address);
    uint4 b = _GRRPPagePool.Load4(address + 16);
    GRRPClusterCodec codec;
    codec.stream = address + GRRP_CLUSTER_HEADER_SIZE;
    codec.positionBase = int3(a.xyz);
    codec.uvBase = int2(a.w, b.x);
    codec.colorBase = b.y;
    codec.fieldBits = b.z;
    codec.colorBits = b.w;
    codec.positionStep = exp2(float(int((b.w >> 16) & 0xFFu) - 128));
    codec.uvStep = exp2(float(int(b.w >> 24) - 128));
    uint stride = GRRP_NORMAL_BITS;
    [unroll]
    for (uint f = 0u; f < 5u; f++)
        stride += GRRPFieldBits(b.z, f);
    [unroll]
    for (uint c = 0u; c < 4u; c++)
        stride += GRRPColorBits(b.w, c);
    codec.stride = stride;
    codec.triangles = codec.stream + ((vertexCount * stride + 31u) / 32u) * 4u;
    codec.indexBits = vertexCount > 1u ? firstbithigh(vertexCount - 1u) + 1u : 0u;
    bool deltaMode = ((b.z >> 25) & 1u) != 0u;
    codec.deltaBits = deltaMode ? (b.z >> 26) & 15u : 0u;
    codec.triangleStride = deltaMode ? codec.indexBits + 2u * codec.deltaBits : 3u * codec.indexBits;
    return codec;
}

uint GRRPReadBits(uint stream, uint bitOffset, uint count)
{
    if (count == 0u)
        return 0u;
    uint2 words = _GRRPPagePool.Load2(stream + (bitOffset >> 5) * 4u);
    uint shift = bitOffset & 31u;
    uint value = words.x >> shift;
    if (shift != 0u)
        value |= words.y << (32u - shift);
    return count >= 32u ? value : value & ((1u << count) - 1u);
}

struct GRRPBitWindow
{
    uint w[6];
    uint bit;
};

GRRPBitWindow GRRPLoadWindow(uint stream, uint bitOffset)
{
    uint address = stream + (bitOffset >> 5) * 4u;
    uint4 a = _GRRPPagePool.Load4(address);
    uint2 b = _GRRPPagePool.Load2(address + 16u);
    GRRPBitWindow window;
    window.w[0] = a.x;
    window.w[1] = a.y;
    window.w[2] = a.z;
    window.w[3] = a.w;
    window.w[4] = b.x;
    window.w[5] = b.y;
    window.bit = bitOffset & 31u;
    return window;
}

uint GRRPTakeBits(inout GRRPBitWindow window, uint count)
{
    uint index = window.bit >> 5;
    uint shift = window.bit & 31u;
    uint value = window.w[index] >> shift;
    if (shift != 0u)
        value |= window.w[min(index + 1u, 5u)] << (32u - shift);
    window.bit += count;
    if (count == 0u)
        return 0u;
    return count >= 32u ? value : value & ((1u << count) - 1u);
}

uint GRRPPositionBits(GRRPClusterCodec codec)
{
    return GRRPFieldBits(codec.fieldBits, 0u) + GRRPFieldBits(codec.fieldBits, 1u) + GRRPFieldBits(codec.fieldBits, 2u);
}

float3 GRRPLoadPosition(GRRPClusterCodec codec, uint index)
{
    GRRPBitWindow window = GRRPLoadWindow(codec.stream, index * codec.stride);
    int3 q;
    q.x = int(GRRPTakeBits(window, GRRPFieldBits(codec.fieldBits, 0u)));
    q.y = int(GRRPTakeBits(window, GRRPFieldBits(codec.fieldBits, 1u)));
    q.z = int(GRRPTakeBits(window, GRRPFieldBits(codec.fieldBits, 2u)));
    return float3(codec.positionBase + q) * codec.positionStep;
}

float3 GRRPLoadNormal(GRRPClusterCodec codec, uint index)
{
    return GRRPDecodeNormal(GRRPReadBits(codec.stream, index * codec.stride + GRRPPositionBits(codec), GRRP_NORMAL_BITS));
}

float2 GRRPLoadUV(GRRPClusterCodec codec, uint index)
{
    uint bu = GRRPFieldBits(codec.fieldBits, 3u), bv = GRRPFieldBits(codec.fieldBits, 4u);
    uint offset = index * codec.stride + GRRPPositionBits(codec) + GRRP_NORMAL_BITS;
    int2 q = codec.uvBase + int2(GRRPReadBits(codec.stream, offset, bu), GRRPReadBits(codec.stream, offset + bu, bv));
    return float2(q) * codec.uvStep;
}

GRRPVertex GRRPLoadVertex(GRRPClusterCodec codec, uint index)
{
    GRRPBitWindow window = GRRPLoadWindow(codec.stream, index * codec.stride);
    uint bx = GRRPFieldBits(codec.fieldBits, 0u), by = GRRPFieldBits(codec.fieldBits, 1u), bz = GRRPFieldBits(codec.fieldBits, 2u);
    uint bu = GRRPFieldBits(codec.fieldBits, 3u), bv = GRRPFieldBits(codec.fieldBits, 4u);
    GRRPVertex v;
    int3 p;
    p.x = int(GRRPTakeBits(window, bx));
    p.y = int(GRRPTakeBits(window, by));
    p.z = int(GRRPTakeBits(window, bz));
    v.position = float3(codec.positionBase + p) * codec.positionStep;
    v.normal = GRRPDecodeNormal(GRRPTakeBits(window, GRRP_NORMAL_BITS));
    int2 uv;
    uv.x = int(GRRPTakeBits(window, bu));
    uv.y = int(GRRPTakeBits(window, bv));
    v.uv = float2(codec.uvBase + uv) * codec.uvStep;
    uint color = 0u;
    [unroll]
    for (uint c = 0u; c < 4u; c++)
        color |= (((codec.colorBase >> (c * 8u)) & 0xFFu) + GRRPTakeBits(window, GRRPColorBits(codec.colorBits, c))) << (c * 8u);
    v.color = GRRPUnpackColor(color);
    return v;
}

int GRRPUnZigZag(uint value) { return int(value >> 1) ^ -int(value & 1u); }

uint GRRPPairBits(uint2 words, uint bit, uint count)
{
    uint value = bit >= 32u ? words.y >> (bit - 32u) : (words.x >> bit) | (bit != 0u ? words.y << (32u - bit) : 0u);
    return count >= 32u ? value : value & ((1u << count) - 1u);
}

uint3 GRRPLoadTriangle(GRRPClusterCodec codec, uint triangleIndex)
{
    uint offset = triangleIndex * codec.triangleStride;
    uint2 words = _GRRPPagePool.Load2(codec.triangles + (offset >> 5) * 4u);
    uint bit = offset & 31u;
    uint i0 = GRRPPairBits(words, bit, codec.indexBits);
    if (((codec.fieldBits >> 25) & 1u) != 0u)
    {
        int d1 = GRRPUnZigZag(GRRPPairBits(words, bit + codec.indexBits, codec.deltaBits));
        int d2 = GRRPUnZigZag(GRRPPairBits(words, bit + codec.indexBits + codec.deltaBits, codec.deltaBits));
        return uint3(i0, uint(int(i0) + d1), uint(int(i0) + d2));
    }
    return uint3(i0, GRRPPairBits(words, bit + codec.indexBits, codec.indexBits), GRRPPairBits(words, bit + 2u * codec.indexBits, codec.indexBits));
}

struct GRRPVoxel
{
    float3 center;
    float halfSize;
    float coverage;
    float3 normal;
    float2 uv;
};

GRRPVoxel GRRPLoadVoxel(uint address, uint index)
{
    float4 header = asfloat(_GRRPPagePool.Load4(address));
    uint4 data = _GRRPPagePool.Load4(address + GRRP_VOXEL_HEADER_SIZE + index * GRRP_VOXEL_STRIDE);
    uint4 cell = GRRPUnpackVoxelCell(data.x);
    GRRPVoxel v;
    v.halfSize = header.w * 0.5;
    v.center = header.xyz + (float3(cell.xyz) + 0.5) * header.w;
    v.coverage = cell.w / 255.0;
    v.normal = GRRPUnpackNormal(data.y);
    v.uv = asfloat(data.zw);
    return v;
}

static const float3 kGRRPVoxelAxes[3] = { float3(1, 0, 0), float3(0, 1, 0), float3(0, 0, 1) };

float3 GRRPVoxelFaceCorner(GRRPVoxel voxel, float3 facing, uint corner)
{
    float3 offset = facing;
    if (corner == 1) offset.x = -offset.x;
    else if (corner == 2) offset.y = -offset.y;
    else if (corner == 3) offset.z = -offset.z;
    else if (corner == 4) offset.xy = -offset.xy;
    else if (corner == 5) offset.yz = -offset.yz;
    else if (corner == 6) offset.xz = -offset.xz;
    return voxel.center + offset * voxel.halfSize;
}

uint3 GRRPVoxelFaceTriangle(uint face)
{
    static const uint3 kTriangles[6] = { uint3(0, 1, 4), uint3(0, 4, 2), uint3(0, 2, 5), uint3(0, 5, 3), uint3(0, 3, 6), uint3(0, 6, 1) };
    return kTriangles[face];
}

uint GRRPTerrainPatchX(uint code) { return code & 0x3FFu; }
uint GRRPTerrainPatchY(uint code) { return (code >> 10) & 0x3FFu; }
uint GRRPTerrainPatchLod(uint code) { return (code >> 20) & 0xFu; }
uint GRRPTerrainPatchQuadrants(uint code) { return (code >> 24) & 0xFu; }
uint GRRPMakeTerrainPatch(uint x, uint y, uint lod, uint quadrants) { return x | (y << 10) | (lod << 20) | (quadrants << 24); }

float GRRPTerrainHeight(GRRPTerrain terrain, float2 texel, SamplerState linearClamp)
{
    float2 uv = (texel + 0.5) / float(terrain.resolution);
    return _GRRPHeightAtlas.SampleLevel(linearClamp, float3(uv, terrain.heightSlice), 0) * terrain.heightScale;
}

float3 GRRPTerrainLocalVertex(GRRPTerrain terrain, uint code, uint2 gridVertex, float2 lodOriginXZ, SamplerState linearClamp)
{
    uint lod = GRRPTerrainPatchLod(code);
    float spacing = float(1u << lod);
    float2 patchOrigin = float2(GRRPTerrainPatchX(code), GRRPTerrainPatchY(code)) * (GRRP_TERRAIN_PATCH_QUADS * spacing);
    float2 texel = patchOrigin + float2(gridVertex) * spacing;
    float texelSize = terrain.size.x / float(terrain.resolution - 1u);
    precise float2 offset = (terrain.origin.xz - lodOriginXZ) + texel * texelSize;

    float4 range = _GRRPTerrainLods[terrain.flags + lod];
    float distance = length(offset);
    float morph = saturate((distance - range.x) * range.y);
    float2 fracPart = frac(float2(gridVertex) * 0.5) * 2.0;
    texel -= fracPart * spacing * morph;
    texel = clamp(texel, 0.0, float(terrain.resolution - 1u));

    float height = GRRPTerrainHeight(terrain, texel, linearClamp);
    return float3(texel.x * texelSize, height, texel.y * texelSize);
}

bool GRRPTerrainQuadVisible(uint quadrants, uint2 quad)
{
    uint q = (quad.x >= GRRP_TERRAIN_PATCH_QUADS / 2 ? 1u : 0u) | (quad.y >= GRRP_TERRAIN_PATCH_QUADS / 2 ? 2u : 0u);
    return (quadrants & (1u << q)) != 0;
}

uint3 GRRPTerrainTriangle(uint triangleIndex, out uint2 quad)
{
    uint quadIndex = triangleIndex >> 1;
    quad = uint2(quadIndex % GRRP_TERRAIN_PATCH_QUADS, quadIndex / GRRP_TERRAIN_PATCH_QUADS);
    uint stride = GRRP_TERRAIN_PATCH_QUADS + 1;
    uint v0 = quad.y * stride + quad.x;
    uint v1 = v0 + 1;
    uint v2 = v0 + stride;
    uint v3 = v2 + 1;
    bool flip = ((quad.x + quad.y) & 1u) != 0;
    if ((triangleIndex & 1u) == 0)
        return flip ? uint3(v0, v2, v1) : uint3(v0, v3, v1);
    return flip ? uint3(v1, v2, v3) : uint3(v0, v2, v3);
}

#endif
