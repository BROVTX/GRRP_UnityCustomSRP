using System;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum FrameGenBackend : uint
    {
        Off = 0,
        FSR3 = 1,
        DLSSG = 2
    }

    public enum FrameGenState : int
    {
        Closed = 0,
        Ready = 1,
        Fallback = 2,
        Error = -1,
        Missing = -100,
        VersionMismatch = -101
    }

    [Flags]
    public enum FrameGenSdkFlags : uint
    {
        None = 0,
        FsrCompiled = 1u << 0,
        FsrDllLoaded = 1u << 1,
        DlssCompiled = 1u << 2,
        DlssDllLoaded = 1u << 3
    }

    [Flags]
    public enum FrameGenStatusFlags : uint
    {
        None = 0,
        Fullscreen = 1u << 0,
        Focused = 1u << 1,
        CursorLocked = 1u << 2
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeFrameGenConfig
    {
        public uint width;
        public uint height;
        public uint backend;
        public uint dlssMultiFrame;
        public uint vsync;
        public uint topmost;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeFrameGenPacket
    {
        public uint magic;
        public uint frameIndex;
        public uint colorWidth;
        public uint colorHeight;
        public uint depthWidth;
        public uint depthHeight;
        public uint flags;
        public uint reserved;
        public IntPtr colorResource;
        public IntPtr depthResource;
        public IntPtr motionResource;
        public float jitterX;
        public float jitterY;
        public float motionScaleX;
        public float motionScaleY;
        public float deltaTimeMs;
        public float cameraNear;
        public float cameraFar;
        public float cameraFovY;
        public fixed float cameraPos[3];
        public fixed float cameraUp[3];
        public fixed float cameraRight[3];
        public fixed float cameraFwd[3];
        public fixed float viewToClip[16];
        public fixed float clipToPrevClip[16];
        public fixed float prevClipToClip[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct NativeFrameGenStatusRaw
    {
        public int state;
        public uint isOpen;
        public uint activeBackend;
        public uint requestedBackend;
        public uint width;
        public uint height;
        public uint sdkFlags;
        public uint statusFlags;
        public float realFps;
        public float presentedFps;
        public ulong presentedFrames;
        public fixed byte message[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeFrameGenInputState
    {
        public uint focused;
        public uint cursorLocked;
        public uint requestFocus;
    }

    public struct FrameGenStatus
    {
        public FrameGenState State;
        public bool IsOpen;
        public FrameGenBackend ActiveBackend;
        public FrameGenBackend RequestedBackend;
        public int Width;
        public int Height;
        public FrameGenSdkFlags SdkFlags;
        public FrameGenStatusFlags StatusFlags;
        public bool IsFullscreen;
        public bool IsFocused;
        public bool IsCursorLocked;
        public float RealFps;
        public float PresentedFps;
        public ulong PresentedFrames;
        public string Message;
    }

    public static unsafe class NativeFrameGen
    {
        const int kEventFrameGen = 0x47520003;
        const uint kPacketMagic = 0x47465247u;
        const uint kFlagReset = 1u << 0;
        const uint kFlagDepthInverted = 1u << 1;
        const int kPacketSlots = 16;
        const string kLibrary = "GRRPNative";

        [DllImport(kLibrary)] static extern IntPtr GRRP_GetRenderEventFunc();
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_Open(ref NativeFrameGenConfig config);
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_OpenEmbedded(IntPtr parentHwnd, ref NativeFrameGenConfig config);
        [DllImport(kLibrary)] static extern void GRRP_FrameGen_SyncEmbeddedBounds();
        [DllImport(kLibrary)] static extern void GRRP_FrameGen_Close();
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_Configure(ref NativeFrameGenConfig config);
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_GetStatus(out NativeFrameGenStatusRaw status);
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_GetPacketSize();
        [DllImport(kLibrary)] static extern void GRRP_FrameGen_SetInputOptions(int forwardInput, int wantCursorLock);
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_PollInput(out NativeFrameGenInputState state);
        [DllImport(kLibrary)] static extern void GRRP_FrameGen_ToggleFullscreen();
        [DllImport(kLibrary)] static extern int GRRP_FrameGen_DrainRawInput(
            uint* headerOffsets,
            uint* dataOffsets,
            uint maxEvents,
            byte* rawData,
            uint maxDataBytes,
            out uint outEventCount,
            out uint outDataSize);

        static IntPtr s_EventFunc;
        static NativeFrameGenPacket* s_Packets;
        static int s_PacketHead;
        static bool s_Probed;
        static bool s_Available;
        static bool s_HasExtendedInput;
        static bool s_HasEmbeddedApi;
        static string s_ProbeError = string.Empty;
        static bool s_OpenCached;
        static bool s_IsEmbedded;
        static int s_RequestedWidth = 1920;
        static int s_RequestedHeight = 1080;
        static int s_ActiveWidth = 1920;
        static int s_ActiveHeight = 1080;
        static FrameGenBackend s_RequestedBackend = FrameGenBackend.Off;
        static bool s_IsFullscreen;
        static bool s_IsFocused;
        static bool s_IsCursorLocked;
        const int kMaxRawEvents = 512;
        const int kMaxRawBytes = 65536;

        static int s_LastInputPumpFrame = -1;
        static bool s_OverrodeRunInBackground;
        static bool s_SavedRunInBackground;
        static bool s_RawInputForwardUnsupported;
        static readonly uint[] s_RawHeaderOffsets = new uint[kMaxRawEvents];
        static readonly uint[] s_RawDataOffsets = new uint[kMaxRawEvents];
        static readonly byte[] s_RawDataBytes = new byte[kMaxRawBytes];
        static bool s_QuittingHooked;
        static FrameGenBackend s_PlayerLastBackend = FrameGenBackend.Off;
        static int s_PlayerLastDlssMulti = 1;
        static bool s_PlayerLastVsync;
        static string s_LastLoggedStatus = string.Empty;

#if !UNITY_EDITOR && UNITY_STANDALONE_WIN
        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, StringBuilder className, int maxCount);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
        static IntPtr s_PlayerHwnd;
        static uint s_SearchPid;
        static readonly StringBuilder s_ClassNameBuffer = new StringBuilder(64);
        static readonly EnumWindowsProc s_EnumWindowsCallback = OnEnumPlayerWindow;

        [AOT.MonoPInvokeCallback(typeof(EnumWindowsProc))]
        static bool OnEnumPlayerWindow(IntPtr hwnd, IntPtr lParam)
        {
            GetWindowThreadProcessId(hwnd, out uint wPid);
            if (wPid != s_SearchPid)
                return true;
            s_ClassNameBuffer.Clear();
            if (GetClassNameW(hwnd, s_ClassNameBuffer, s_ClassNameBuffer.Capacity) > 0 && s_ClassNameBuffer.ToString() == "UnityWndClass")
            {
                s_PlayerHwnd = hwnd;
                return false;
            }
            return true;
        }
#endif

        public static Action FocusGameViewCallback;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void InitializePlayerRuntime()
        {
            if (!s_QuittingHooked)
            {
                s_QuittingHooked = true;
                Application.quitting += Close;
            }
        }

#if !UNITY_EDITOR && UNITY_STANDALONE_WIN
        static IntPtr FindPlayerWindow()
        {
            if (s_PlayerHwnd != IntPtr.Zero && IsWindow(s_PlayerHwnd))
                return s_PlayerHwnd;
            s_PlayerHwnd = IntPtr.Zero;
            s_SearchPid = GetCurrentProcessId();
            EnumWindows(s_EnumWindowsCallback, IntPtr.Zero);
            return s_PlayerHwnd;
        }
#endif

        public static void EnsureInitialized() => EnsureProbed();

        public static void SyncPlayer(FrameGenSettings settings, int pixelWidth, int pixelHeight)
        {
#if !UNITY_EDITOR && UNITY_STANDALONE_WIN
            if (!Application.isPlaying)
                return;

            if (!s_QuittingHooked)
            {
                s_QuittingHooked = true;
                Application.quitting += Close;
            }

            bool wantOpen = settings != null && settings.enableInBuild && settings.backend != FrameGenBackend.Off;
            if (!wantOpen)
            {
                s_PlayerLastBackend = FrameGenBackend.Off;
                if (IsOpen)
                    Close();
                return;
            }

            int w = Mathf.Clamp(pixelWidth >= 320 ? pixelWidth : Screen.width, 320, 7680) & ~1;
            int h = Mathf.Clamp(pixelHeight >= 320 ? pixelHeight : Screen.height, 320, 7680) & ~1;

            if (Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen)
                Screen.fullScreenMode = FullScreenMode.FullScreenWindow;

            if (!IsOpen)
            {
                if (!IsAvailable || !s_HasEmbeddedApi)
                    return;
                IntPtr parentHwnd = FindPlayerWindow();
                if (parentHwnd == IntPtr.Zero)
                    return;
                if (OpenEmbedded(parentHwnd, w, h, settings.backend, settings.dlssMultiFrame, settings.vsync))
                {
                    s_PlayerLastBackend = settings.backend;
                    s_PlayerLastDlssMulti = settings.dlssMultiFrame;
                    s_PlayerLastVsync = settings.vsync;
                    LogPlayerStatus();
                }
                return;
            }

            SyncEmbeddedBounds();
            LogPlayerStatus();

            bool configChanged = settings.backend != s_PlayerLastBackend
                || settings.dlssMultiFrame != s_PlayerLastDlssMulti
                || settings.vsync != s_PlayerLastVsync;
            if (configChanged)
            {
                Configure(w, h, settings.backend, settings.dlssMultiFrame, settings.vsync, false);
                s_PlayerLastBackend = settings.backend;
                s_PlayerLastDlssMulti = settings.dlssMultiFrame;
                s_PlayerLastVsync = settings.vsync;
            }
#else
            _ = settings;
            _ = pixelWidth;
            _ = pixelHeight;
#endif
        }

        public static bool IsAvailable
        {
            get
            {
                EnsureProbed();
                return s_Available;
            }
        }

        public static bool IsOpen
        {
            get
            {
                if (!s_Available)
                    return false;
                if (!s_OpenCached)
                    return false;
                if (GRRP_FrameGen_GetStatus(out NativeFrameGenStatusRaw raw) != 0)
                {
                    s_OpenCached = raw.isOpen != 0;
                    if (raw.width >= 320)
                        s_ActiveWidth = (int)raw.width;
                    if (raw.height >= 320)
                        s_ActiveHeight = (int)raw.height;
                    var flags = (FrameGenStatusFlags)raw.statusFlags;
                    s_IsFullscreen = (flags & FrameGenStatusFlags.Fullscreen) != 0;
                    s_IsFocused = (flags & FrameGenStatusFlags.Focused) != 0;
                    s_IsCursorLocked = (flags & FrameGenStatusFlags.CursorLocked) != 0;
                }
                if (!s_OpenCached)
                {
                    s_IsEmbedded = false;
                    RestoreRunInBackground();
                }
                return s_OpenCached;
            }
        }

        public static int RequestedWidth => s_RequestedWidth;
        public static int RequestedHeight => s_RequestedHeight;
        public static int ActiveWidth => s_ActiveWidth >= 320 ? s_ActiveWidth : s_RequestedWidth;
        public static int ActiveHeight => s_ActiveHeight >= 320 ? s_ActiveHeight : s_RequestedHeight;
        public static FrameGenBackend RequestedBackend => s_RequestedBackend;
        public static bool IsFullscreen => s_IsFullscreen;
        public static bool IsFocused => s_IsFocused;
        public static bool IsCursorLocked => s_IsCursorLocked;
        public static bool IsEmbedded => s_IsEmbedded;

        static void EnsureProbed()
        {
            if (s_Probed)
                return;
            s_Probed = true;

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
            {
                s_Available = false;
                s_ProbeError = "Frame Generation preview requires Direct3D 12";
                return;
            }

            try
            {
                int nativeSize = GRRP_FrameGen_GetPacketSize();
                if (nativeSize != sizeof(NativeFrameGenPacket))
                {
                    s_Available = false;
                    s_ProbeError = $"GRRPNative.dll packet mismatch ({nativeSize} != {sizeof(NativeFrameGenPacket)}); run Native~/Build.ps1 and restart Unity";
                    return;
                }
                s_EventFunc = GRRP_GetRenderEventFunc();
                if (s_EventFunc == IntPtr.Zero)
                {
                    s_Available = false;
                    s_ProbeError = "GRRPNative.dll render event function is unavailable";
                    return;
                }
                s_Packets = (NativeFrameGenPacket*)UnsafeUtility.Malloc(
                    sizeof(NativeFrameGenPacket) * kPacketSlots, 16, Allocator.Persistent);
                UnsafeUtility.MemClear(s_Packets, sizeof(NativeFrameGenPacket) * kPacketSlots);
                s_Available = true;
                s_HasExtendedInput = true;
                s_HasEmbeddedApi = true;
                s_ProbeError = string.Empty;
            }
            catch (DllNotFoundException)
            {
                s_Available = false;
                s_ProbeError = "GRRPNative.dll not found; run Native~/Build.ps1";
            }
            catch (EntryPointNotFoundException)
            {
                s_Available = false;
                s_ProbeError = "GRRPNative.dll is outdated (missing FrameGen exports); run Native~/Build.ps1 and restart Unity";
            }
        }

        public static bool Open(int width, int height, FrameGenBackend backend, int dlssMultiFrame, bool vsync, bool topmost)
        {
            EnsureProbed();
            if (!s_Available)
                return false;

            var config = new NativeFrameGenConfig
            {
                width = (uint)Mathf.Clamp(width, 320, 7680),
                height = (uint)Mathf.Clamp(height, 320, 7680),
                backend = (uint)backend,
                dlssMultiFrame = (uint)Mathf.Clamp(dlssMultiFrame, 1, 3),
                vsync = vsync ? 1u : 0u,
                topmost = topmost ? 1u : 0u
            };
            s_RequestedWidth = (int)(config.width & ~1u);
            s_RequestedHeight = (int)(config.height & ~1u);
            s_ActiveWidth = s_RequestedWidth;
            s_ActiveHeight = s_RequestedHeight;
            s_RequestedBackend = backend;
            bool opened = GRRP_FrameGen_Open(ref config) != 0;
            s_OpenCached = opened;
            if (opened)
                s_IsEmbedded = false;
            return opened;
        }

        static bool OpenEmbedded(IntPtr parentHwnd, int width, int height, FrameGenBackend backend, int dlssMultiFrame, bool vsync)
        {
            EnsureProbed();
            if (!s_Available || !s_HasEmbeddedApi || parentHwnd == IntPtr.Zero)
                return false;

            var config = new NativeFrameGenConfig
            {
                width = (uint)Mathf.Clamp(width, 320, 7680),
                height = (uint)Mathf.Clamp(height, 320, 7680),
                backend = (uint)backend,
                dlssMultiFrame = (uint)Mathf.Clamp(dlssMultiFrame, 1, 3),
                vsync = vsync ? 1u : 0u,
                topmost = 0u
            };
            s_RequestedWidth = (int)(config.width & ~1u);
            s_RequestedHeight = (int)(config.height & ~1u);
            s_ActiveWidth = s_RequestedWidth;
            s_ActiveHeight = s_RequestedHeight;
            s_RequestedBackend = backend;

            try
            {
                bool opened = GRRP_FrameGen_OpenEmbedded(parentHwnd, ref config) != 0;
                s_OpenCached = opened;
                s_IsEmbedded = opened;
                if (opened && GRRP_FrameGen_GetStatus(out NativeFrameGenStatusRaw raw) != 0)
                {
                    if (raw.width >= 320)
                        s_ActiveWidth = (int)raw.width;
                    if (raw.height >= 320)
                        s_ActiveHeight = (int)raw.height;
                }
                return opened;
            }
            catch (EntryPointNotFoundException)
            {
                s_HasEmbeddedApi = false;
                s_ProbeError = "GRRPNative.dll is outdated (missing embedded FrameGen exports); run Native~/Build.ps1";
                return false;
            }
        }

        static void SyncEmbeddedBounds()
        {
            if (!s_Available || !s_OpenCached || !s_IsEmbedded || !s_HasEmbeddedApi)
                return;
            try
            {
                GRRP_FrameGen_SyncEmbeddedBounds();
                if (GRRP_FrameGen_GetStatus(out NativeFrameGenStatusRaw raw) != 0)
                {
                    s_OpenCached = raw.isOpen != 0;
                    if (raw.width >= 320)
                        s_ActiveWidth = (int)raw.width;
                    if (raw.height >= 320)
                        s_ActiveHeight = (int)raw.height;
                }
            }
            catch (EntryPointNotFoundException)
            {
                s_HasEmbeddedApi = false;
            }
        }

        public static bool Configure(int width, int height, FrameGenBackend backend, int dlssMultiFrame, bool vsync, bool topmost)
        {
            EnsureProbed();
            if (!s_Available)
                return false;

            var config = new NativeFrameGenConfig
            {
                width = (uint)Mathf.Clamp(width, 320, 7680),
                height = (uint)Mathf.Clamp(height, 320, 7680),
                backend = (uint)backend,
                dlssMultiFrame = (uint)Mathf.Clamp(dlssMultiFrame, 1, 3),
                vsync = vsync ? 1u : 0u,
                topmost = topmost ? 1u : 0u
            };
            s_RequestedWidth = (int)(config.width & ~1u);
            s_RequestedHeight = (int)(config.height & ~1u);
            if (!s_IsFullscreen)
            {
                s_ActiveWidth = s_RequestedWidth;
                s_ActiveHeight = s_RequestedHeight;
            }
            s_RequestedBackend = backend;
            return GRRP_FrameGen_Configure(ref config) != 0;
        }

        public static void Close()
        {
            RestoreRunInBackground();
            s_IsFullscreen = false;
            s_IsFocused = false;
            s_IsCursorLocked = false;
            s_IsEmbedded = false;
            if (!s_Available)
            {
                s_OpenCached = false;
                return;
            }
            s_OpenCached = false;
            GRRP_FrameGen_Close();
        }

        public static void ToggleFullscreen()
        {
            if (!s_Available || !s_OpenCached || !s_HasExtendedInput)
                return;
            try
            {
                GRRP_FrameGen_ToggleFullscreen();
            }
            catch (EntryPointNotFoundException)
            {
                s_HasExtendedInput = false;
            }
        }

        public static void PumpInput(bool forwardInput)
        {
            if (s_LastInputPumpFrame == Time.frameCount)
                return;
            s_LastInputPumpFrame = Time.frameCount;

            if (!s_Available || !s_OpenCached)
            {
                RestoreRunInBackground();
                return;
            }

            if (Application.isPlaying)
            {
                if (!s_OverrodeRunInBackground)
                {
                    s_SavedRunInBackground = Application.runInBackground;
                    Application.runInBackground = true;
                    s_OverrodeRunInBackground = true;
                }
            }
            else
            {
                RestoreRunInBackground();
            }

            if (!s_HasExtendedInput)
                return;

            bool activeForward = forwardInput && Application.isPlaying;
            bool wantCursorLock = activeForward &&
                (Cursor.lockState == CursorLockMode.Locked || !Cursor.visible);
            try
            {
                GRRP_FrameGen_SetInputOptions(activeForward ? 1 : 0, wantCursorLock ? 1 : 0);
                if (GRRP_FrameGen_PollInput(out NativeFrameGenInputState state) == 0)
                    return;

                s_IsFocused = state.focused != 0;
                s_IsCursorLocked = state.cursorLocked != 0;

                if (activeForward)
                {
                    if (state.requestFocus != 0)
                        FocusGameViewCallback?.Invoke();
                    ForwardNativeRawInput();
                }
            }
            catch (EntryPointNotFoundException)
            {
                s_HasExtendedInput = false;
            }
        }

        static void ForwardNativeRawInput()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (s_RawInputForwardUnsupported)
                return;

            uint eventCount = 0;
            uint dataSize = 0;
            fixed (uint* headerPtr = s_RawHeaderOffsets)
            fixed (uint* dataPtr = s_RawDataOffsets)
            fixed (byte* rawPtr = s_RawDataBytes)
            {
                if (GRRP_FrameGen_DrainRawInput(
                    headerPtr, dataPtr, (uint)kMaxRawEvents,
                    rawPtr, (uint)kMaxRawBytes,
                    out eventCount, out dataSize) == 0)
                    return;

                if (eventCount == 0 || dataSize == 0)
                    return;

                try
                {
                    UnityEngine.Windows.Input.ForwardRawInput(headerPtr, dataPtr, eventCount, rawPtr, dataSize);
                }
                catch (NotSupportedException)
                {
                    s_RawInputForwardUnsupported = true;
                }
            }
#endif
        }

        static void LogPlayerStatus()
        {
            FrameGenStatus st = GetStatus();
            string summary = $"[GRRP FrameGen] state={st.State} open={st.IsOpen} embedded={s_IsEmbedded} active={st.ActiveBackend} req={st.RequestedBackend} size={st.Width}x{st.Height} mode={Screen.fullScreenMode} msg={st.Message}";
            if (summary != s_LastLoggedStatus)
            {
                s_LastLoggedStatus = summary;
                Debug.Log(summary);
            }
        }

        static void RestoreRunInBackground()
        {
            if (!s_OverrodeRunInBackground)
                return;
            Application.runInBackground = s_SavedRunInBackground;
            s_OverrodeRunInBackground = false;
        }

        public static FrameGenStatus GetStatus()
        {
            EnsureProbed();
            if (!s_Available)
            {
                return new FrameGenStatus
                {
                    State = FrameGenState.Missing,
                    IsOpen = false,
                    ActiveBackend = FrameGenBackend.Off,
                    RequestedBackend = s_RequestedBackend,
                    Width = s_RequestedWidth,
                    Height = s_RequestedHeight,
                    SdkFlags = FrameGenSdkFlags.None,
                    StatusFlags = FrameGenStatusFlags.None,
                    Message = s_ProbeError
                };
            }

            if (GRRP_FrameGen_GetStatus(out NativeFrameGenStatusRaw raw) == 0)
            {
                return new FrameGenStatus
                {
                    State = FrameGenState.Error,
                    Message = "Failed to query native FrameGen status"
                };
            }

            s_OpenCached = raw.isOpen != 0;
            if (raw.width >= 320)
                s_ActiveWidth = (int)raw.width;
            if (raw.height >= 320)
                s_ActiveHeight = (int)raw.height;
            var statusFlags = (FrameGenStatusFlags)raw.statusFlags;
            s_IsFullscreen = (statusFlags & FrameGenStatusFlags.Fullscreen) != 0;
            s_IsFocused = (statusFlags & FrameGenStatusFlags.Focused) != 0;
            s_IsCursorLocked = (statusFlags & FrameGenStatusFlags.CursorLocked) != 0;

            return new FrameGenStatus
            {
                State = (FrameGenState)raw.state,
                IsOpen = s_OpenCached,
                ActiveBackend = (FrameGenBackend)raw.activeBackend,
                RequestedBackend = (FrameGenBackend)raw.requestedBackend,
                Width = (int)raw.width,
                Height = (int)raw.height,
                SdkFlags = (FrameGenSdkFlags)raw.sdkFlags,
                StatusFlags = statusFlags,
                IsFullscreen = s_IsFullscreen,
                IsFocused = s_IsFocused,
                IsCursorLocked = s_IsCursorLocked,
                RealFps = raw.realFps,
                PresentedFps = raw.presentedFps,
                PresentedFrames = raw.presentedFrames,
                Message = ReadNullTerminated(raw.message, 256)
            };
        }

        public static void Submit(CommandBuffer cmd, Camera camera, RenderTexture color, RenderTexture depth,
            RenderTexture velocity, in Matrix4x4 projection, in Matrix4x4 nonJitteredViewProj,
            in Matrix4x4 prevViewProj, Vector2 jitterPixels, float deltaTimeSeconds, uint frameIndex, bool reset)
        {
            if (!s_Available || !s_OpenCached || s_Packets == null || color == null || !color.IsCreated())
                return;

            IntPtr colorPtr = color.GetNativeTexturePtr();
            if (colorPtr == IntPtr.Zero)
                return;

            IntPtr depthPtr = depth != null && depth.IsCreated() ? depth.GetNativeTexturePtr() : IntPtr.Zero;
            IntPtr motionPtr = velocity != null && velocity.IsCreated() ? velocity.GetNativeTexturePtr() : IntPtr.Zero;

            NativeFrameGenPacket* slot = s_Packets + (s_PacketHead++ % kPacketSlots);
            UnsafeUtility.MemClear(slot, sizeof(NativeFrameGenPacket));
            slot->magic = kPacketMagic;
            slot->frameIndex = frameIndex;
            slot->colorWidth = (uint)color.width;
            slot->colorHeight = (uint)color.height;
            slot->depthWidth = (uint)(depth != null ? depth.width : color.width);
            slot->depthHeight = (uint)(depth != null ? depth.height : color.height);

            uint flags = 0;
            if (reset)
                flags |= kFlagReset;
            if (SystemInfo.usesReversedZBuffer)
                flags |= kFlagDepthInverted;
            slot->flags = flags;

            slot->colorResource = colorPtr;
            slot->depthResource = depthPtr;
            slot->motionResource = motionPtr;
            slot->jitterX = jitterPixels.x;
            slot->jitterY = jitterPixels.y;
            slot->motionScaleX = (float)slot->depthWidth;
            slot->motionScaleY = (float)slot->depthHeight;
            slot->deltaTimeMs = Mathf.Max(0.1f, deltaTimeSeconds * 1000f);
            slot->cameraNear = SystemInfo.usesReversedZBuffer ? camera.farClipPlane : camera.nearClipPlane;
            slot->cameraFar = SystemInfo.usesReversedZBuffer ? camera.nearClipPlane : camera.farClipPlane;
            slot->cameraFovY = 2f * Mathf.Atan(1f / Mathf.Max(0.001f, Mathf.Abs(projection.m11)));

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
            Matrix4x4 invCur = nonJitteredViewProj.inverse;
            Matrix4x4 clipToPrev = prevViewProj * invCur;
            Matrix4x4 prevClipToClip = nonJitteredViewProj * prevViewProj.inverse;
            WriteMatrix(slot->viewToClip, gpuProj);
            WriteMatrix(slot->clipToPrevClip, clipToPrev);
            WriteMatrix(slot->prevClipToClip, prevClipToClip);

            cmd.IssuePluginEventAndData(s_EventFunc, kEventFrameGen, (IntPtr)slot);
        }

        static void WriteMatrix(float* dst, in Matrix4x4 m)
        {
            dst[0] = m.m00; dst[1] = m.m01; dst[2] = m.m02; dst[3] = m.m03;
            dst[4] = m.m10; dst[5] = m.m11; dst[6] = m.m12; dst[7] = m.m13;
            dst[8] = m.m20; dst[9] = m.m21; dst[10] = m.m22; dst[11] = m.m23;
            dst[12] = m.m30; dst[13] = m.m31; dst[14] = m.m32; dst[15] = m.m33;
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
