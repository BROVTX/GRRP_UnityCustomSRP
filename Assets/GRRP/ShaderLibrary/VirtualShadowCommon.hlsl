#ifndef GRRP_VIRTUAL_SHADOW_COMMON_INCLUDED
#define GRRP_VIRTUAL_SHADOW_COMMON_INCLUDED

#define GRRP_VSM_MAX_LEVELS 16
#define GRRP_VSM_PAGE_SIZE 128u
#define GRRP_VSM_PAGE_SHIFT 7u
#define GRRP_VSM_PAGES_PER_AXIS 128u
#define GRRP_VSM_LEVEL_PAGES 16384u
#define GRRP_VSM_VIRTUAL_SIZE 16384.0
#define GRRP_VSM_MASK_STRIDE 21848u
// The VSM raster status uses the last view counter and a bitset appended to it.
#define GRRP_VSM_RASTER_OVERFLOW 31u
#define GRRP_VSM_RASTER_PAGE_WORDS (GRRP_VSM_LEVEL_PAGES / 32u)
#define GRRP_VSM_RASTER_PAGE_OFFSET 32u

#define GRRP_VSM_VALID 0x40000000u
#define GRRP_VSM_DIRTY 0x20000000u
#define GRRP_VSM_REQUESTED 0x10000000u
#define GRRP_VSM_PHYSICAL_MASK 0xFFFFu
#define GRRP_VSM_LEVEL_SHIFT 24u
#define GRRP_VSM_INDEX_MASK 0x00FFFFFFu

struct GRRPVsmView
{
    float4x4 viewProj;
    float4 planes[6];
    float4 lodParams;
    float4 cull;
    int4 page;
};

uint GRRPVsmEntryIndex(uint level, int2 absolutePage)
{
    return level * GRRP_VSM_LEVEL_PAGES + (((uint)absolutePage.y & (GRRP_VSM_PAGES_PER_AXIS - 1u)) << GRRP_VSM_PAGE_SHIFT) + ((uint)absolutePage.x & (GRRP_VSM_PAGES_PER_AXIS - 1u));
}

float2 GRRPVsmTexelFromClip(float4 clip)
{
    return (clip.xy * float2(0.5, -0.5) + 0.5) * GRRP_VSM_VIRTUAL_SIZE;
}

bool GRRPVsmReceiverInside(float4 clip, float margin, out float2 texel)
{
    texel = GRRPVsmTexelFromClip(clip);
    return clip.z >= 0.0 && clip.z <= 1.0 && all(texel >= margin) && all(texel < GRRP_VSM_VIRTUAL_SIZE - margin);
}

bool GRRPVsmLocalPage(int2 page)
{
    return all(page >= 0) && all(page < (int)GRRP_VSM_PAGES_PER_AXIS);
}

uint GRRPVsmMaskOffset(uint mip)
{
    uint offset = 0;
    for (uint m = 0; m < mip; m++)
    {
        uint size = GRRP_VSM_PAGES_PER_AXIS >> m;
        offset += size * size;
    }
    return offset;
}

bool GRRPVsmPageRect(float4x4 viewProj, float texelsPerUnit, float3 center, float radius, out uint2 p0, out uint2 p1)
{
    float2 texel = GRRPVsmTexelFromClip(mul(viewProj, float4(center, 1.0)));
    float extent = radius * texelsPerUnit;
    float2 lo = floor((texel - extent) / GRRP_VSM_PAGE_SIZE);
    float2 hi = floor((texel + extent) / GRRP_VSM_PAGE_SIZE);
    p0 = (uint2)clamp(lo, 0.0, GRRP_VSM_PAGES_PER_AXIS - 1.0);
    p1 = (uint2)clamp(hi, 0.0, GRRP_VSM_PAGES_PER_AXIS - 1.0);
    return all(hi >= 0.0) && all(lo <= GRRP_VSM_PAGES_PER_AXIS - 1.0);
}

bool GRRPVsmPageMaskCull(StructuredBuffer<uint> mask, float4x4 viewProj, uint level, float texelsPerUnit, float3 center, float radius)
{
    uint2 p0, p1;
    if (!GRRPVsmPageRect(viewProj, texelsPerUnit, center, radius, p0, p1))
        return true;
    uint mip = 0;
    while (mip < 7 && any((p1 >> mip) - (p0 >> mip) > 1u))
        mip++;
    uint size = GRRP_VSM_PAGES_PER_AXIS >> mip;
    uint base = level * GRRP_VSM_MASK_STRIDE + GRRPVsmMaskOffset(mip);
    uint2 q0 = p0 >> mip;
    uint2 q1 = p1 >> mip;
    uint dirty = mask[base + q0.y * size + q0.x] | mask[base + q0.y * size + q1.x] | mask[base + q1.y * size + q0.x] | mask[base + q1.y * size + q1.x];
    return dirty == 0;
}

#define GRRP_VSM_PAGE_STACK 32

void GRRPVsmEmitDirtyPages(StructuredBuffer<uint> mask, uint level, uint2 p0, uint2 p1,
    RWByteAddressBuffer counters, uint counterIndex, RWStructuredBuffer<uint2> visible, RWStructuredBuffer<uint> visiblePages,
    uint listBase, uint listCapacity, uint2 entry)
{
    uint stack[GRRP_VSM_PAGE_STACK];
    uint count = 0;
    uint top = 0;
    while (top < 7 && any((p1 >> top) - (p0 >> top) > 1u))
        top++;
    uint2 q0 = p0 >> top;
    uint2 q1 = p1 >> top;
    for (uint qy = q0.y; qy <= q1.y; qy++)
        for (uint qx = q0.x; qx <= q1.x; qx++)
            stack[count++] = top | (qx << 3) | (qy << 10);

    uint base = level * GRRP_VSM_MASK_STRIDE;
    [loop]
    while (count > 0)
    {
        uint item = stack[--count];
        uint mip = item & 7u;
        uint2 cell = uint2((item >> 3) & 127u, item >> 10);
        uint size = GRRP_VSM_PAGES_PER_AXIS >> mip;
        if (mask[base + GRRPVsmMaskOffset(mip) + cell.y * size + cell.x] == 0)
            continue;
        if (mip == 0)
        {
            uint index;
            counters.InterlockedAdd(counterIndex * 4, 1, index);
            if (index >= listCapacity)
            {
                uint page = cell.y * GRRP_VSM_PAGES_PER_AXIS + cell.x;
                uint word = GRRP_VSM_RASTER_PAGE_OFFSET + level * GRRP_VSM_RASTER_PAGE_WORDS + (page >> 5);
                uint previous;
                counters.InterlockedOr(word * 4, 1u << (page & 31u), previous);
                continue;
            }
            visible[listBase + index] = entry;
            visiblePages[listBase + index] = cell.x | (cell.y << 8);
            continue;
        }
        uint2 c0 = max(cell * 2u, p0 >> (mip - 1u));
        uint2 c1 = min(cell * 2u + 1u, p1 >> (mip - 1u));
        for (uint y = c0.y; y <= c1.y; y++)
            for (uint x = c0.x; x <= c1.x; x++)
                if (count < GRRP_VSM_PAGE_STACK)
                    stack[count++] = (mip - 1u) | (x << 3) | (y << 10);
    }
}

float4 GRRPVsmPageClipDistances(float4 clip, uint pageCode)
{
    float2 page = float2(pageCode & 0xFFu, pageCode >> 8) * GRRP_VSM_PAGE_SIZE;
    float x = (0.5 * clip.x + 0.5 * clip.w) * GRRP_VSM_VIRTUAL_SIZE;
    float y = (-0.5 * clip.y + 0.5 * clip.w) * GRRP_VSM_VIRTUAL_SIZE;
    return float4(x - page.x * clip.w, (page.x + GRRP_VSM_PAGE_SIZE) * clip.w - x, y - page.y * clip.w, (page.y + GRRP_VSM_PAGE_SIZE) * clip.w - y);
}

int GRRPVsmSelectLevel(float distance, float4 select)
{
    float footprint = max(distance * select.x + select.y, 1e-6);
    return clamp((int)floor(log2(footprint) + select.z), 0, (int)select.w - 1);
}

#endif
