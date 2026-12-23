#ifndef GRRP_VOXEL_BRICK_RASTER_INCLUDED
#define GRRP_VOXEL_BRICK_RASTER_INCLUDED

// Matches the derived records in VoxelBrickCache. Cell attributes are in the original page,
// addressed by the rank of a set bit in the Morton-ordered occupancy mask.
static const uint kBrickEdge = 4u;
static const uint kBrickMaxRaySteps = 3u * kBrickEdge;
static const uint kBrickCoordinateBits = 8u;
static const uint kBrickCoordinateMask = (1u << kBrickCoordinateBits) - 1u;
static const float kBrickRayLimit = 3.402823e38;
static const float kBrickTransformEpsilon = 1e-6;
// Bounds and hit depths use different sequences of float32 transforms.
static const float kBrickDepthRoundingGuard = 16.0 * 1.192092896e-7;

StructuredBuffer<uint2> _VoxelBrickRanges GRRP_SW_REGISTER(t15);
StructuredBuffer<uint4> _VoxelBricks GRRP_SW_REGISTER(t16);
#ifndef GRRP_SW_NATIVE
uint _VoxelBrickRangeCount;
float4x4 _VoxelBrickInverseViewProjection;
#endif

struct VoxelBrickContext
{
    float3x3 worldFromObject;
    float3x3 objectFromWorld;
    float3 translation;
    float4 pageHeader;
    uint instanceIndex;
    uint clusterIndex;
    uint visibleIndex;
    uint pageAddress;
};

bool BuildVoxelBrickContext(uint visibleIndex, out uint2 range, out VoxelBrickContext context)
{
    context = (VoxelBrickContext)0;
    range = 0u;
    uint2 entry = _GRRPVisible[visibleIndex];
    if (entry.y >= _VoxelBrickRangeCount)
        return false;

    range = _VoxelBrickRanges[entry.y];
    GRRPCluster cluster = _GRRPClusters[entry.y];
    // With one voxel per block there is no overlap within a block to remove.
    if (range.y == 0u || range.y >= GRRPClusterVertexCount(cluster.counts))
        return false;

    uint instanceIndex = GRRPEntryInstance(entry);
    GRRPInstance instance = _GRRPInstances[instanceIndex];
    float3 r0 = instance.objectToWorld0.xyz;
    float3 r1 = instance.objectToWorld1.xyz;
    float3 r2 = instance.objectToWorld2.xyz;
    float3 c0 = cross(r1, r2);
    float det = dot(r0, c0);
    float scale = length(r0) * length(r1) * length(r2);
    if (!isfinite(det) || abs(det) <= kBrickTransformEpsilon * scale)
        return false;

    context.worldFromObject = float3x3(r0, r1, r2);
    context.objectFromWorld = transpose(float3x3(c0, cross(r2, r0), cross(r0, r1))) / det;
    context.translation = float3(instance.objectToWorld0.w, instance.objectToWorld1.w, instance.objectToWorld2.w) -
        _RasterOrigin.xyz;

    // The viewport bound is obtained by projecting box corners. Keep the clipped splat
    // path for clusters crossing the near plane, where that bound could be unbounded.
    float3 center = mul(context.worldFromObject, cluster.center) + context.translation;
    float4 clip = mul(_ViewProj, float4(center, 1.0));
    float radiusNear = cluster.radius * length(mul((_ViewProj[3] - _ViewProj[2]).xyz, context.worldFromObject));
    float radiusW = cluster.radius * length(mul(_ViewProj[3].xyz, context.worldFromObject));
    if (clip.w - clip.z <= radiusNear || clip.w <= radiusW)
        return false;

    GRRPMeshData mesh = _GRRPMeshes[instance.meshIndex];
    context.pageAddress = GRRPClusterAddress(cluster, mesh);
    context.pageHeader = asfloat(_GRRPPagePool.Load4(context.pageAddress));
    context.instanceIndex = instanceIndex;
    context.clusterIndex = entry.y;
    context.visibleIndex = visibleIndex;
    if (!isfinite(context.pageHeader.w) || context.pageHeader.w <= 0.0)
        return false;

    // Large projected blocks cost more ray work than the bounded splat path. Estimate the
    // footprint at the cluster's closest possible clip w so this test also adapts to resolution.
    float2 ndc = clip.xy / clip.w;
    float2 gradient = float2(
        length(mul(_ViewProj[0].xyz - ndc.x * _ViewProj[3].xyz, context.worldFromObject)),
        length(mul(_ViewProj[1].xyz - ndc.y * _ViewProj[3].xyz, context.worldFromObject)));
    float2 footprint = gradient * (context.pageHeader.w * kBrickEdge) * _ViewportSize.xy * 0.5 /
        (clip.w - radiusW);
    return all(footprint <= MAX_SPLAT_EXTENT);
}

uint VoxelBrickMorton(uint3 p)
{
    return (p.x & 1u) | ((p.y & 1u) << 1u) | ((p.z & 1u) << 2u) |
        ((p.x & 2u) << 2u) | ((p.y & 2u) << 3u) | ((p.z & 2u) << 4u);
}

bool IntersectVoxelBrick(float3 origin, float3 direction, int3 lower, int3 upper, out float entry, out float exit)
{
    entry = 0.0;
    exit = kBrickRayLimit;
    [unroll]
    for (uint axis = 0u; axis < 3u; axis++)
    {
        if (direction[axis] == 0.0)
        {
            if (origin[axis] < lower[axis] || origin[axis] >= upper[axis])
                return false;
        }
        else
        {
            float a = (lower[axis] - origin[axis]) / direction[axis];
            float b = (upper[axis] - origin[axis]) / direction[axis];
            entry = max(entry, min(a, b));
            exit = min(exit, max(a, b));
        }
    }
    return entry < exit;
}

precise float VoxelBrickRayDepth(float4 clipOrigin, float4 clipDirection, float t)
{
    precise float z = clipOrigin.z + t * clipDirection.z;
    precise float w = clipOrigin.w + t * clipDirection.w;
    return z / w;
}

uint VoxelBrickFaceAxis(uint3 crossed, float3 direction)
{
    if (any(crossed != 0u))
        return crossed.x != 0u ? 0u : (crossed.y != 0u ? 1u : 2u);
    float3 a = abs(direction);
    return a.x >= a.y && a.x >= a.z ? 0u : (a.y >= a.z ? 1u : 2u);
}

bool TestVoxelBrickDepth(uint2 target, float2 depthRange, out float depthCutoff, out uint winningBits)
{
    depthCutoff = _SoftwareSceneDepth[target];
    winningBits = 0u;
#ifdef GRRP_SW_DEPTH
    // Keep the raw candidate count in the Overdraw view.
    if (_SoftwareCountOverdraw == 0u)
    {
        // A tie with software depth may still win the visibility ID reduction.
        uint depthBits = SoftwareDepthBits(target);
        depthCutoff = max(depthCutoff, asfloat(max(depthBits, 1u) - 1u));
    }
    return depthRange.y > depthCutoff;
#else
    winningBits = SoftwareDepthBits(target);
    float winningDepth = asfloat(winningBits);
    if (winningDepth <= depthCutoff || winningDepth < depthRange.x || winningDepth > depthRange.y)
        return false;
    // A farther hit cannot match the depth selected by the depth pass. Keep the guard
    // conservative and use the original exact comparison before emitting visibility.
    depthCutoff = max(depthCutoff, winningDepth - kBrickDepthRoundingGuard);
    return true;
#endif
}

bool RasterVoxelBrickPixel(VoxelBrickContext context, uint4 brick, float3 objectOrigin, int3 lower, int3 upper,
    int2 pixel, uint2 target, float depthCutoff, uint winningBits)
{
    float2 ndc = (float2(pixel) + 0.5) * (2.0 / _ViewportSize.xy) - 1.0;
    ndc.y = -ndc.y;
    ndc -= _VoxelJitter.xy;
    float4 nearPoint = mul(_VoxelBrickInverseViewProjection, float4(ndc, 1.0, 1.0));
    float4 farPoint = mul(_VoxelBrickInverseViewProjection, float4(ndc, 0.0, 1.0));
    float3 worldOrigin = nearPoint.xyz / nearPoint.w;
    float3 worldDirection = farPoint.xyz - worldOrigin * farPoint.w;
    float3 localOrigin = (mul(context.objectFromWorld, worldOrigin - context.translation) -
        objectOrigin) / context.pageHeader.w;
    float3 localDirection = mul(context.objectFromWorld, worldDirection) / context.pageHeader.w;
    float t, exit;
    if (!IntersectVoxelBrick(localOrigin, localDirection, lower, upper, t, exit))
        return false;

    float4 clipOrigin = mul(_ViewProj, float4(worldOrigin, 1.0));
    float4 clipDirection = mul(_ViewProj, float4(worldDirection, 0.0));
    if (VoxelBrickRayDepth(clipOrigin, clipDirection, t) <= depthCutoff)
        return false;

    float3 entryPoint = clamp(localOrigin + t * localDirection, float3(lower), float3(upper));
    int3 step = int3(sign(localDirection));
    float3 entryFloor = floor(entryPoint);
    int3 cell = int3(entryFloor);
    cell -= int3(step.x < 0 && entryPoint.x == entryFloor.x,
        step.y < 0 && entryPoint.y == entryFloor.y, step.z < 0 && entryPoint.z == entryFloor.z);
    cell = clamp(cell, lower, upper - 1);

    float3 crossing;
    float3 delta;
    [unroll]
    for (uint axis = 0u; axis < 3u; axis++)
    {
        crossing[axis] = kBrickRayLimit;
        delta[axis] = 0.0;
        if (step[axis] != 0)
        {
            float edge = cell[axis] + (step[axis] > 0 ? 1.0 : 0.0);
            crossing[axis] = max(t, (edge - localOrigin[axis]) / localDirection[axis]);
            delta[axis] = abs(rcp(localDirection[axis]));
        }
    }

    uint3 crossed = 0u;
    for (uint iteration = 0u; iteration < kBrickMaxRaySteps; iteration++)
    {
        uint cellBit = VoxelBrickMorton((uint3)cell);
        uint word = cellBit < 32u ? brick.y : brick.z;
        uint bit = 1u << (cellBit & 31u);
        float next = min(crossing.x, min(crossing.y, crossing.z));
        if ((word & bit) != 0u && min(next, exit) > t)
        {
            precise float depth = VoxelBrickRayDepth(clipOrigin, clipDirection, t);
            if (depth <= depthCutoff)
                return false;
            uint rank = countbits(word & (bit - 1u)) + (cellBit < 32u ? 0u : countbits(brick.y));
            uint voxel = (brick.x >> (3u * kBrickCoordinateBits)) + rank;
            uint address = context.pageAddress + GRRP_VOXEL_HEADER_SIZE + voxel * GRRP_VOXEL_STRIDE;
            float coverage = float(_GRRPPagePool.Load(address) >> (3u * kBrickCoordinateBits)) / 255.0;
            uint seed = GRRPVoxelSeed(context.instanceIndex, context.clusterIndex, voxel);
            if (GRRPVoxelCovers(float2(pixel) + 0.5, coverage, seed, _RasterParams))
            {
                uint bits = asuint(depth);
#if defined(GRRP_SW_NATIVE)
                uint face = GRRPVoxelFaceSlot(VoxelBrickFaceAxis(crossed, localDirection));
                StoreSoftwareFragment(target, bits, GRRPPackVisibility(context.visibleIndex, (voxel << 2u) | face));
                if (_SoftwareCountOverdraw != 0u)
                    InterlockedAdd(_SoftwareOverdraw[target], 1u);
                return false;
#elif defined(GRRP_SW_DEPTH)
                uint previous;
                InterlockedMax(_SoftwareDepth[target], bits, previous);
                if (_SoftwareCountOverdraw != 0u)
                    InterlockedAdd(_SoftwareOverdraw[target], 1u);
                return bits >= previous;
#else
                if (bits == winningBits)
                {
                    uint face = GRRPVoxelFaceSlot(VoxelBrickFaceAxis(crossed, localDirection));
                    uint vis = GRRPPackVisibility(context.visibleIndex, (voxel << 2u) | face);
                    InterlockedMax(_SoftwareVisibility[target], vis);
                }
                return false;
#endif
            }
        }

        if (next >= exit)
            return false;
        crossed = uint3(crossing.x == next, crossing.y == next, crossing.z == next);
        cell += step * int3(crossed);
        if (any(cell < lower) || any(cell >= upper))
            return false;
        crossing += float3(crossed.x != 0u ? delta.x : 0.0, crossed.y != 0u ? delta.y : 0.0,
            crossed.z != 0u ? delta.z : 0.0);
        t = next;
    }
    return false;
}

struct VoxelBrickProjection
{
    int4 rectangle;
    float2 depthRange;
};

groupshared VoxelBrickProjection gsBrickProjection[GRRP_MAX_VOXELS_PER_CLUSTER];
groupshared uint gsBrickPixelEnds[GRRP_MAX_VOXELS_PER_CLUSTER];
#ifdef GRRP_SW_DEPTH
groupshared uint gsBrickDepthCandidates;

bool DeferBrickToCurrentFrame(VoxelBrickProjection projection)
{
    // History is a prediction in screen space. Every deferred brick is retested
    // against this frame's depth, including across camera motion and coverage jitter.
    int2 size = projection.rectangle.zw;
    if (any(size <= 0) || any(size > 2))
        return false;
    int2 first = projection.rectangle.xy + _SoftwareViewport.xy;
    int2 last = first + size - 1;
    if (any(first < 0) || any(last >= int2(_HiZParams.xy)))
        return false;
    // Use exact mip 0. Higher mips may fill holes in foliage.
    float farthest = _GRRPHiZ.Load(int3(first, 0));
    if (size.x > 1)
        farthest = min(farthest, _GRRPHiZ.Load(int3(last.x, first.y, 0)));
    if (size.y > 1)
        farthest = min(farthest, _GRRPHiZ.Load(int3(first.x, last.y, 0)));
    if (all(size > 1))
        farthest = min(farthest, _GRRPHiZ.Load(int3(last, 0)));
    return projection.depthRange.y < farthest;
}
#endif

void DecodeVoxelBrick(VoxelBrickContext context, uint4 brick, out float3 objectOrigin, out int3 lower, out int3 upper)
{
    uint3 coordinate = (brick.x >> uint3(0u, kBrickCoordinateBits, 2u * kBrickCoordinateBits)) &
        kBrickCoordinateMask;
    objectOrigin = context.pageHeader.xyz + float3(coordinate) * context.pageHeader.w;
    lower = int3((brick.w >> uint3(0u, 2u, 4u)) & (kBrickEdge - 1u));
    upper = int3((brick.w >> uint3(6u, 8u, 10u)) & (kBrickEdge - 1u)) + 1;
}

VoxelBrickProjection ProjectVoxelBrick(VoxelBrickContext context, float3 objectOrigin, int3 lower, int3 upper)
{
    float2 lo = _ViewportSize.xy;
    float2 hi = 0.0;
    float minDepth = kBrickRayLimit;
    float maxDepth = -kBrickRayLimit;
    [unroll]
    for (uint corner = 0u; corner < 8u; corner++)
    {
        int3 cell = int3((corner & 1u) != 0u ? upper.x : lower.x,
            (corner & 2u) != 0u ? upper.y : lower.y, (corner & 4u) != 0u ? upper.z : lower.z);
        float3 world = mul(context.worldFromObject, objectOrigin + float3(cell) * context.pageHeader.w) +
            context.translation;
        float4 clip = mul(_ViewProj, float4(world, 1.0));
        float3 projected = clip.xyz / clip.w;
        float2 ndc = projected.xy + _VoxelJitter.xy;
        float2 pixel = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * _ViewportSize.xy;
        lo = min(lo, pixel);
        hi = max(hi, pixel);
        minDepth = min(minDepth, projected.z);
        maxDepth = max(maxDepth, projected.z);
    }
    int2 first = int2(ceil(clamp(lo - 0.5, 0.0, _ViewportSize.xy)));
    int2 last = int2(floor(clamp(hi - 0.5, -1.0, _ViewportSize.xy - 1.0)));
    VoxelBrickProjection projection;
    projection.rectangle = int4(first, max(last - first + 1, 0));
    // With positive clip w throughout the box, its depth extrema occur at the corners.
    projection.depthRange = float2(minDepth - kBrickDepthRoundingGuard, maxDepth + kBrickDepthRoundingGuard);
    return projection;
}

// These stages are separated by unconditional group barriers in the compute kernels.
bool PrepareVoxelBricks(bool valid, uint visibleIndex, uint lane, uint brickMask,
    out uint2 range, out VoxelBrickContext context)
{
    range = 0u;
    context = (VoxelBrickContext)0;
    if (!valid)
        return false;
    if (!BuildVoxelBrickContext(visibleIndex, range, context))
        return false;

    // Project each brick once. Flatten the covered rectangles so a warp can trace
    // pixels from several small bricks instead of processing each rectangle serially.
    if (lane < range.y)
    {
        VoxelBrickProjection projection = (VoxelBrickProjection)0;
        if ((brickMask & (1u << lane)) != 0u)
        {
            float3 objectOrigin;
            int3 lower, upper;
            DecodeVoxelBrick(context, _VoxelBricks[range.x + lane], objectOrigin, lower, upper);
            projection = ProjectVoxelBrick(context, objectOrigin, lower, upper);
#ifdef GRRP_SW_DEPTH
            if (_SoftwareRasterPass == 0u && _VoxelOcclusionCulling != 0u &&
                _SoftwareCountOverdraw == 0u && (_ViewFlags & GRRP_VIEW_HIZ) != 0u &&
                DeferBrickToCurrentFrame(projection))
                projection.rectangle.z = -1;
#endif
        }
        gsBrickProjection[lane] = projection;
    }
    return true;
}

uint BuildVoxelBrickPixelEnds(uint count, uint lane)
{
    if (lane != 0u)
        return 0u;

    uint end = 0u;
    uint deferred = 0u;
    for (uint i = 0u; i < count; i++)
    {
        int2 size = gsBrickProjection[i].rectangle.zw;
        if (size.x < 0)
            deferred |= 1u << i;
        else
            end += (uint)(size.x * size.y);
        gsBrickPixelEnds[i] = end;
    }
    return deferred;
}

void RasterPreparedVoxelBricks(uint2 range, VoxelBrickContext context, uint lane)
{
    uint total = gsBrickPixelEnds[range.y - 1u];
#ifdef GRRP_SW_DEPTH
    uint candidates = 0u;
#endif
    for (uint pixelIndex = lane; pixelIndex < total; pixelIndex += GRRP_MAX_VOXELS_PER_CLUSTER)
    {
        uint left = 0u;
        uint right = range.y - 1u;
        while (left < right)
        {
            uint middle = (left + right) >> 1u;
            if (pixelIndex < gsBrickPixelEnds[middle])
                right = middle;
            else
                left = middle + 1u;
        }

        uint firstIndex = 0u;
        if (left != 0u)
            firstIndex = gsBrickPixelEnds[left - 1u];
        uint offset = pixelIndex - firstIndex;
        VoxelBrickProjection projection = gsBrickProjection[left];
        int4 rect = projection.rectangle;
        int2 pixel = rect.xy + int2(offset % (uint)rect.z, offset / (uint)rect.z);
        uint2 target = (uint2)(pixel + _SoftwareViewport.xy);
        float depthCutoff;
        uint winningBits;
        if (!TestVoxelBrickDepth(target, projection.depthRange, depthCutoff, winningBits))
            continue;

        uint4 brick = _VoxelBricks[range.x + left];
        float3 objectOrigin;
        int3 lower, upper;
        DecodeVoxelBrick(context, brick, objectOrigin, lower, upper);
#ifdef GRRP_SW_DEPTH
        if (RasterVoxelBrickPixel(context, brick, objectOrigin, lower, upper, pixel, target, depthCutoff, winningBits))
            candidates |= 1u << left;
#else
        RasterVoxelBrickPixel(context, brick, objectOrigin, lower, upper, pixel, target, depthCutoff, winningBits);
#endif
    }
#ifdef GRRP_SW_DEPTH
    if (candidates != 0u)
        InterlockedOr(gsBrickDepthCandidates, candidates);
#endif
}
#endif
