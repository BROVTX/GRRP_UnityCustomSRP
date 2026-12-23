using System;
using System.Runtime.InteropServices;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum NativeRasterState
    {
        NotLoaded = 0,
        Ready = 1,
        UnsupportedRenderer = -1,
        UnsupportedInterface = -2,
        NoMeshShaders = -3,
        CreationFailed = -4,
        Missing = -100,
        VersionMismatch = -101
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeResourceBinding
    {
        public IntPtr resource;
        public uint count;
        public uint stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeRasterPacket
    {
        public uint magic;
        public uint version;
        public uint flags;
        public uint listMask;
        public IntPtr colorTarget;
        public IntPtr depthTarget;
        public IntPtr constants;
        public uint constantsOffset;
        public uint constantsSize;
        public IntPtr args;
        public uint argsOffset;
        public uint reserved;
        public fixed byte bindings[NativeRaster.BindingCount * 16];
        public fixed int viewport[4];
        public float clearDepth;
        public uint reserved2;
        public fixed int restoreViewport[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePackedRasterPacket
    {
        public NativeSoftwareRasterPacket compute;
        public NativeRasterPacket merge;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeStatus
    {
        public int state;
        public int meshShaderTier;
        public int shaderModel;
        public uint version;
        public uint recorded;
        public uint skipped;
        public uint errors;
        public uint capabilities;
        public fixed byte message[256];
    }

    public struct NativeRasterCall
    {
        public IntPtr colorTarget;
        public IntPtr depthTarget;
        public IntPtr constants;
        public int constantsOffset;
        public int constantsSize;
        public IntPtr args;
        public int argsOffset;
        public uint listMask;
        public RectInt viewport;
        public RectInt restoreViewport;
        public bool clearColor;
        public bool clearDepth;
        public bool depthOnly;
        public bool virtualShadow;
        // Counts every shaded fragment into the texture bound to OverdrawSlot.
        public bool overdraw;
        // Depth tests the software raster targets bound to SoftwareDepthSlot and SoftwareVisibilitySlot
        // into the color and depth targets after the raster lists.
        public bool softwareMerge;
        public bool packedSoftwareMerge;
    }

    public static unsafe class NativeRaster
    {
        public const int BindingCount = 16;
        public const int VirtualPageTableSlot = 12;
        public const int VisiblePagesSlot = 13;
        public const int VirtualViewsSlot = 14;
        public const int VirtualPoolSlot = 15;
        // Camera views do not use the virtual shadow pool; its UAV slot receives the overdraw counter.
        public const int OverdrawSlot = VirtualPoolSlot;
        // Camera views reuse the virtual shadow buffer slots for the software raster targets.
        public const int SoftwareDepthSlot = VirtualPageTableSlot;
        public const int SoftwareVisibilitySlot = VisiblePagesSlot;
        internal const uint PacketMagic = 0x50525247u;
        internal const uint AbiVersion = 2;
        const uint kVersion = (AbiVersion << 16) | GeometryFormat.LayoutVersion;
        const int kEventRaster = 0x47520001;
        const int kEventSoftwareRaster = 0x47520002;
        const uint kSoftwarePacketMagic = 0x53525247u;
        const uint kPackedSoftwareCapability = 2u;
        const int kPacketSlots = 256;
        const string kLibrary = "GRRPNative";

        [DllImport(kLibrary)] static extern IntPtr GRRP_GetRenderEventFunc();
        [DllImport(kLibrary)] static extern int GRRP_GetStatus(out NativeStatus status);
        [DllImport(kLibrary)] static extern uint GRRP_GetVersion();
        [DllImport(kLibrary)] static extern int GRRP_GetPacketSize();
        [DllImport(kLibrary)] static extern int GRRP_GetSoftwareRasterPacketSize();
        [DllImport(kLibrary)] static extern int GRRP_IsPackedSoftwareRasterOperational();

        static IntPtr s_EventFunc;
        static NativeRasterPacket* s_Packets;
        static int s_PacketHead;
        static NativePackedRasterPacket* s_SoftwarePackets;
        static int s_SoftwarePacketHead;
        static uint s_Capabilities;
        static bool s_CompatibleSoftwarePacket;
        static bool s_Initialized;
        static NativeRasterState s_State = NativeRasterState.NotLoaded;
        static string s_Message = string.Empty;

        public static NativeRasterState State => s_State;
        public static string Message => s_Message;
        public static bool IsReady => s_State == NativeRasterState.Ready;
        internal static bool PackedSoftwareReady => IsReady && s_CompatibleSoftwarePacket &&
            (s_Capabilities & kPackedSoftwareCapability) != 0 && GRRP_IsPackedSoftwareRasterOperational() != 0;

        public static void Initialize()
        {
            if (s_Initialized)
                return;
            s_Initialized = true;

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
            {
                s_State = NativeRasterState.UnsupportedRenderer;
                s_Message = "Mesh shader raster requires Direct3D 12";
                return;
            }

            try
            {
                if (GRRP_GetVersion() != kVersion || GRRP_GetPacketSize() != sizeof(NativeRasterPacket))
                {
                    s_State = NativeRasterState.VersionMismatch;
                    s_Message = "GRRPNative.dll does not match the managed runtime; rebuild Native~ and restart Unity";
                    return;
                }
                s_EventFunc = GRRP_GetRenderEventFunc();
                RefreshStatus();
                if ((s_Capabilities & kPackedSoftwareCapability) != 0)
                    s_CompatibleSoftwarePacket = GRRP_GetSoftwareRasterPacketSize() == sizeof(NativePackedRasterPacket);
            }
            catch (DllNotFoundException)
            {
                s_State = NativeRasterState.Missing;
                s_Message = "GRRPNative.dll was not found";
                return;
            }
            catch (EntryPointNotFoundException)
            {
                s_State = NativeRasterState.VersionMismatch;
                s_Message = "GRRPNative.dll is outdated";
                return;
            }

            if (s_State == NativeRasterState.Ready)
            {
                s_Packets = (NativeRasterPacket*)UnsafeUtility.Malloc(sizeof(NativeRasterPacket) * kPacketSlots, 16, Unity.Collections.Allocator.Persistent);
                UnsafeUtility.MemClear(s_Packets, sizeof(NativeRasterPacket) * kPacketSlots);
            }
        }

        public static void RefreshStatus()
        {
            if (s_EventFunc == IntPtr.Zero)
                return;
            if (GRRP_GetStatus(out NativeStatus status) == 0)
                return;
            s_State = (NativeRasterState)status.state;
            s_Capabilities = status.capabilities;
            s_Message = Marshal.PtrToStringAnsi((IntPtr)status.message) ?? string.Empty;
        }

        public static void GetCounters(out uint recorded, out uint skipped, out uint errors)
        {
            recorded = skipped = errors = 0;
            if (s_EventFunc == IntPtr.Zero || GRRP_GetStatus(out NativeStatus status) == 0)
                return;
            recorded = status.recorded;
            skipped = status.skipped;
            errors = status.errors;
        }

        internal static NativePackedRasterPacket* AllocateSoftwarePacket()
        {
            if (s_SoftwarePackets == null)
                s_SoftwarePackets = (NativePackedRasterPacket*)UnsafeUtility.Malloc(
                    sizeof(NativePackedRasterPacket) * kPacketSlots, 16, Unity.Collections.Allocator.Persistent);

            var packet = s_SoftwarePackets + s_SoftwarePacketHead;
            s_SoftwarePacketHead = (s_SoftwarePacketHead + 1) % kPacketSlots;
            UnsafeUtility.MemClear(packet, sizeof(NativePackedRasterPacket));
            packet->compute.magic = kSoftwarePacketMagic;
            return packet;
        }

        internal static void IssueSoftwareRaster(CommandBuffer cmd, NativePackedRasterPacket* packet,
            in NativeRasterCall merge, NativeBindingSource[] bindings)
        {
            FillRasterPacket(&packet->merge, merge, bindings);
            cmd.IssuePluginEventAndDataWithFlags(s_EventFunc, kEventSoftwareRaster,
                CustomMarkerCallbackFlags.CustomMarkerCallbackForceInvalidateStateTracking, (IntPtr)packet);
        }

        public static void IssueRaster(CommandBuffer cmd, in NativeRasterCall call, NativeBindingSource[] bindings)
        {
            if (!IsReady || s_Packets == null || (call.depthTarget == IntPtr.Zero && !call.virtualShadow))
                return;

            NativeRasterPacket* packet = s_Packets + s_PacketHead;
            s_PacketHead = (s_PacketHead + 1) % kPacketSlots;
            UnsafeUtility.MemClear(packet, sizeof(NativeRasterPacket));
            FillRasterPacket(packet, call, bindings);

            // The raster binds the plugin descriptor heap and pipeline state, so Unity must rebind its
            // own before the next draw or dispatch.
            cmd.IssuePluginEventAndDataWithFlags(s_EventFunc, kEventRaster, CustomMarkerCallbackFlags.CustomMarkerCallbackForceInvalidateStateTracking, (IntPtr)packet);
        }

        static void FillRasterPacket(NativeRasterPacket* packet, in NativeRasterCall call, NativeBindingSource[] bindings)
        {
            packet->magic = PacketMagic;
            packet->version = kVersion;
            packet->flags = (call.clearColor ? 1u : 0u) | (call.clearDepth ? 2u : 0u) | (call.depthOnly ? 4u : 0u) | (call.virtualShadow ? 8u : 0u) | (call.overdraw ? 16u : 0u) | (call.softwareMerge ? 32u : 0u) |
                (call.packedSoftwareMerge ? 64u : 0u);
            packet->listMask = call.listMask;
            packet->colorTarget = call.depthOnly ? IntPtr.Zero : call.colorTarget;
            packet->depthTarget = call.depthTarget;
            packet->constants = call.constants;
            packet->constantsOffset = (uint)call.constantsOffset;
            packet->constantsSize = (uint)call.constantsSize;
            packet->args = call.args;
            packet->argsOffset = (uint)call.argsOffset;
            packet->viewport[0] = call.viewport.x;
            packet->viewport[1] = call.viewport.y;
            packet->viewport[2] = call.viewport.width;
            packet->viewport[3] = call.viewport.height;
            packet->clearDepth = 0f;
            packet->restoreViewport[0] = call.restoreViewport.x;
            packet->restoreViewport[1] = call.restoreViewport.y;
            packet->restoreViewport[2] = call.restoreViewport.width;
            packet->restoreViewport[3] = call.restoreViewport.height;

            var dst = (NativeResourceBinding*)packet->bindings;
            int count = Math.Min(bindings.Length, BindingCount);
            for (int i = 0; i < count; i++)
            {
                dst[i].resource = bindings[i].NativePointer;
                dst[i].count = bindings[i].count;
                dst[i].stride = bindings[i].stride;
            }

        }
    }

    public struct NativeBindingSource
    {
        public IntPtr NativePointer;
        public uint count;
        public uint stride;

        public static NativeBindingSource Buffer(GraphicsBuffer buffer)
        {
            if (buffer == null)
                return default;
            return new NativeBindingSource { NativePointer = buffer.GetNativeBufferPtr(), count = (uint)buffer.count, stride = (uint)buffer.stride };
        }

        public static NativeBindingSource Raw(GraphicsBuffer buffer)
        {
            if (buffer == null)
                return default;
            return new NativeBindingSource { NativePointer = buffer.GetNativeBufferPtr(), count = (uint)(buffer.count * buffer.stride / 4), stride = 0 };
        }

        public static NativeBindingSource Texture(Texture texture)
        {
            if (texture == null)
                return default;
            return new NativeBindingSource { NativePointer = texture.GetNativeTexturePtr() };
        }
    }
}
