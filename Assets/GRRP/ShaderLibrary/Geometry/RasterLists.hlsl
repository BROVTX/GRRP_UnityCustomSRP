#ifndef GRRP_RASTER_LISTS_INCLUDED
#define GRRP_RASTER_LISTS_INCLUDED

#include "GeometryData.hlsl"

#define C_VISIBLE 8u
#define C_PASS1 (C_VISIBLE + GRRP_LIST_COUNT)
#define C_TRIANGLES (C_PASS1 + GRRP_LIST_COUNT)
#define GRRP_RASTER_GROUPS_PER_ROW 32768u
#define GRRP_TRIANGLE_LIST_COUNT 2u
#define GRRP_RASTER_ARGS_STRIDE 20u

uint GRRPRasterArgsOffset(uint rasterPass, uint list)
{
    return (rasterPass * GRRP_LIST_COUNT + list) * GRRP_RASTER_ARGS_STRIDE;
}

uint GRRPFallbackArgsOffset(uint rasterPass, uint list)
{
    return (2u * GRRP_LIST_COUNT + rasterPass * GRRP_TRIANGLE_LIST_COUNT + list) * GRRP_RASTER_ARGS_STRIDE;
}

void GRRPStoreRasterArgs(RWByteAddressBuffer args, uint address, uint first, uint count)
{
    args.Store2(address, uint2(first, count));
    args.Store3(address + 8, uint3(min(count, GRRP_RASTER_GROUPS_PER_ROW),
        (count + GRRP_RASTER_GROUPS_PER_ROW - 1) / GRRP_RASTER_GROUPS_PER_ROW, 1));
}

#endif
