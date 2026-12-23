# GRRP — Unity Custom SRP

**English** | [Русский](README.ru.md)

A custom Scriptable Render Pipeline for Unity 6.3 (6000.3.19f1): GPU-driven geometry and cluster LOD, virtual shadows, SDF-GI, ray tracing (DXR / SER), DLSS and FSR 3.1 Frame Generation.

The repository ships only the pipeline package (`Assets/GRRP`), its default settings (`Assets/Settings`) and the prebuilt native library `GRRPNative.dll`. The native C++/HLSL sources are not published, and libraries that cannot be redistributed (DLSS/Streamline, FidelityFX) are fetched by a script.

## Requirements

- Unity **6000.3.19f1** (Unity 6.3), a fresh empty project (3D / Built-in template, the pipeline is swapped in)
- Package `com.unity.render-pipelines.core` **17.3.0** (pulls in Burst, Collections, Mathematics, GPUDriven)
- Windows 10/11 x64, a GPU with DirectX 12 support
- PowerShell 5.1+ and internet access — only for the initial third-party SDK download

## Installation

1. Clone the repository (or download the archive):

   ```bat
   git clone https://github.com/BROVTX/GRRP_UnityCustomSRP.git
   ```

2. Run `DownloadSDKs.bat` from the repository root (double-click or from a terminal).
   It downloads Streamline, FidelityFX, DXC and NVAPI into `Assets/GRRP/Native~/ThirdParty`
   and copies the runtime DLLs into `Assets/GRRP/Plugins/x86_64`.

3. Copy the `Assets/GRRP` and `Assets/Settings` folders into your Unity project's `Assets/`.

4. Wait for import and shader compilation. Assign the pipeline:
   - *Project Settings → Graphics → Scriptable Render Pipeline Settings* → `Assets/Settings/GRRP Asset.asset`
   - *Project Settings → Quality* (every level) → the same `GRRP Asset`
   - *Project Settings → Graphics → Default Volume Profile* → `Assets/Settings/GRRP Default Volume Profile.asset`

5. Scene: create a new scene; the camera and light get GRRP settings
   (*Add Component → GRRP*). Add a Volume with a GRRP profile if needed.

Sanity check: no console errors about `GRRPNative.dll`, GRRP settings show up on the camera and
lights, GRRP override components are available in the Volume.

## What `DownloadSDKs.bat` does

| SDK | Version | Downloaded to | Runtime DLLs copied to | Purpose |
|---|---|---|---|---|
| NVIDIA Streamline (DLSS SR/RR/FG, Reflex) | v2.14.16 | `Assets/GRRP/Native~/ThirdParty/Streamline` | `Assets/GRRP/Plugins/x86_64/sl.*.dll`, `nvngx_*.dll` | DLSS, DLSS Ray Reconstruction, DLSS Frame Generation, Reflex |
| AMD FidelityFX SDK (FSR 3.1) | v2.4.0 | `Assets/GRRP/Native~/ThirdParty/FidelityFX` | `Assets/GRRP/Plugins/x86_64/amd_fidelityfx_*.dll` | FSR 3.1 Frame Generation |
| Microsoft DirectXShaderCompiler | v1.10.2611 | `Assets/GRRP/Native~/ThirdParty/DXC` | — | HLSL kernel compilation (needed only to build the native part) |
| NVIDIA NVAPI | main | `Assets/GRRP/Native~/ThirdParty/NVAPI` | — | NVAPI Hardware SER (needed only to build the native part) |

Versions are pinned in `DownloadSDKs.ps1` and match the build of `GRRPNative.dll`.
Force a re-download: `DownloadSDKs.bat -Force`.

## Repository layout

```
Assets/
  GRRP/                     pipeline package
    Runtime/                C# runtime: render graph, components, post-processing, compute/shader resources
    Editor/                 inspectors, geometry bakers (clusters, SDF, RT), project setup
    CoreBridge/             pipeline-to-scene bridge
    Shaders/                Lit / LitSeparateMaps / Terrain / WindLit surfaces
    ShaderLibrary/          pipeline HLSL libraries
    Plugins/x86_64/         GRRPNative.dll (prebuilt) + .meta
    Tools~/GRRPBuilder.exe  mesh baker invoked by the editor
    Documentation~/         feature documentation
  Settings/                 default pipeline settings
    GRRP Asset.asset                RP asset (Scriptable Render Pipeline Settings)
    GRRP Default Volume Profile.asset  default Volume profile
    GRRP Terrain.mat                default terrain material (referenced by the RP asset)
DownloadSDKs.bat / .ps1     third-party SDK downloader
THIRD-PARTY-NOTICES.md      bundled and downloaded third-party licenses
```

## What is not in the repository

- `Assets/GRRP/Native~/` — native sources (`Source/*.cpp`, `Shaders/*.hlsl`, `CMakeLists.txt`,
  `Build.ps1`, `Build/` cache). `GRRPNative.dll` is shipped as a binary; its source is closed.
- `nvngx_*.dll`, `sl.*.dll`, `amd_fidelityfx_*.dll` — NVIDIA Streamline and AMD FidelityFX
  licenses do not allow redistribution; `DownloadSDKs.bat` fetches them.
- Project settings and scenes (`ProjectSettings/`, `Packages/`, `Assets/Scenes/`), demo content
  and heavy assets (models, NatureManufacture, `GRRPGenerated`, `GRRPTest`, `GRRPValidation`).
- Unity caches (`Library/`, `Temp/`, `Logs/`, `*.csproj`, `*.sln`) and archive backups.

## Documentation

- [SDF-GI](Assets/GRRP/Documentation~/SDF-GI.md)
- [Ray Tracing](Assets/GRRP/Documentation~/RayTracing.md)
- [Soft Shadows](Assets/GRRP/Documentation~/Soft-Shadows.md)
- [Local Lighting](Assets/GRRP/Documentation~/Local-Lighting.md)
- [Tessellation](Assets/GRRP/Documentation~/Tessellation.md)
- [Foliage, Raster, Wind](Assets/GRRP/Documentation~/Foliage-Raster-Wind.md)
- [Upscaling (DLSS / FSR)](Assets/GRRP/Documentation~/Upscaling.md)

## Third-party components

The repository uses FSR3Unity / FidelityFX (MIT, `LICENSE.md` and `NOTICE.md` live in
`Assets/GRRP/Runtime/ThirdParty/FidelityFX`) and meshoptimizer (MIT, compiled into
`GRRPBuilder.exe`). Full license texts and the list of downloaded SDKs (NVIDIA Streamline / DLSS,
AMD FidelityFX SDK, DirectXShaderCompiler, NVAPI) are in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). The downloaded SDKs are not part of this
repository: by running `DownloadSDKs.bat` you accept their licenses.

## Troubleshooting

- **`sl.interposer.dll not found in Plugins/x86_64`, DLSS/FSR unavailable** — `DownloadSDKs.bat`
  was not run, or it failed to fetch an SDK (check the script output).
- **`GRRPNative.dll` fails to load** — make sure the build target is Windows x64 and the GPU
  supports DirectX 12; the DLL must live in `Assets/GRRP/Plugins/x86_64`.
- **First import is slow** — Unity is compiling the shader library, this is expected.
