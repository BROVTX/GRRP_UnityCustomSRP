#ifndef GRRP_VOXEL_RASTER_INCLUDED
#define GRRP_VOXEL_RASTER_INCLUDED

// Voxel coverage and identity shared by the hardware and software voxel rasterizers, so both
// produce the same visibility for the same voxel.

uint GRRPHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

uint GRRPVoxelSeed(uint instance, uint cluster, uint voxelIndex)
{
    return GRRPHash(instance * 0x9e3779b9u ^ cluster * 0x85ebca6bu ^ voxelIndex);
}

float GRRPStochasticThreshold(float2 pixel, uint seed, uint frame)
{
    uint h = GRRPHash(uint(pixel.x) | (uint(pixel.y) << 16));
    h = GRRPHash(h ^ seed ^ (frame * 0x9e3779b9u));
    return float(h & 0xFFFFu) / 65536.0;
}

// rasterParams.x packs the coverage mode, threshold and jitter strength; rasterParams.z is the frame.
bool GRRPVoxelCovers(float2 pixel, float coverage, uint seed, float4 rasterParams)
{
    uint packed = asuint(rasterParams.x);
    uint mode = packed & 0xFFu;
    float threshold = float((packed >> 8) & 0xFFu) / 255.0;
    if (mode == 0u)
        return coverage >= threshold;
    uint2 p = uint2(pixel) & 3u;
    const float bayer[16] = { 0.0, 8.0, 2.0, 10.0, 12.0, 4.0, 14.0, 6.0, 3.0, 11.0, 1.0, 9.0, 15.0, 7.0, 13.0, 5.0 };
    float sampleThreshold = mode == 1u
        ? frac((bayer[p.y * 4u + p.x] + 0.5) / 16.0 + float(seed & 0xFFFFu) / 65536.0)
        : GRRPStochasticThreshold(pixel, seed, asuint(rasterParams.z));
    sampleThreshold = lerp(threshold, sampleThreshold, float((packed >> 16) & 0xFFu) / 255.0);
    return sampleThreshold < coverage;
}

// Visibility payload slot of a voxel face, as emitted by the voxel mesh shader: its three
// visible faces are, in order, the faces normal to Z, X and Y.
uint GRRPVoxelFaceSlot(uint axis)
{
    return axis == 2u ? 0u : axis + 1u;
}

#endif
