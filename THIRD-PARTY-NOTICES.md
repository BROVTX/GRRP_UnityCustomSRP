# Third-party notices

GRRP bundles the following third-party components. Their license texts are reproduced below or
kept next to the code they cover.

## Bundled in this repository

### FidelityFX Super Resolution 3.1 (FSR3Unity)

- Location: `Assets/GRRP/Runtime/ThirdParty/FidelityFX/`
- License: MIT — see `LICENSE.md` and `NOTICE.md` in that folder
- Copyright (c) 2024 Nico de Poel (FSR3Unity); FSR 3.1 shaders © 2024 Advanced Micro Devices, Inc.
- Upstream: <https://github.com/ndepoel/FSR3Unity/tree/71879e71aa72465a79bdf009d7d71f9f7ab83066/Packages/fidelityfx.fsr>

### meshoptimizer

- Location: compiled into `Assets/GRRP/Tools~/GRRPBuilder.exe` (source not distributed)
- Upstream: <https://github.com/zeux/meshoptimizer>, revision `f0a684f11ead064e176775c9b796f82a55910e92`
- License: MIT

```
MIT License

Copyright (c) 2016-2026 Arseny Kapoulkine

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Downloaded at runtime, not distributed here

Fetched by `DownloadSDKs.bat`; each SDK remains under its own license, which you accept by
downloading it.

| Component | Owner | License | Upstream |
|---|---|---|---|
| NVIDIA Streamline (DLSS SR/RR/FG, Reflex) | NVIDIA Corporation | NVIDIA Streamline Software Development Kit License Agreement | <https://github.com/NVIDIA-RTX/Streamline> |
| AMD FidelityFX SDK (FSR 3.1 Frame Generation) | Advanced Micro Devices, Inc. | AMD FidelityFX SDK license (MIT-based) | <https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK> |
| DirectXShaderCompiler | Microsoft Corporation | University of Illinois / NCSA Open Source License (LLVM for some parts) | <https://github.com/microsoft/DirectXShaderCompiler> |
| NVAPI | NVIDIA Corporation | NVIDIA Software License Agreement | <https://github.com/NVIDIA/nvapi> |
