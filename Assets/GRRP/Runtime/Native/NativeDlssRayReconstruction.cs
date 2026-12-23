using System;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum DlssRRState : int
    {
        Uninitialized = 0,
        Ready = 1,
        Unavailable = 2,
        Error = -1,
        MissingPlugin = -100,
        VersionMismatch = -101
    }

    [Flags]
    public enum DlssRRSdkFlags : uint
    {
        None = 0,
        Compiled = 1u << 0,
        InterposerFound = 1u << 1,
        DlssRRFound = 1u << 2,
        FeatureSupported = 1u << 3
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeDlssRRStatusRaw
    {
        public int state;
        public uint sdkFlags;
        public uint activeViewportCount;
        public int lastErrorCode;
        public fixed byte message[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeDlssRROptimalSettings
    {
        public uint renderWidth;
        public uint renderHeight;
        public uint minWidth;
        public uint minHeight;
        public uint maxWidth;
        public uint maxHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeDlssRRPacket
    {
        public uint magic;
        public uint viewportId;
        public uint frameIndex;
        public uint mode;
        public uint preset;
        public uint flags;
        public uint inputWidth;
        public uint inputHeight;
        public uint outputWidth;
        public uint outputHeight;
        public uint reserved0;
        public uint reserved1;
        public IntPtr colorInput;
        public IntPtr colorOutput;
        public IntPtr depthResource;
        public IntPtr motionVectors;
        public IntPtr diffuseAlbedo;
        public IntPtr specularAlbedo;
        public IntPtr normalRoughness;
        public IntPtr specularHitDistance;
        public float jitterX;
        public float jitterY;
        public float motionScaleX;
        public float motionScaleY;
        public float cameraNear;
        public float cameraFar;
        public float cameraFovY;
        public float cameraAspect;
        public fixed float cameraPos[3];
        public float pad0;
        public fixed float cameraUp[3];
        public float pad1;
        public fixed float cameraRight[3];
        public float pad2;
        public fixed float cameraFwd[3];
        public float pad3;
        public fixed float viewToClip[16];
        public fixed float clipToCameraView[16];
        public fixed float clipToPrevClip[16];
        public fixed float prevClipToClip[16];
        public fixed float worldToCameraView[16];
        public fixed float cameraViewToWorld[16];
    }

    public struct DlssRRStatus
    {
        public DlssRRState State;
        public DlssRRSdkFlags SdkFlags;
        public uint ActiveViewportCount;
        public int LastErrorCode;
        public string Message;
    }

    public static unsafe class NativeDlssRayReconstruction
    {
        const int kEventEvaluate = 0x47520004;
        const int kEventReleaseViewport = 0x47520005;
        const uint kPacketMagic = 0x47525244u;
        const uint kFlagReset = 1u << 0;
        const uint kFlagDepthInverted = 1u << 1;
        const uint kFlagDepthIsRenderBuffer = 1u << 3;
        const uint kFlagOrthographic = 1u << 4;
        const string kLibrary = "GRRPNative";

        [DllImport(kLibrary)] static extern IntPtr GRRP_GetRenderEventFunc();
        [DllImport(kLibrary)] static extern int GRRP_DlssRR_GetStatus(out NativeDlssRRStatusRaw status);
        [DllImport(kLibrary)] static extern int GRRP_DlssRR_GetOptimalSettings(uint outputWidth, uint outputHeight, uint mode, out NativeDlssRROptimalSettings settings);
        [DllImport(kLibrary)] static extern int GRRP_DlssRR_GetPacketSize();
        [DllImport(kLibrary)] static extern uint GRRP_DlssRR_AllocateViewport();
        [DllImport(kLibrary)] static extern IntPtr GRRP_DlssRR_AcquirePacketSlot();
        [DllImport(kLibrary)] static extern void GRRP_DlssRR_ReleaseAllViewports();

        static IntPtr s_EventFunc;
        static bool s_Probed;
        static bool s_Available;
        static bool s_QuittingHooked;
        static string s_ProbeError = string.Empty;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void InitializeRuntime()
        {
            if (!s_QuittingHooked)
            {
                s_QuittingHooked = true;
                Application.quitting += OnApplicationQuitting;
            }
        }

        static void OnApplicationQuitting()
        {
            ReleaseAllViewports(flushRenderThread: false);
        }

        public static uint AllocateViewportId()
        {
            if (!EnsureProbed())
                return 0u;
            return GRRP_DlssRR_AllocateViewport();
        }

        static bool EnsureProbed()
        {
            if (s_Probed)
                return s_Available;
            s_Probed = true;

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || SystemInfo.graphicsDeviceVendorID != 0x10de)
            {
                s_ProbeError = "DLSS Ray Reconstruction requires an NVIDIA RTX GPU on Direct3D 12.";
                return false;
            }

            try
            {
                int nativeSize = GRRP_DlssRR_GetPacketSize();
                int managedSize = sizeof(NativeDlssRRPacket);
                if (nativeSize != managedSize)
                {
                    s_ProbeError = $"GRRPNative DLSS-RR packet size mismatch (native={nativeSize}, managed={managedSize}). Rebuild GRRPNative.dll via Native~/Build.ps1.";
                    return false;
                }
                s_EventFunc = GRRP_GetRenderEventFunc();
                if (s_EventFunc == IntPtr.Zero)
                {
                    s_ProbeError = "GRRPNative render event function is unavailable.";
                    return false;
                }
                if (GRRP_DlssRR_AcquirePacketSlot() == IntPtr.Zero)
                {
                    s_ProbeError = "GRRPNative DLSS-RR packet ring is unavailable.";
                    return false;
                }
                s_Available = true;
            }
            catch (DllNotFoundException)
            {
                s_ProbeError = "GRRPNative.dll not found in Plugins/x86_64. Run Native~/Build.ps1 on Windows.";
            }
            catch (EntryPointNotFoundException)
            {
                s_ProbeError = "GRRPNative.dll is outdated for DLSS-RR. Run Native~/Build.ps1 on Windows and restart Unity.";
            }
            catch (Exception e)
            {
                s_ProbeError = e.Message;
            }
            return s_Available;
        }

        public static bool IsReady
        {
            get
            {
                if (!EnsureProbed())
                    return false;
                if (GRRP_DlssRR_GetStatus(out NativeDlssRRStatusRaw raw) == 0)
                    return false;
                return (DlssRRState)raw.state == DlssRRState.Ready;
            }
        }

        public static DlssRRStatus GetStatus()
        {
            if (!EnsureProbed())
            {
                return new DlssRRStatus
                {
                    State = DlssRRState.MissingPlugin,
                    Message = s_ProbeError
                };
            }

            if (GRRP_DlssRR_GetStatus(out NativeDlssRRStatusRaw raw) == 0)
            {
                return new DlssRRStatus
                {
                    State = DlssRRState.Error,
                    Message = "Failed to query native DLSS-RR status."
                };
            }

            return new DlssRRStatus
            {
                State = (DlssRRState)raw.state,
                SdkFlags = (DlssRRSdkFlags)raw.sdkFlags,
                ActiveViewportCount = raw.activeViewportCount,
                LastErrorCode = raw.lastErrorCode,
                Message = ReadNullTerminated(raw.message, 256)
            };
        }

        public static bool TryGetOptimalSettings(Vector2Int outputSize, ReconstructionQuality quality, out Vector2Int renderSize)
        {
            renderSize = outputSize;
            if (!EnsureProbed() || outputSize.x < 8 || outputSize.y < 8)
                return false;

            if (GRRP_DlssRR_GetOptimalSettings((uint)outputSize.x, (uint)outputSize.y, (uint)quality, out NativeDlssRROptimalSettings settings) == 0)
                return false;

            if (settings.renderWidth < 8 || settings.renderHeight < 8)
                return false;

            renderSize = new Vector2Int((int)settings.renderWidth, (int)settings.renderHeight);
            return true;
        }

        public static bool Submit(
            CommandBuffer cmd,
            uint viewportId,
            Camera camera,
            ReconstructionQuality mode,
            DLSSRRPreset preset,
            RenderTexture colorInput,
            RenderTexture colorOutput,
            RenderTexture depth,
            RenderTexture motionVectors,
            RenderTexture diffuseAlbedo,
            RenderTexture specularAlbedo,
            RenderTexture normalRoughness,
            RenderTexture specularHitDistance,
            in Matrix4x4 view,
            in Matrix4x4 projection,
            in Matrix4x4 nonJitteredViewProj,
            in Matrix4x4 prevViewProj,
            Vector2 jitterPixels,
            uint frameIndex,
            bool reset)
        {
            if (!EnsureProbed() || viewportId == 0u)
                return false;
            if (colorInput == null || colorOutput == null || depth == null || motionVectors == null ||
                diffuseAlbedo == null || specularAlbedo == null || normalRoughness == null)
                return false;
            if (!colorInput.IsCreated() || !colorOutput.IsCreated() || !depth.IsCreated() || !motionVectors.IsCreated() ||
                !diffuseAlbedo.IsCreated() || !specularAlbedo.IsCreated() || !normalRoughness.IsCreated())
                return false;

            IntPtr colorInPtr = colorInput.GetNativeTexturePtr();
            IntPtr colorOutPtr = colorOutput.GetNativeTexturePtr();
            IntPtr depthPtr = depth.depthBuffer.GetNativeRenderBufferPtr();
            IntPtr motionPtr = motionVectors.GetNativeTexturePtr();
            IntPtr diffusePtr = diffuseAlbedo.GetNativeTexturePtr();
            IntPtr specularPtr = specularAlbedo.GetNativeTexturePtr();
            IntPtr normalRoughPtr = normalRoughness.GetNativeTexturePtr();
            IntPtr specHitPtr = specularHitDistance != null && specularHitDistance.IsCreated()
                ? specularHitDistance.GetNativeTexturePtr()
                : IntPtr.Zero;

            if (colorInPtr == IntPtr.Zero || colorOutPtr == IntPtr.Zero || depthPtr == IntPtr.Zero ||
                motionPtr == IntPtr.Zero || diffusePtr == IntPtr.Zero || specularPtr == IntPtr.Zero || normalRoughPtr == IntPtr.Zero)
                return false;

            NativeDlssRRPacket* slot = (NativeDlssRRPacket*)GRRP_DlssRR_AcquirePacketSlot();
            if (slot == null)
                return false;

            UnsafeUtility.MemClear(slot, sizeof(NativeDlssRRPacket));
            slot->magic = kPacketMagic;
            slot->viewportId = viewportId;
            slot->frameIndex = frameIndex;
            slot->mode = (uint)mode;
            slot->preset = (uint)preset;

            uint flags = kFlagDepthIsRenderBuffer;
            if (reset)
                flags |= kFlagReset;
            if (SystemInfo.usesReversedZBuffer)
                flags |= kFlagDepthInverted;
            if (camera.orthographic)
                flags |= kFlagOrthographic;
            slot->flags = flags;

            slot->inputWidth = (uint)colorInput.width;
            slot->inputHeight = (uint)colorInput.height;
            slot->outputWidth = (uint)colorOutput.width;
            slot->outputHeight = (uint)colorOutput.height;

            slot->colorInput = colorInPtr;
            slot->colorOutput = colorOutPtr;
            slot->depthResource = depthPtr;
            slot->motionVectors = motionPtr;
            slot->diffuseAlbedo = diffusePtr;
            slot->specularAlbedo = specularPtr;
            slot->normalRoughness = normalRoughPtr;
            slot->specularHitDistance = specHitPtr;

            slot->jitterX = jitterPixels.x;
            slot->jitterY = jitterPixels.y;
            // _GRRPPreparedVelocity stores unjittered (current - previous) UV in [-1, 1];
            // Streamline expects (previous - current) in [-1, 1].
            slot->motionScaleX = -1f;
            slot->motionScaleY = -1f;

            float near = Mathf.Max(0.001f, camera.nearClipPlane);
            float far = Mathf.Max(near + 0.01f, camera.farClipPlane);
            slot->cameraNear = near;
            slot->cameraFar = far;
            slot->cameraFovY = camera.orthographic
                ? 0.01f
                : Mathf.Clamp(2f * Mathf.Atan(1f / Mathf.Max(0.001f, Mathf.Abs(projection.m11))), 0.01f, Mathf.PI - 0.01f);
            slot->cameraAspect = (float)colorOutput.width / Mathf.Max(1f, colorOutput.height);

            Transform t = camera.transform;
            Vector3 pos = t.position;
            Vector3 up = t.up;
            Vector3 right = t.right;
            Vector3 fwd = t.forward;
            slot->cameraPos[0] = pos.x; slot->cameraPos[1] = pos.y; slot->cameraPos[2] = pos.z;
            slot->cameraUp[0] = up.x; slot->cameraUp[1] = up.y; slot->cameraUp[2] = up.z;
            slot->cameraRight[0] = right.x; slot->cameraRight[1] = right.y; slot->cameraRight[2] = right.z;
            slot->cameraFwd[0] = fwd.x; slot->cameraFwd[1] = fwd.y; slot->cameraFwd[2] = fwd.z;

            Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(projection, true);
            Matrix4x4 clipToCameraView = gpuProj.inverse;
            Matrix4x4 cameraViewToWorld = view.inverse;
            if (!IsFiniteMatrix(gpuProj) || !IsFiniteMatrix(clipToCameraView) ||
                !IsFiniteMatrix(view) || !IsFiniteMatrix(cameraViewToWorld))
                return false;

            Matrix4x4 clipToPrev = Matrix4x4.identity;
            Matrix4x4 prevClipToClip = Matrix4x4.identity;
            if (!reset)
            {
                Matrix4x4 invCur = nonJitteredViewProj.inverse;
                Matrix4x4 invPrev = prevViewProj.inverse;
                Matrix4x4 c2p = prevViewProj * invCur;
                Matrix4x4 p2c = nonJitteredViewProj * invPrev;
                if (IsFiniteMatrix(c2p) && IsFiniteMatrix(p2c))
                {
                    clipToPrev = c2p;
                    prevClipToClip = p2c;
                }
            }

            WriteRowMajorMatrix(slot->viewToClip, gpuProj);
            WriteRowMajorMatrix(slot->clipToCameraView, clipToCameraView);
            WriteRowMajorMatrix(slot->clipToPrevClip, clipToPrev);
            WriteRowMajorMatrix(slot->prevClipToClip, prevClipToClip);
            WriteRowMajorMatrix(slot->worldToCameraView, view);
            WriteRowMajorMatrix(slot->cameraViewToWorld, cameraViewToWorld);

            // NGX modifies D3D12 compute root signatures and descriptor heaps, so force Unity to
            // rebind its state tracking before subsequent passes.
            cmd.IssuePluginEventAndDataWithFlags(
                s_EventFunc,
                kEventEvaluate,
                CustomMarkerCallbackFlags.CustomMarkerCallbackForceInvalidateStateTracking,
                (IntPtr)slot);
            return true;
        }

        public static void ReleaseViewport(CommandBuffer cmd, uint viewportId)
        {
            if (!s_Available || s_EventFunc == IntPtr.Zero || viewportId == 0u || cmd == null)
                return;
            cmd.IssuePluginEventAndData(s_EventFunc, kEventReleaseViewport, (IntPtr)viewportId);
        }

        public static void ReleaseAllViewports(bool flushRenderThread = false)
        {
            if (!s_Available)
                return;
            try
            {
                GRRP_DlssRR_ReleaseAllViewports();
                if (flushRenderThread && s_EventFunc != IntPtr.Zero)
                {
                    CommandBuffer cmd = CommandBufferPool.Get();
                    cmd.IssuePluginEventAndData(s_EventFunc, kEventReleaseViewport, IntPtr.Zero);
                    Graphics.ExecuteCommandBuffer(cmd);
                    CommandBufferPool.Release(cmd);
                }
            }
            catch (Exception)
            {
            }
        }

        // Streamline uses row-vector matrices (v_out = v_in * M), so Unity column-vector
        // Matrix4x4 values are transposed into row-major order.
        static bool IsFiniteMatrix(in Matrix4x4 m)
        {
            return float.IsFinite(m.m00) && float.IsFinite(m.m01) && float.IsFinite(m.m02) && float.IsFinite(m.m03) &&
                float.IsFinite(m.m10) && float.IsFinite(m.m11) && float.IsFinite(m.m12) && float.IsFinite(m.m13) &&
                float.IsFinite(m.m20) && float.IsFinite(m.m21) && float.IsFinite(m.m22) && float.IsFinite(m.m23) &&
                float.IsFinite(m.m30) && float.IsFinite(m.m31) && float.IsFinite(m.m32) && float.IsFinite(m.m33);
        }

        static void WriteRowMajorMatrix(float* dst, in Matrix4x4 m)
        {
            dst[0] = m.m00; dst[1] = m.m10; dst[2] = m.m20; dst[3] = m.m30;
            dst[4] = m.m01; dst[5] = m.m11; dst[6] = m.m21; dst[7] = m.m31;
            dst[8] = m.m02; dst[9] = m.m12; dst[10] = m.m22; dst[11] = m.m32;
            dst[12] = m.m03; dst[13] = m.m13; dst[14] = m.m23; dst[15] = m.m33;
        }

        static string ReadNullTerminated(byte* buffer, int capacity)
        {
            int length = 0;
            while (length < capacity && buffer[length] != 0)
                length++;
            return length > 0 ? Encoding.UTF8.GetString(buffer, length) : string.Empty;
        }
    }
}
