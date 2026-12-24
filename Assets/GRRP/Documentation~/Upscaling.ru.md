# Реконструкция изображения

[English](Upscaling.md) | **Русский**

Откройте **Camera → Rendering → Anti-aliasing** и выберите **DLSS** или **FSR 3.1**. **DLAA** и **Native AA** используют полное выходное разрешение камеры. **Quality**, **Balanced**, **Performance** и **Ultra Performance** снижают внутреннее разрешение. Размер выхода задаёт камера или её Render Texture. Пресет камеры задаёт масштаб рендера в режимах DLSS и FSR.

Для DLSS нужна RTX на Windows с Direct3D 11 или 12 и встроенный пакет Unity NVIDIA. Если пакет отключён, инспектор камеры предлагает **Install NVIDIA Module**. Unity 6000.3.11f1 добавила пресеты L и M. Ранние патчи 6.3 показывают пресеты, поддерживаемые своей версией модуля.

| Model Preset | Назначение |
| --- | --- |
| Recommended | K для DLAA, Quality и Balanced, M для Performance, L для Ultra Performance на DLSS 4.5 |
| DLSS 3 · F (CNN) | Исходная модель CNN |
| DLSS 4 · J | Первая модель Transformer с более коротким следом истории |
| DLSS 4 · K | Модель Transformer с более стабильными деталями |
| DLSS 4.5 · L | Второе поколение Transformer, оптимизированное для Ultra Performance |
| DLSS 4.5 · M | Второе поколение Transformer, оптимизированное для Performance |

FSR 3.1.3 выполняется на compute shaders из архива. В инспекторе **Sharpness** регулирует RCAS. Значение 0 пропускает этот проход. Маска реактивности учитывает смешивание прозрачных объектов с непрозрачной сценой. Ортографическая камера использует реконструкцию GRRP, поскольку этот backend FSR восстанавливает глубину для перспективной проекции.

**CameraReconstruction** выбирает один проход и ведёт историю отдельно для каждой камеры. DLSS и FSR используют HDR-буфер сцены, depth и motion vectors до тонмаппинга. Jitter и motion vectors согласуются с внутренним разрешением. Геометрический LOD использует высоту выходного кадра. При смене разрешения, режима, модели или скачке камеры история сбрасывается. Для явного сброса на монтажном переходе можно вызвать `GRRPCamera.ResetTemporalHistory()`.

Если выбранный backend недоступен, камера использует встроенный TAA для Native AA или TSR при меньшем внутреннем разрешении. В профилировщике проходы называются **GRRP DLSS** и **GRRP FSR 3.1**.

- [Unity 6000.3.11f1](https://unity.com/releases/editor/whats-new/6000.3.11f1)
- [NVIDIA DLSS 4.5](https://www.nvidia.com/en-us/geforce/news/dlss-4-5-dynamic-multi-frame-gen-6x-2nd-gen-transformer-super-res/)
- [AMD FSR Super Resolution](https://gpuopen.com/manuals/fsr_sdk/techniques/super-resolution-upscaler/)
