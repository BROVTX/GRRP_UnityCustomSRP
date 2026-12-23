#ifndef GRRP_SOFTWARE_RASTER_PASS_INCLUDED
#define GRRP_SOFTWARE_RASTER_PASS_INCLUDED

#ifdef GRRP_SW_NATIVE
#define GRRP_REGISTER(r) : register(r)
#define GRRP_SW_REGISTER(r) : register(r)
#else
#define GRRP_SW_REGISTER(r)
#endif

#include "GeometryFetch.hlsl"
#include "ViewData.hlsl"
#include "RasterLists.hlsl"

ByteAddressBuffer _GRRPRasterArgs GRRP_SW_REGISTER(t12);
RWByteAddressBuffer _SoftwareRasterArgsOut GRRP_SW_REGISTER(u2);
RWByteAddressBuffer _GRRPCounters GRRP_SW_REGISTER(u3);
Texture2D<float> _SoftwareSceneDepth GRRP_SW_REGISTER(t13);
#ifdef GRRP_SW_NATIVE
RWByteAddressBuffer _SoftwarePacked : register(u0);

// Reflected in SoftwareConstants. The inverse view projection uses column-major packing.
cbuffer GRRPSoftware : register(b1)
{
    int4 _SoftwareViewport;
    uint _SoftwareRasterPass;
    uint _SoftwareCountOverdraw;
    uint _SoftwareListCapacity;
    uint _VoxelRetestCapacity;
    uint _VoxelOcclusionCulling;
    uint _VoxelBrickRangeCount;
    uint _VoxelDepthBin;
    uint _SoftwareConstantsPadding;
    float4x4 _VoxelBrickInverseViewProjection;
};

uint SoftwarePixelAddress(uint2 pixel)
{
    uint2 local = pixel - (uint2)_SoftwareViewport.xy;
    return (local.y * (uint)_SoftwareViewport.z + local.x) * 8u;
}

uint SoftwareDepthBits(uint2 pixel)
{
    // The high word is the depth. It only increases after the clear, so a stale
    // read can admit extra work but can never reject a nearer fragment.
    return _SoftwarePacked.Load(SoftwarePixelAddress(pixel) + 4u);
}

void StoreSoftwareFragment(uint2 pixel, uint bits, uint visibility)
{
    uint64_t key = (uint64_t(bits) << 32u) | uint64_t(visibility);
    uint64_t previous;
    _SoftwarePacked.InterlockedMax64(SoftwarePixelAddress(pixel), key, previous);
}
#else
RWTexture2D<uint> _SoftwareDepth;
RWTexture2D<uint> _SoftwareVisibility;
uint _SoftwareRasterPass;
uint _SoftwareCountOverdraw;
uint _SoftwareListCapacity;
int4 _SoftwareViewport;

uint SoftwareDepthBits(uint2 pixel)
{
    return _SoftwareDepth[pixel];
}
#endif

bool SoftwareDepthIsBehind(uint bits, uint2 pixel)
{
#ifdef GRRP_SW_NATIVE
    // Equal-depth fragments still participate in the atomic ID tie-break.
    return bits < SoftwareDepthBits(pixel);
#else
    return bits <= SoftwareDepthBits(pixel);
#endif
}

RWTexture2D<uint> _SoftwareOverdraw GRRP_SW_REGISTER(u1);
// uint 0: retest count, uints 1..3: dispatch arguments of the retest kernels.
RWByteAddressBuffer _VoxelRetestArgs GRRP_SW_REGISTER(u4);

#ifdef GRRP_SW_BRICK_QUEUE
// uint 0 is the count; uints 1..3 are the indirect dispatch arguments for visibility.
RWByteAddressBuffer _BrickVisibilityArgs;
ByteAddressBuffer _BrickVisibilityArgsRead;
RWStructuredBuffer<uint2> _BrickVisibilityOut;
StructuredBuffer<uint2> _BrickVisibilityRead;
#endif

void ClearRasterTargets(uint3 id)
{
    if (all(id.xy < (uint2)_SoftwareViewport.zw))
    {
        uint2 pixel = id.xy + _SoftwareViewport.xy;
#ifdef GRRP_SW_NATIVE
        _SoftwarePacked.Store2(SoftwarePixelAddress(pixel), uint2(0u, 0u));
#else
        _SoftwareDepth[pixel] = 0u;
        _SoftwareVisibility[pixel] = 0u;
#endif
    }
    if (_SoftwareRasterPass == 0u && all(id.xy == 0u))
        _VoxelRetestArgs.Store(0, 0u);
}

[numthreads(8, 8, 1)]
void Clear(uint3 id : SV_DispatchThreadID)
{
    ClearRasterTargets(id);
}

#ifdef GRRP_SW_BRICK_QUEUE
[numthreads(8, 8, 1)]
void ClearBricks(uint3 id : SV_DispatchThreadID)
{
    ClearRasterTargets(id);
    if (all(id.xy == 0u))
        _BrickVisibilityArgs.Store(0, 0u);
}

[numthreads(1, 1, 1)]
void PrepareBrickVisibility()
{
    uint count = min(_BrickVisibilityArgs.Load(0), _SoftwareListCapacity);
    uint rows = (count + GRRP_RASTER_GROUPS_PER_ROW - 1u) / GRRP_RASTER_GROUPS_PER_ROW;
    _BrickVisibilityArgs.Store3(4, uint3(min(count, GRRP_RASTER_GROUPS_PER_ROW), rows, 1u));
}
#endif

#ifdef GRRP_SW_IMPOSTOR
#include "ImpostorRaster.hlsl"
#endif

#ifdef GRRP_SW_TRIANGLES
#include "SoftwareTriangles.hlsl"
#endif

[numthreads(GRRP_TRIANGLE_LIST_COUNT, 1, 1)]
void BuildFallback(uint list : SV_DispatchThreadID)
{
    uint2 main = _SoftwareRasterArgsOut.Load2(GRRPRasterArgsOffset(_SoftwareRasterPass, list));
    uint end = _GRRPCounters.Load((C_VISIBLE + list) * 4);
    uint first = main.x + main.y;
    uint count = list * _SoftwareListCapacity + end - first;
    GRRPStoreRasterArgs(_SoftwareRasterArgsOut, GRRPFallbackArgsOffset(_SoftwareRasterPass, list), first, count);
    if (_SoftwareRasterPass == 0u)
        _GRRPCounters.Store((C_PASS1 + list) * 4, end);
}

#ifdef GRRP_SW_VOXELS
#include "VoxelRaster.hlsl"

#define MAX_SPLAT_EXTENT 8

Texture2D<float> _GRRPHiZ GRRP_SW_REGISTER(t14);
// History retests store (visible index and representation bit, element mask).
RWStructuredBuffer<uint2> _VoxelRetest GRRP_SW_REGISTER(u5);
#ifndef GRRP_SW_NATIVE
uint _VoxelRetestCapacity;
uint _VoxelOcclusionCulling;
#else
RWByteAddressBuffer _VoxelOrderArgs : register(u7);
#endif
static const uint kVoxelWorkBrick = 1u << 31;

groupshared uint gsRejected;

struct Splat
{
    float depth;
    float2 position;
    float extent;
    float3 center;
    float3 view;
    float bound;
    float coverage;
    uint seed;
    uint vis;
};

[numthreads(1, 1, 1)]
void PrepareRetest()
{
    uint count = min(_VoxelRetestArgs.Load(0), _VoxelRetestCapacity);
    uint rows = (count + GRRP_RASTER_GROUPS_PER_ROW - 1u) / GRRP_RASTER_GROUPS_PER_ROW;
    uint3 dispatch = uint3(min(count, GRRP_RASTER_GROUPS_PER_ROW), rows, 1u);
#ifdef GRRP_SW_NATIVE
    // Keep the live count UAV separate from the indirect argument resource.
    _VoxelOrderArgs.Store3(36, dispatch);
#else
    _VoxelRetestArgs.Store3(4, dispatch);
#endif
}

uint2 VoxelListRange()
{
    return _GRRPRasterArgs.Load2(GRRPRasterArgsOffset(_SoftwareRasterPass, GRRP_LIST_VOXEL));
}

bool ListEntry(uint3 gid, out uint visibleIndex)
{
    uint linearIndex = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    uint2 range = VoxelListRange();
    visibleIndex = range.x + linearIndex;
    return linearIndex < range.y;
}

bool RetestEntry(uint3 gid, out uint visibleIndex, out uint mask)
{
    uint linearIndex = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    visibleIndex = 0;
    mask = 0;
    if (linearIndex >= min(_VoxelRetestArgs.Load(0), _VoxelRetestCapacity))
        return false;
    uint2 retest = _VoxelRetest[linearIndex];
    visibleIndex = retest.x;
    mask = retest.y;
    return true;
}

#ifdef GRRP_SW_ORDER
static const uint kVoxelOrderThreads = 32u;
static const uint kVoxelOrderNearCount = 0u;
static const uint kVoxelOrderFarCount = 4u;
static const uint kVoxelOrderSplitDepth = 8u;
static const uint kVoxelOrderWorkCount = 12u;
static const uint kVoxelOrderEnabled = 16u;
static const uint kVoxelOrderBinArgs = 0u;
static const uint kVoxelOrderNearArgs = 12u;
static const uint kVoxelOrderFarArgs = 24u;

RWByteAddressBuffer _VoxelOrderState GRRP_SW_REGISTER(u6);
#ifndef GRRP_SW_NATIVE
RWByteAddressBuffer _VoxelOrderArgs;
ByteAddressBuffer _VoxelOrderStateRead;
StructuredBuffer<uint> _VoxelOrderRead;
uint _VoxelDepthBin;
#else
#define _VoxelOrderStateRead _VoxelOrderState
#define _VoxelOrderRead _VoxelOrderOut
#endif
RWStructuredBuffer<uint> _VoxelOrderOut GRRP_SW_REGISTER(u8);

groupshared float gsOrderSampleDepth[kVoxelOrderThreads];
groupshared uint gsOrderCounts[2];
groupshared uint gsOrderBase[2];

uint2 VoxelOrderWork(uint index, uint2 range)
{
    if (index < range.y)
        return uint2(range.x + index, 0xFFFFFFFFu);
    return _VoxelRetest[index - range.y];
}

float VoxelOrderDepth(uint visibleIndex)
{
    uint2 entry = _GRRPVisible[visibleIndex & ~kVoxelWorkBrick];
    GRRPInstance instance = _GRRPInstances[GRRPEntryInstance(entry)];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    float3 center = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1,
        instance.objectToWorld2, cluster.center, _RasterOrigin.xyz);
    // The camera view matrix's third row points back toward the eye, including orthographic views.
    return dot(center - (_ViewPosition.xyz - _RasterOrigin.xyz), -_OrthographicDirection.xyz);
}

void StoreVoxelOrderDispatch(uint offset, uint groups)
{
    _VoxelOrderArgs.Store3(offset, uint3(min(groups, GRRP_RASTER_GROUPS_PER_ROW),
        (groups + GRRP_RASTER_GROUPS_PER_ROW - 1u) / GRRP_RASTER_GROUPS_PER_ROW, 1u));
}

[numthreads(kVoxelOrderThreads, 1, 1)]
void PrepareVoxelOrder(uint lane : SV_GroupIndex)
{
    uint2 range = VoxelListRange();
    uint retests = _SoftwareRasterPass == 0u ? 0u : min(_VoxelRetestArgs.Load(0), _VoxelRetestCapacity);
    uint count = range.y + retests;
    // Tiny lists use the original ordering. An oversized list also falls back without dropping work.
    bool bin = count >= kVoxelOrderThreads && count <= _SoftwareListCapacity;
    float sampleDepth = 0.0;
    if (bin)
    {
        // Use stratified samples of both lists to split the visible depth range.
        uint sampleIndex = (lane * count + count / 2u) / kVoxelOrderThreads;
        sampleDepth = log2(max(_LodParams.y, VoxelOrderDepth(VoxelOrderWork(sampleIndex, range).x)));
    }
    gsOrderSampleDepth[lane] = sampleDepth;
    GroupMemoryBarrierWithGroupSync();
    [unroll]
    for (uint stride = kVoxelOrderThreads / 2u; stride > 0u; stride >>= 1u)
    {
        if (lane < stride)
            gsOrderSampleDepth[lane] += gsOrderSampleDepth[lane + stride];
        GroupMemoryBarrierWithGroupSync();
    }
    if (lane == 0u)
    {
        float split = 0.0;
        if (bin)
            split = exp2(gsOrderSampleDepth[0] / kVoxelOrderThreads);
        _VoxelOrderState.Store(kVoxelOrderNearCount, 0u);
        _VoxelOrderState.Store(kVoxelOrderFarCount, 0u);
        _VoxelOrderState.Store(kVoxelOrderSplitDepth, asuint(split));
        _VoxelOrderState.Store(kVoxelOrderWorkCount, count);
        _VoxelOrderState.Store(kVoxelOrderEnabled, bin ? 1u : 0u);
        StoreVoxelOrderDispatch(kVoxelOrderBinArgs, bin ? (count + kVoxelOrderThreads - 1u) / kVoxelOrderThreads : 0u);
    }
}

[numthreads(kVoxelOrderThreads, 1, 1)]
void BinVoxelDepth(uint3 gid : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane < 2u)
        gsOrderCounts[lane] = 0u;
    GroupMemoryBarrierWithGroupSync();

    uint index = (gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW) * kVoxelOrderThreads + lane;
    bool valid = index < _VoxelOrderState.Load(kVoxelOrderWorkCount);
    uint bin = 0u;
    uint rank = 0u;
    if (valid)
    {
        float split = asfloat(_VoxelOrderState.Load(kVoxelOrderSplitDepth));
        float depth = VoxelOrderDepth(VoxelOrderWork(index, VoxelListRange()).x);
        bin = depth <= split ? 0u : 1u;
        InterlockedAdd(gsOrderCounts[bin], 1u, rank);
    }
    GroupMemoryBarrierWithGroupSync();

    if (lane < 2u)
    {
        uint groupCount = gsOrderCounts[lane];
        if (groupCount != 0u)
        {
            uint offset = lane == 0u ? kVoxelOrderNearCount : kVoxelOrderFarCount;
            uint start;
            _VoxelOrderState.InterlockedAdd(offset, groupCount, start);
            gsOrderBase[lane] = start;
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (valid)
    {
        uint slot = gsOrderBase[bin] + rank;
        // Both bins share one buffer and together contain at most its capacity.
        _VoxelOrderOut[bin == 0u ? slot : _SoftwareListCapacity - 1u - slot] = index;
    }
}

[numthreads(1, 1, 1)]
void FinishVoxelOrder()
{
    bool bin = _VoxelOrderStateRead.Load(kVoxelOrderEnabled) != 0u;
    uint nearCount = _VoxelOrderStateRead.Load(bin ? kVoxelOrderNearCount : kVoxelOrderWorkCount);
    uint farCount = bin ? _VoxelOrderStateRead.Load(kVoxelOrderFarCount) : 0u;
    StoreVoxelOrderDispatch(kVoxelOrderNearArgs, nearCount);
    StoreVoxelOrderDispatch(kVoxelOrderFarArgs, farCount);
}
#endif

bool LoadSplat(uint visibleIndex, uint voxelIndex, out Splat s)
{
    s = (Splat)0;
    uint2 entry = _GRRPVisible[visibleIndex];
    GRRPInstance instance = _GRRPInstances[GRRPEntryInstance(entry)];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    if (voxelIndex >= min(GRRPClusterVertexCount(cluster.counts), GRRP_MAX_VOXELS_PER_CLUSTER))
        return false;
    GRRPVoxel voxel = GRRPLoadVoxel(GRRPClusterAddress(cluster, _GRRPMeshes[instance.meshIndex]), voxelIndex);

    float3 center = GRRPTransformPointRelative(instance.objectToWorld0, instance.objectToWorld1, instance.objectToWorld2, voxel.center, _RasterOrigin.xyz);
    bool ortho = _ViewPosition.w > 0.5;
    float3 toView = ortho ? _OrthographicDirection.xyz : (_ViewPosition.xyz - _RasterOrigin.xyz) - center;
    float3 view = normalize(toView);

    // The face most aligned with the view identifies the voxel in the visibility buffer, as in
    // the hardware path. The cube extent along the view gives the front depth.
    float scale = 0.0, best = -1.0;
    uint axis = 0;
    [unroll]
    for (uint a = 0; a < 3; a++)
    {
        float3 worldAxis = float3(instance.objectToWorld0[a], instance.objectToWorld1[a], instance.objectToWorld2[a]);
        float length = sqrt(dot(worldAxis, worldAxis));
        scale = max(scale, length);
        float alignment = abs(dot(worldAxis, view)) / max(length, 1e-6);
        if (alignment > best)
        {
            best = alignment;
            axis = a;
        }
    }
    float radius = voxel.halfSize * scale;

    float4 clip = mul(_ViewProj, float4(center, 1.0));
    float4 front = mul(_ViewProj, float4(center + view * radius, 1.0));
    if (clip.w <= 0.0 || front.w <= 0.0)
        return false;
    if ((_ViewFlags & GRRP_VIEW_SHADOW) == 0u)
        clip.xy += _VoxelJitter.xy * clip.w;
    float2 ndc = clip.xy / clip.w;
    s.depth = front.z / front.w;
    s.position = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * _ViewportSize.xy;
    s.extent = radius * sqrt(dot(_ViewProj[1].xyz, _ViewProj[1].xyz)) / clip.w * _ViewportSize.y * 0.5;
    s.center = center;
    s.view = view;
    // Bounding cube of the voxel in any orientation.
    s.bound = radius * 1.7321;
    s.coverage = voxel.coverage;
    s.seed = GRRPVoxelSeed(GRRPEntryInstance(entry), entry.y, voxelIndex);
    s.vis = GRRPPackVisibility(visibleIndex, (voxelIndex << 2) | GRRPVoxelFaceSlot(axis));
    return true;
}

bool Occluded(Splat s, bool previousFrame)
{
    if (_VoxelOcclusionCulling == 0u || (_ViewFlags & GRRP_VIEW_HIZ) == 0u || _HiZParams.x <= 0.0)
        return false;
    // Voxels are tested against the exact HiZ mip 0 only: mip 1 and up fill foliage coverage
    // holes with nearby depths, which would cull visible voxels of farther trees. Voxels wider
    // than two texels are left to the splat depth test.
    float4x4 viewProj = previousFrame ? _PrevViewProj : _ViewProj;
    float3 center = previousFrame ? GRRPPositionRelative(s.center, _RasterOrigin.xyz, _PrevRasterOrigin.xyz) : s.center;
    float4 clip = mul(viewProj, float4(center, 1.0));
    float4 front = mul(viewProj, float4(center + s.view * s.bound, 1.0));
    if (front.w <= 1e-4)
        return false;
    float2 size = _HiZParams.xy;
    float2 ndc = clip.xy / clip.w;
    float2 position = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * size;
    float extent = s.bound * sqrt(dot(viewProj[1].xyz, viewProj[1].xyz)) / front.w * size.y * 0.5;
    int2 lo = (int2)floor(position - extent);
    int2 hi = (int2)floor(position + extent);
    if (any(hi - lo > 1) || any(hi < 0) || any(lo >= (int2)size))
        return false;
    int2 limit = (int2)size - 1;
    lo = clamp(lo, 0, limit);
    hi = clamp(hi, 0, limit);
    float farthest = min(min(_GRRPHiZ.Load(int3(lo, 0)), _GRRPHiZ.Load(int3(hi.x, lo.y, 0))),
        min(_GRRPHiZ.Load(int3(lo.x, hi.y, 0)), _GRRPHiZ.Load(int3(hi, 0))));
    return front.z / front.w < farthest;
}

// The native raster pipelines and the merge use reversed Z (GREATER_EQUAL), so closer voxels
// have larger depth and the raw float bits order the same way for InterlockedMax.
void Write(Splat s, bool previousFrame)
{
    int2 size = (int2)_ViewportSize.xy;
    int2 lo = (int2)floor(s.position - s.extent);
    int2 hi = (int2)floor(s.position + s.extent);
    hi = min(hi, lo + MAX_SPLAT_EXTENT - 1);
    lo = max(lo, 0);
    hi = min(hi, size - 1);
    uint bits = asuint(s.depth);
#ifndef GRRP_SW_DEPTH
    bool occlusionTested = false;
#endif
    for (int y = lo.y; y <= hi.y; y++)
        for (int x = lo.x; x <= hi.x; x++)
        {
            uint2 pixel = uint2(x, y);
            uint2 target = pixel + (uint2)_SoftwareViewport.xy;
#ifdef GRRP_SW_DEPTH
            // The per-pixel maximum only grows within this depth phase. A stale read
            // can miss a rejection, but the final atomic still resolves concurrent writers.
            // Keep the overdraw view counting all covered candidates ahead of scene depth.
            if (_SoftwareCountOverdraw == 0u && SoftwareDepthIsBehind(bits, target))
                continue;
#else
            // Depth has already been resolved for all software lists.
            if (SoftwareDepthBits(target) != bits)
                continue;
#endif
            if (s.depth <= _SoftwareSceneDepth[target] || !GRRPVoxelCovers(float2(pixel) + 0.5, s.coverage, s.seed, _RasterParams))
                continue;
#ifdef GRRP_SW_DEPTH
#ifdef GRRP_SW_NATIVE
            StoreSoftwareFragment(target, bits, s.vis);
#else
            InterlockedMax(_SoftwareDepth[target], bits);
#endif
            if (_SoftwareCountOverdraw != 0u)
                InterlockedAdd(_SoftwareOverdraw[target], 1u);
#else
            // Test HiZ once, when this splat first matches a covered, visible pixel.
            // Keep the test for equal-depth ties with other splats or raster lists.
            if (!occlusionTested)
            {
                if (Occluded(s, previousFrame))
                    return;
                occlusionTested = true;
            }
            InterlockedMax(_SoftwareVisibility[target], s.vis);
#endif
        }
}

#ifdef GRRP_SW_BRICKS
#include "VoxelBrickRaster.hlsl"
#endif

void ClearRejectedSplats(uint voxel)
{
    if (voxel == 0u)
        gsRejected = 0u;
}

void RasterDepthSplat(bool valid, uint visibleIndex, uint voxel)
{
    if (!valid)
        return;
    Splat s;
    if (!LoadSplat(visibleIndex, voxel, s))
        return;
    if (_SoftwareRasterPass == 0u && Occluded(s, true))
        InterlockedOr(gsRejected, 1u << voxel);
    else if (_SoftwareRasterPass == 0u || !Occluded(s, false))
        Write(s, false);
}

void QueueRejectedSplats(bool valid, uint visibleIndex, uint voxel)
{
    if (valid && voxel == 0u && gsRejected != 0u)
    {
        uint slot;
        _VoxelRetestArgs.InterlockedAdd(0, 1u, slot);
        if (slot < _VoxelRetestCapacity)
            _VoxelRetest[slot] = uint2(visibleIndex, gsRejected);
    }
}

// Call only on a path taken by the whole thread group, including padded dispatch groups.
void RasterSplatDepth(bool valid, uint visibleIndex, uint voxel)
{
    ClearRejectedSplats(voxel);
    GroupMemoryBarrierWithGroupSync();
    RasterDepthSplat(valid, visibleIndex, voxel);
    GroupMemoryBarrierWithGroupSync();
    QueueRejectedSplats(valid, visibleIndex, voxel);
}

[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void SplatDepth(uint3 gid : SV_GroupID, uint voxel : SV_GroupThreadID)
{
    uint visibleIndex;
    bool valid = ListEntry(gid, visibleIndex);
    RasterSplatDepth(valid, visibleIndex, voxel);
}

#if defined(GRRP_SW_BRICKS) && defined(GRRP_SW_DEPTH)
#ifndef GRRP_SW_NATIVE
void QueueBrickVisibility(uint taggedIndex, uint mask)
{
    uint slot;
    _BrickVisibilityArgs.InterlockedAdd(0, 1u, slot);
    // Pass 0 and pass 1 have disjoint visible indices. In pass 1, retested bricks
    // come from pass 0, so the visibility queue cannot exceed the original list capacity.
    if (slot < _SoftwareListCapacity)
        _BrickVisibilityOut[slot] = uint2(taggedIndex, mask);
}

#endif

// Predicates select work between the barriers, including for padded indirect groups.
void RasterBrickDepth(bool valid, bool regular, uint2 work, uint lane)
{
    uint visibleIndex = work.x & ~kVoxelWorkBrick;
    bool brickRetest = valid && (work.x & kVoxelWorkBrick) != 0u;
    uint2 range;
    VoxelBrickContext context;
    bool useBricks = PrepareVoxelBricks(regular || brickRetest, visibleIndex, lane, work.y, range, context);
    ClearRejectedSplats(lane);
#ifndef GRRP_SW_NATIVE
    if (lane == 0u)
        gsBrickDepthCandidates = 0u;
#endif
    GroupMemoryBarrierWithGroupSync();

    uint deferred = 0u;
    if (useBricks)
        deferred = BuildVoxelBrickPixelEnds(range.y, lane);
    else if (regular)
        RasterDepthSplat(true, visibleIndex, lane);
    else if (valid && !brickRetest)
    {
        Splat s;
        if ((work.y & (1u << lane)) != 0u && LoadSplat(visibleIndex, lane, s) && !Occluded(s, false))
            Write(s, false);
    }
    GroupMemoryBarrierWithGroupSync();

    if (useBricks)
        RasterPreparedVoxelBricks(range, context, lane);
    else if (regular)
        QueueRejectedSplats(true, visibleIndex, lane);
#ifndef GRRP_SW_NATIVE
    GroupMemoryBarrierWithGroupSync();
#endif

    if (lane == 0u)
    {
        if (useBricks)
        {
            uint taggedIndex = visibleIndex | kVoxelWorkBrick;
#ifndef GRRP_SW_NATIVE
            if (gsBrickDepthCandidates != 0u)
                QueueBrickVisibility(taggedIndex, gsBrickDepthCandidates);
#endif
            if (deferred != 0u)
            {
                uint slot;
                _VoxelRetestArgs.InterlockedAdd(0, 1u, slot);
                if (slot < _VoxelRetestCapacity)
                    _VoxelRetest[slot] = uint2(taggedIndex, deferred);
            }
        }
#ifndef GRRP_SW_NATIVE
        else if (regular)
            QueueBrickVisibility(visibleIndex, 0xFFFFFFFFu);
        else if (valid && !brickRetest)
            QueueBrickVisibility(visibleIndex, work.y);
#endif
    }
}

[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void BrickDepth(uint3 gid : SV_GroupID, uint lane : SV_GroupThreadID)
{
    uint visibleIndex;
    bool valid = ListEntry(gid, visibleIndex);
    RasterBrickDepth(valid, valid, uint2(visibleIndex, 0xFFFFFFFFu), lane);
}

[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void BrickRetestDepth(uint3 gid : SV_GroupID, uint lane : SV_GroupThreadID)
{
    uint taggedIndex, mask;
    bool valid = RetestEntry(gid, taggedIndex, mask);
    RasterBrickDepth(valid, false, uint2(taggedIndex, mask), lane);
}
#endif

#ifdef GRRP_SW_ORDER
void RasterOrderedVoxelDepth(uint3 gid, uint voxel)
{
    bool bin = _VoxelOrderStateRead.Load(kVoxelOrderEnabled) != 0u;
    bool farBin = _VoxelDepthBin != 0u;
    uint counter = farBin ? kVoxelOrderFarCount : (bin ? kVoxelOrderNearCount : kVoxelOrderWorkCount);
    uint index = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    bool valid = index < _VoxelOrderStateRead.Load(counter);
    uint2 work = 0u;
    bool regular = false;
    if (valid)
    {
        if (bin)
            index = _VoxelOrderRead[farBin ? _SoftwareListCapacity - 1u - index : index];
        uint2 range = VoxelListRange();
        work = VoxelOrderWork(index, range);
        regular = index < range.y;
    }
#ifdef GRRP_SW_BRICKS
    RasterBrickDepth(valid, regular, work, voxel);
#else
    RasterSplatDepth(regular, work.x, voxel);
    if (valid && !regular)
    {
        Splat s;
        if ((work.y & (1u << voxel)) != 0u && LoadSplat(work.x, voxel, s) && !Occluded(s, false))
            Write(s, false);
    }
#endif
}

[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void OrderedSplatDepth(uint3 gid : SV_GroupID, uint lane : SV_GroupThreadID)
{
    RasterOrderedVoxelDepth(gid, lane);
}

#ifdef GRRP_SW_BRICKS
[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void OrderedBrickDepth(uint3 gid : SV_GroupID, uint lane : SV_GroupThreadID)
{
    RasterOrderedVoxelDepth(gid, lane);
}
#endif
#endif

#ifndef GRRP_SW_NATIVE
[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void SplatVisibility(uint3 gid : SV_GroupID, uint voxel : SV_GroupThreadID)
{
    uint visibleIndex;
    Splat s;
    if (ListEntry(gid, visibleIndex) && LoadSplat(visibleIndex, voxel, s))
        Write(s, _SoftwareRasterPass == 0u);
}

#ifdef GRRP_SW_BRICKS
[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void BrickVisibility(uint3 gid : SV_GroupID, uint lane : SV_GroupThreadID)
{
    uint index = gid.x + gid.y * GRRP_RASTER_GROUPS_PER_ROW;
    bool valid = index < min(_BrickVisibilityArgsRead.Load(0), _SoftwareListCapacity);
    uint2 work = 0u;
    if (valid)
        work = _BrickVisibilityRead[index];
    uint visibleIndex = work.x & ~kVoxelWorkBrick;
    uint2 range;
    VoxelBrickContext context;
    bool useBricks = PrepareVoxelBricks(valid && (work.x & kVoxelWorkBrick) != 0u,
        visibleIndex, lane, work.y, range, context);
    GroupMemoryBarrierWithGroupSync();
    if (useBricks)
        BuildVoxelBrickPixelEnds(range.y, lane);
    GroupMemoryBarrierWithGroupSync();

    if (useBricks)
        RasterPreparedVoxelBricks(range, context, lane);
    else if (valid && (work.y & (1u << lane)) != 0u)
    {
        Splat s;
        if (LoadSplat(visibleIndex, lane, s))
            Write(s, _SoftwareRasterPass == 0u);
    }
}
#endif

#endif

[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void RetestDepth(uint3 gid : SV_GroupID, uint voxel : SV_GroupThreadID)
{
    uint visibleIndex, mask;
    Splat s;
    if (RetestEntry(gid, visibleIndex, mask) && (mask & (1u << voxel)) != 0u && LoadSplat(visibleIndex, voxel, s) && !Occluded(s, false))
        Write(s, false);
}

#ifndef GRRP_SW_NATIVE
[numthreads(GRRP_MAX_VOXELS_PER_CLUSTER, 1, 1)]
void RetestVisibility(uint3 gid : SV_GroupID, uint voxel : SV_GroupThreadID)
{
    uint visibleIndex, mask;
    Splat s;
    if (RetestEntry(gid, visibleIndex, mask) && (mask & (1u << voxel)) != 0u && LoadSplat(visibleIndex, voxel, s))
        Write(s, false);
}
#endif
#endif

#endif
