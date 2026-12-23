using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum NativeRayTracingState
    {
        Uninitialized = 0,
        Ready = 1,
        UnsupportedDevice = -1,
        UnsupportedTier = -2,
        CreationFailed = -3,
        Missing = -100,
        VersionMismatch = -101
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRtUint4
    {
        public uint x, y, z, w;
        public NativeRtUint4(uint x, uint y, uint z, uint w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRtInt4
    {
        public int x, y, z, w;
        public NativeRtInt4(int x, int y, int z, int w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRtResourceBinding
    {
        public IntPtr resource;
        public uint count;
        public uint stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRtBlasSubmesh
    {
        public IntPtr vertexBuffer;
        public uint vertexByteOffset;
        public uint vertexCount;
        public uint vertexStride;
        public uint opaque;
        public IntPtr indexBuffer;
        public uint indexByteOffset;
        public uint indexCount;
        public uint indexFormat; // 0 = R32_UINT, 1 = R16_UINT
        public uint reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeRtTlasInstance
    {
        public fixed float transform[NativeRayTracing.TransformFloatCount];
        public uint blasHandle;
        public uint instanceId;
        public uint mask;
        public uint flags;

        public void SetTransform(in Matrix4x4 m)
        {
            transform[0] = m.m00; transform[1] = m.m01; transform[2] = m.m02; transform[3] = m.m03;
            transform[4] = m.m10; transform[5] = m.m11; transform[6] = m.m12; transform[7] = m.m13;
            transform[8] = m.m20; transform[9] = m.m21; transform[10] = m.m22; transform[11] = m.m23;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeRtTlasTransformUpdate
    {
        public uint instanceIndex;
        public uint mask;
        public uint flags;
        public uint instanceId;
        public fixed float transform[NativeRayTracing.TransformFloatCount];

        public void SetTransform(in Matrix4x4 m)
        {
            transform[0] = m.m00; transform[1] = m.m01; transform[2] = m.m02; transform[3] = m.m03;
            transform[4] = m.m10; transform[5] = m.m11; transform[6] = m.m12; transform[7] = m.m13;
            transform[8] = m.m20; transform[9] = m.m21; transform[10] = m.m22; transform[11] = m.m23;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRtDispatchConstants
    {
        public Vector4 relInvViewProj0;
        public Vector4 relInvViewProj1;
        public Vector4 relInvViewProj2;
        public Vector4 relInvViewProj3;

        public Vector4 relViewProj0;
        public Vector4 relViewProj1;
        public Vector4 relViewProj2;
        public Vector4 relViewProj3;

        public Vector4 cameraOrigin;
        public Vector4 worldCameraPos;
        public Vector4 cameraForward;
        public Vector4 screenSize;
        public Vector4 dispatchSize;
        public Vector4 pixelFootprint;

        public Vector4 rtParams;
        public Vector4 rtCounts;

        public Vector4 mainLightDir;
        public Vector4 mainLightColor;
        public Vector4 skyParams;
        public Vector4 envDecode;

        public Vector4 ptParams0;
        public Vector4 ptParams1;
        public NativeRtUint4 ptConfig;
        public NativeRtUint4 ptMisc;
        public Vector4 ptShadowParams;
        public Vector4 ptPreTraceParams;

        public Vector4 softShadowParams;
        public Vector4 softShadowRt;

        public NativeRtInt4 screenDepthConfig;
        public NativeRtUint4 terrainConfig;

        public Vector4 cloudLayer;
        public Vector4 cloudFlags;
        public Vector4 cloudShadowParams;

        public Vector4 fogParams;
        public Vector4 fogColor;
        public Vector4 fogSunParams;
        public Vector4 fogVolumeParams;

        public void SetMatrices(in Matrix4x4 relInvViewProj, in Matrix4x4 relViewProj)
        {
            relInvViewProj0 = relInvViewProj.GetRow(0);
            relInvViewProj1 = relInvViewProj.GetRow(1);
            relInvViewProj2 = relInvViewProj.GetRow(2);
            relInvViewProj3 = relInvViewProj.GetRow(3);

            relViewProj0 = relViewProj.GetRow(0);
            relViewProj1 = relViewProj.GetRow(1);
            relViewProj2 = relViewProj.GetRow(2);
            relViewProj3 = relViewProj.GetRow(3);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeRtDispatchPacket
    {
        public uint magic;
        public uint abiVersion;
        public uint rayGenIndex;
        public uint flags;
        public uint width;
        public uint height;
        public uint depth;
        public uint reserved;
        public fixed byte srvs[NativeRayTracing.SrvCount * NativeRayTracing.ResourceBindingBytes];
        public fixed byte uavs[NativeRayTracing.UavCount * NativeRayTracing.ResourceBindingBytes];
        public NativeRtDispatchConstants constants;

        public void SetSrv(int slot, IntPtr resource, uint count = 0, uint stride = 0)
        {
            fixed (byte* basePtr = srvs)
            {
                var arr = (NativeRtResourceBinding*)basePtr;
                arr[slot] = new NativeRtResourceBinding { resource = resource, count = count, stride = stride };
            }
        }

        public void SetUav(int slot, IntPtr resource, uint count = 0, uint stride = 0)
        {
            fixed (byte* basePtr = uavs)
            {
                var arr = (NativeRtResourceBinding*)basePtr;
                arr[slot] = new NativeRtResourceBinding { resource = resource, count = count, stride = stride };
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeRtStatusRaw
    {
        public int state;
        public uint abiVersion;
        public uint raytracingTier;
        public uint shaderModel;
        public uint serCompiled;
        public uint serSupported;
        public uint serActive;
        public uint supportsRefit;
        public uint blasCount;
        public uint compactedBlasCount;
        public uint updatableBlasCount;
        public uint tlasInstanceCount;
        public uint tlasBuildCount;
        public uint tlasRefitCount;
        public uint blasRefitCount;
        public uint dispatchCount;
        public uint errorCount;
        public uint reserved;
        public ulong blasAllocatedBytes;
        public ulong blasSavedBytes;
        public ulong tlasAllocatedBytes;
        public ulong scratchAllocatedBytes;
        public fixed byte message[NativeRayTracing.StatusMessageBytes];
    }

    public struct NativeRayTracingInfo
    {
        public NativeRayTracingState State;
        public uint RaytracingTier;
        public uint ShaderModel;
        public bool SerCompiled;
        public bool SerSupported;
        public uint SerMode;
        public bool SerActive;
        public bool SupportsRefit;
        public uint BlasCount;
        public uint CompactedBlasCount;
        public uint UpdatableBlasCount;
        public uint TlasInstanceCount;
        public uint TlasBuildCount;
        public uint TlasRefitCount;
        public uint BlasRefitCount;
        public uint DispatchCount;
        public uint ErrorCount;
        public ulong BlasAllocatedBytes;
        public ulong BlasSavedBytes;
        public ulong TlasAllocatedBytes;
        public ulong ScratchAllocatedBytes;
        public string Message;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRayInput
    {
        public Vector3 origin;
        public float tMin;
        public Vector3 direction;
        public float tMax;
        public uint mask;
        public uint rayFlags;
        public uint userData0;
        public uint userData1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRayHit
    {
        public float distance;
        public uint geometryAndFlags;
        public uint packedNormalWS;
        public uint packedUV;
    }

    public static unsafe class NativeRayTracing
    {
        public const uint AbiVersion = 4u;
        public const int ResourceBindingBytes = 16;
        public const int StatusMessageBytes = 256;
        public const int TransformFloatCount = 12;
        public const uint RaytracingTier12 = 12u;
        public const uint PacketMagic = 0x54525247u;
        public const int EventBuild = 0x47520020;
        public const int EventDispatch = 0x47520021;
        public const int EventReleaseScene = 0x47520022;

        public const int SrvCount = 24;
        public const int UavCount = 11;

        public const uint BlasFlagAllowUpdate = 1u << 0;
        public const uint BlasFlagAllowCompaction = 1u << 1;
        public const uint BlasFlagPreferFastBuild = 1u << 2;

        public const uint InstanceFlagTriangleCullDisable = 1u << 0;
        public const uint InstanceFlagTriangleFrontCCW = 1u << 1;
        public const uint InstanceFlagForceOpaque = 1u << 2;
        public const uint InstanceFlagForceNonOpaque = 1u << 3;

        public const uint SerModeNone = 0u;
        public const uint SerModeSm69 = 1u;
        public const uint SerModeNvapi = 2u;

        public const uint DispatchFlagUseSer = 1u << 0;
        public const uint DispatchFlagDepthIsRenderBuffer = 1u << 1;
        public const uint DispatchFlagSkyIsCube = 1u << 2;
        public const uint DispatchFlagSceneOpaqueOnly = 1u << 3;

        public const uint RayGenDebugBVH = 0u;
        public const uint RayGenSoftShadows = 1u;
        public const uint RayGenPathTrace = 2u;
        public const uint RayGenPathTraceRR = 3u;
        public const uint RayGenTraceClosestBatch = 4u;
        public const uint RayGenTraceOcclusionBatch = 5u;
        public const uint RayGenVolumetricFog = 6u;

        public const int SrvGeometries = 0;
        public const int SrvInstanceRecords = 1;
        public const int SrvIndices = 2;
        public const int SrvAttributes = 3;
        public const int SrvMaterials = 4;
        public const int SrvAlphaAtlas = 5;
        public const int SrvAlbedoAtlas = 6;
        public const int SrvGBuffer0 = 7;
        public const int SrvGBuffer1 = 8;
        public const int SrvGBuffer2 = 9;
        public const int SrvDepth = 10;
        public const int SrvSkyRadiance = 11;
        public const int SrvAmbientSH = 12;
        public const int SrvPunctualLights = 13;
        public const int SrvTerrains = 14;
        public const int SrvTerrainLayers = 15;
        public const int SrvHeightAtlas = 16;
        public const int SrvTerrainBounds = 17;
        public const int SrvTerrainAlbedo = 18;
        public const int SrvCloudShadow = 19;
        public const int SrvCloudTexture = 20;
        public const int SrvFogVolume = 21;
        public const int SrvNativeRays = 22;
        public const int SrvScreenDepthHierarchy = 23;

        public const int UavColor = 0;
        public const int UavAux0 = 1;
        public const int UavAux1 = 2;
        public const int UavAux2 = 3;
        public const int UavAux3 = 4;
        public const int UavAux4 = 5;
        public const int UavAux5 = 6;
        public const int UavAuxScalar = 7;
        public const int UavRayHits = 8;
        public const int UavOcclusion = 9;
        public const int UavFogVolume = 10;

        const string kLibrary = "GRRPNative";

        [DllImport(kLibrary)] static extern IntPtr GRRP_GetRenderEventFunc();
        [DllImport(kLibrary)] static extern int GRRP_RT_GetStatus(out NativeRtStatusRaw status);
        [DllImport(kLibrary)] static extern int GRRP_RT_GetDispatchPacketSize();
        [DllImport(kLibrary)] static extern int GRRP_RT_GetStatusSize();
        [DllImport(kLibrary)] static extern int GRRP_RT_GetBlasSubmeshDescSize();
        [DllImport(kLibrary)] static extern int GRRP_RT_GetTlasInstanceDescSize();
        [DllImport(kLibrary)] static extern int GRRP_RT_GetTlasTransformUpdateSize();
        [DllImport(kLibrary)] static extern uint GRRP_RT_AllocateBlasHandle();
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageBlasBuild(uint handle, NativeRtBlasSubmesh* submeshes, uint submeshCount, uint flags);
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageBlasRefit(uint handle, NativeRtBlasSubmesh* submeshes, uint submeshCount);
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageDestroyBlas(uint handle);
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageTlasBuild(NativeRtTlasInstance* instances, uint instanceCount, uint allowUpdate);
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageTlasTransforms(NativeRtTlasTransformUpdate* updates, uint updateCount);
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageTlasRefit();
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageCompactPending();
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageResetScene();
        [DllImport(kLibrary)] static extern uint GRRP_RT_StageDispatch(NativeRtDispatchPacket* packet);
        [DllImport(kLibrary)] static extern void GRRP_RT_ReleaseScene();
        [DllImport(kLibrary)] static extern uint GRRP_RT_DrainDeferredReleases();

        static bool s_Initialized;
        static bool s_HasPendingDeferredReleases;
        static IntPtr s_EventFunc;
        static NativeRayTracingInfo s_Info;

        public static bool IsReady
        {
            get
            {
                Initialize();
                return s_Info.State == NativeRayTracingState.Ready && s_EventFunc != IntPtr.Zero;
            }
        }

        public static NativeRayTracingInfo Info
        {
            get
            {
                Initialize();
                return s_Info;
            }
        }

        public static void Initialize()
        {
            if (s_Initialized)
                return;
            s_Initialized = true;

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
            {
                s_Info = new NativeRayTracingInfo
                {
                    State = NativeRayTracingState.UnsupportedDevice,
                    Message = "Native DXR 1.2 requires Direct3D 12"
                };
                return;
            }

            try
            {
                if (GRRP_RT_GetDispatchPacketSize() != sizeof(NativeRtDispatchPacket) ||
                    GRRP_RT_GetStatusSize() != sizeof(NativeRtStatusRaw) ||
                    GRRP_RT_GetBlasSubmeshDescSize() != sizeof(NativeRtBlasSubmesh) ||
                    GRRP_RT_GetTlasInstanceDescSize() != sizeof(NativeRtTlasInstance) ||
                    GRRP_RT_GetTlasTransformUpdateSize() != sizeof(NativeRtTlasTransformUpdate))
                {
                    s_Info = new NativeRayTracingInfo
                    {
                        State = NativeRayTracingState.VersionMismatch,
                        Message = "GRRPNative.dll ray tracing ABI mismatch; rebuild Native~/Build.ps1 and restart Unity"
                    };
                    return;
                }

                s_EventFunc = GRRP_GetRenderEventFunc();
                RefreshStatus();
            }
            catch (DllNotFoundException)
            {
                s_Info = new NativeRayTracingInfo
                {
                    State = NativeRayTracingState.Missing,
                    Message = "GRRPNative.dll was not found; build Native~/Build.ps1"
                };
            }
            catch (EntryPointNotFoundException)
            {
                s_Info = new NativeRayTracingInfo
                {
                    State = NativeRayTracingState.VersionMismatch,
                    Message = "GRRPNative.dll does not include Native DXR 1.2 yet; close Unity and run Native~/Build.ps1"
                };
            }
        }

        public static void RefreshStatus()
        {
            if (!s_Initialized)
            {
                Initialize();
                return;
            }
            if (s_EventFunc == IntPtr.Zero)
                return;

            try
            {
                if (GRRP_RT_GetStatus(out NativeRtStatusRaw raw) == 0)
                    return;

                if (raw.abiVersion != AbiVersion)
                {
                    s_Info = new NativeRayTracingInfo
                    {
                        State = NativeRayTracingState.VersionMismatch,
                        Message = $"GRRPNative.dll ray tracing ABI mismatch (got v{raw.abiVersion}, expected v{AbiVersion}); close Unity and run Native~/Build.ps1"
                    };
                    s_EventFunc = IntPtr.Zero;
                    return;
                }

                string msg = string.Empty;
                byte* ptr = raw.message;
                int len = 0;
                while (len < StatusMessageBytes && ptr[len] != 0)
                    len++;
                if (len > 0)
                    msg = Marshal.PtrToStringAnsi((IntPtr)ptr, len);

                s_Info = new NativeRayTracingInfo
                {
                    State = (NativeRayTracingState)raw.state,
                    RaytracingTier = raw.raytracingTier,
                    ShaderModel = raw.shaderModel,
                    SerCompiled = raw.serCompiled != 0,
                    SerSupported = raw.serSupported != 0,
                    SerMode = raw.serSupported,
                    SerActive = raw.serActive != 0,
                    SupportsRefit = raw.supportsRefit != 0,
                    BlasCount = raw.blasCount,
                    CompactedBlasCount = raw.compactedBlasCount,
                    UpdatableBlasCount = raw.updatableBlasCount,
                    TlasInstanceCount = raw.tlasInstanceCount,
                    TlasBuildCount = raw.tlasBuildCount,
                    TlasRefitCount = raw.tlasRefitCount,
                    BlasRefitCount = raw.blasRefitCount,
                    DispatchCount = raw.dispatchCount,
                    ErrorCount = raw.errorCount,
                    BlasAllocatedBytes = raw.blasAllocatedBytes,
                    BlasSavedBytes = raw.blasSavedBytes,
                    TlasAllocatedBytes = raw.tlasAllocatedBytes,
                    ScratchAllocatedBytes = raw.scratchAllocatedBytes,
                    Message = msg
                };
            }
            catch (EntryPointNotFoundException)
            {
                s_EventFunc = IntPtr.Zero;
            }
        }

        internal static uint AllocateBlasHandle() => IsReady ? GRRP_RT_AllocateBlasHandle() : 0u;

        internal static uint StageBlasBuild(uint handle, NativeRtBlasSubmesh[] submeshes, int count, uint flags)
        {
            if (!IsReady || handle == 0 || submeshes == null || count <= 0)
                return 0u;
            fixed (NativeRtBlasSubmesh* ptr = submeshes)
                return GRRP_RT_StageBlasBuild(handle, ptr, (uint)count, flags);
        }

        internal static uint StageBlasRefit(uint handle, NativeRtBlasSubmesh[] submeshes, int count)
        {
            if (!IsReady || handle == 0 || submeshes == null || count <= 0)
                return 0u;
            fixed (NativeRtBlasSubmesh* ptr = submeshes)
                return GRRP_RT_StageBlasRefit(handle, ptr, (uint)count);
        }

        internal static uint StageDestroyBlas(uint handle) => IsReady && handle != 0 ? GRRP_RT_StageDestroyBlas(handle) : 0u;

        internal static uint StageTlasBuild(NativeRtTlasInstance[] instances, int count, bool allowUpdate)
        {
            if (!IsReady)
                return 0u;
            if (instances == null || count <= 0)
                return GRRP_RT_StageTlasBuild(null, 0u, allowUpdate ? 1u : 0u);
            fixed (NativeRtTlasInstance* ptr = instances)
                return GRRP_RT_StageTlasBuild(ptr, (uint)count, allowUpdate ? 1u : 0u);
        }

        internal static uint StageTlasTransforms(NativeRtTlasTransformUpdate[] updates, int count)
        {
            if (!IsReady || updates == null || count <= 0)
                return 0u;
            fixed (NativeRtTlasTransformUpdate* ptr = updates)
                return GRRP_RT_StageTlasTransforms(ptr, (uint)count);
        }

        internal static uint StageTlasRefit() => IsReady ? GRRP_RT_StageTlasRefit() : 0u;

        internal static uint StageCompactPending() => IsReady ? GRRP_RT_StageCompactPending() : 0u;

        internal static uint StageResetScene()
        {
            if (!IsReady)
                return 0u;
            s_HasPendingDeferredReleases = true;
            return GRRP_RT_StageResetScene();
        }

        internal static void IssueBuild(CommandBuffer cmd, uint batchToken)
        {
            if (!IsReady || cmd == null || batchToken == 0u)
                return;
            s_HasPendingDeferredReleases = true;
            cmd.IssuePluginEventAndDataWithFlags(
                s_EventFunc,
                EventBuild,
                CustomMarkerCallbackFlags.CustomMarkerCallbackForceInvalidateStateTracking,
                (IntPtr)batchToken);
        }

        internal static void IssueReleaseScene(CommandBuffer cmd, uint resetToken)
        {
            if (!IsReady || cmd == null)
                return;
            s_HasPendingDeferredReleases = true;
            cmd.IssuePluginEventAndData(s_EventFunc, EventReleaseScene, (IntPtr)resetToken);
        }

        public static void ReleaseScene(bool flushRenderThread = false)
        {
            if (!s_Initialized || s_Info.State != NativeRayTracingState.Ready || s_EventFunc == IntPtr.Zero)
                return;
            try
            {
                s_HasPendingDeferredReleases = true;
                if (flushRenderThread)
                {
                    CommandBuffer cmd = CommandBufferPool.Get();
                    cmd.IssuePluginEventAndData(s_EventFunc, EventReleaseScene, IntPtr.Zero);
                    Graphics.ExecuteCommandBuffer(cmd);
                    CommandBufferPool.Release(cmd);
                }
                else
                {
                    GRRP_RT_ReleaseScene();
                }
                s_HasPendingDeferredReleases = GRRP_RT_DrainDeferredReleases() > 0u;
            }
            catch (Exception)
            {
            }
        }

        internal static void DrainDeferredReleases()
        {
            if (!s_HasPendingDeferredReleases || !s_Initialized ||
                s_Info.State != NativeRayTracingState.Ready || s_EventFunc == IntPtr.Zero)
                return;
            try
            {
                s_HasPendingDeferredReleases = GRRP_RT_DrainDeferredReleases() > 0u;
            }
            catch (Exception)
            {
                s_HasPendingDeferredReleases = false;
            }
        }

        internal static bool Dispatch(CommandBuffer cmd, ref NativeRtDispatchPacket packet)
        {
            if (!IsReady || cmd == null)
                return false;
            packet.magic = PacketMagic;
            packet.abiVersion = AbiVersion;
            uint token;
            fixed (NativeRtDispatchPacket* ptr = &packet)
                token = GRRP_RT_StageDispatch(ptr);
            if (token == 0u)
                return false;
            s_HasPendingDeferredReleases = true;
            cmd.IssuePluginEventAndDataWithFlags(
                s_EventFunc,
                EventDispatch,
                CustomMarkerCallbackFlags.CustomMarkerCallbackForceInvalidateStateTracking,
                (IntPtr)token);
            return true;
        }
    }
}
