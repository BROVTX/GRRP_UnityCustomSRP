# Image Reconstruction

**English** | [Русский](Upscaling.ru.md)

Open **Camera → Rendering → Anti-aliasing** and pick **DLSS** or **FSR 3.1**. **DLAA** and **Native AA** use the camera's full output resolution. **Quality**, **Balanced**, **Performance** and **Ultra Performance** lower the internal resolution. The output size is set by the camera or its Render Texture. The camera preset selects the render scale in DLSS and FSR modes.

DLSS requires an RTX GPU on Windows with Direct3D 11 or 12 and the built-in Unity NVIDIA package. If the package is disabled, the camera inspector offers **Install NVIDIA Module**. Unity 6000.3.11f1 added the L and M presets. Early 6.3 patches show the presets supported by their module version.

| Model Preset | Purpose |
| --- | --- |
| Recommended | K for DLAA, Quality and Balanced; M for Performance; L for Ultra Performance on DLSS 4.5 |
| DLSS 3 · F (CNN) | The original CNN model |
| DLSS 4 · J | The first Transformer model with a shorter history trail |
| DLSS 4 · K | Transformer model with more stable detail |
| DLSS 4.5 · L | Second-generation Transformer optimised for Ultra Performance |
| DLSS 4.5 · M | Second-generation Transformer optimised for Performance |

FSR 3.1.3 runs on the compute shaders from the archive. In the inspector, **Sharpness** controls RCAS. A value of 0 skips that pass. The reactive mask accounts for transparent objects blended over the opaque scene. An orthographic camera uses GRRP reconstruction, because this FSR backend reconstructs depth for perspective projection.

**CameraReconstruction** selects one pass and keeps history separately per camera. DLSS and FSR use the scene HDR buffer, depth and motion vectors before tonemapping. Jitter and motion vectors match the internal resolution. Geometry LOD uses the output frame height. Changing resolution, mode, model or teleporting the camera resets history. To reset explicitly on a cut, call `GRRPCamera.ResetTemporalHistory()`.

If the selected backend is unavailable, the camera falls back to built-in TAA for Native AA or TSR at a lower internal resolution. In the profiler the passes are named **GRRP DLSS** and **GRRP FSR 3.1**.

- [Unity 6000.3.11f1](https://unity.com/releases/editor/whats-new/6000.3.11f1)
- [NVIDIA DLSS 4.5](https://www.nvidia.com/en-us/geforce/news/dlss-4-5-dynamic-multi-frame-gen-6x-2nd-gen-transformer-super-res/)
- [AMD FSR Super Resolution](https://gpuopen.com/manuals/fsr_sdk/techniques/super-resolution-upscaler/)
