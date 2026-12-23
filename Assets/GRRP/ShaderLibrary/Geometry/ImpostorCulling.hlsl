#ifndef GRRP_IMPOSTOR_CULLING_INCLUDED
#define GRRP_IMPOSTOR_CULLING_INCLUDED

// Included by Culling.compute after the existing counter, page-request and usage helpers.
// Returns 0 for none, 1 for a partial material replacement and 2 for a whole-mesh impostor.
uint TryEmitImpostor(uint instanceIndex, GRRPInstance instance, GRRPMeshData mesh, float3 center)
{
    if (_ImpostorPixels <= 0.0 || mesh.impostorClusterPlusOne == 0u || (instance.flags & GRRP_INSTANCE_IMPOSTOR) == 0u)
        return 0u;
    float4 clip = mul(_ViewProj, float4(center, 1.0));
    float r = instance.boundsRadius;
    float minW = clip.w - r * length(_ViewProj[3].xyz);
    if (minW <= 0.0 || clip.w - clip.z <= r * length(_ViewProj[3].xyz - _ViewProj[2].xyz))
        return 0u;
    float2 ndc = clip.xy / clip.w;
    float2 size = (r / minW) * _ViewportSize.xy * float2(
        length(_ViewProj[0].xyz - ndc.x * _ViewProj[3].xyz),
        length(_ViewProj[1].xyz - ndc.y * _ViewProj[3].xyz));
    if (max(size.x, size.y) > _ImpostorPixels)
        return 0u;

    uint clusterIndex = mesh.clusterOffset + mesh.impostorClusterPlusOne - 1u;
    GRRPCluster cluster = _GRRPClusters[clusterIndex];
    uint pageSlot = _GRRPPageTable[mesh.pageTableOffset + cluster.page];
    if (pageSlot == GRRP_INVALID)
    {
        RequestPage(mesh, instance.meshIndex, cluster.page, _ImpostorPixels / max(1.0, max(size.x, size.y)));
        return 0u;
    }

    uint address = pageSlot * GRRP_PAGE_SIZE + cluster.dataOffset;
    uint view = GRRPImpostorView(instance, IsOrtho() ? _OrthographicDirection.xyz : _ViewPosition.xyz - _RasterOrigin.xyz - center);
    if ((_GRRPPagePool.Load(address + GRRP_IMPOSTOR_VIEWS_OFFSET) & (1u << view)) == 0u)
        return 0u;
    GRRPImpostorProjection card = GRRPProjectImpostor(instance, cluster, view, _ViewProj, _RasterOrigin.xyz);
    float2 centerUV;
    if (card.center.w - abs(card.right.w) - abs(card.up.w) <= 1e-4 ||
        !GRRPImpostorPlane(card, card.center.xy / card.center.w, centerUV))
        return 0u;

    uint4 baked = _GRRPPagePool.Load4(address);
    [unroll]
    for (uint word = 0; word < 4u; ++word)
    {
        uint bits = baked[word];
        while (bits != 0u)
        {
            uint submesh = word * 32u + (uint)firstbitlow(bits);
            uint slot = _GRRPInstanceMaterials[instance.materialOffset + submesh];
            if ((_GRRPMaterials[slot].flags & GRRP_MATERIAL_IMPOSTOR) == 0u)
                return 0u;
            bits &= bits - 1u;
        }
    }

    uint index = AddCounter(C_VISIBLE + GRRP_LIST_IMPOSTOR, 1u);
    if (index >= _ListCapacity)
        return 0u;
    _GRRPVisibleOut[GRRP_LIST_IMPOSTOR * _ListCapacity + index] =
        uint2(instanceIndex | (view << GRRP_VSM_LEVEL_SHIFT) | GRRP_ENTRY_IMPOSTOR, clusterIndex);
    MarkUsage(pageSlot);
    return 1u + _GRRPPagePool.Load(address + GRRP_IMPOSTOR_FULL_REPLACEMENT_OFFSET);
}

bool ImpostorReplacesSubmesh(GRRPMeshData mesh, uint submesh)
{
    if (submesh >= GRRP_IMPOSTOR_MAX_MATERIALS)
        return false;
    GRRPCluster cluster = _GRRPClusters[mesh.clusterOffset + mesh.impostorClusterPlusOne - 1u];
    uint pageSlot = _GRRPPageTable[mesh.pageTableOffset + cluster.page];
    uint address = pageSlot * GRRP_PAGE_SIZE + cluster.dataOffset;
    return (_GRRPPagePool.Load(address + (submesh >> 5) * 4u) & (1u << (submesh & 31u))) != 0u;
}

#endif
