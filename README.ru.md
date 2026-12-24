# GRRP — Unity Custom SRP

[English](README.md) | **Русский**

Собственный Scriptable Render Pipeline для Unity 6.3 (6000.3.19f1): GPU-driven геометрия и кластерный LOD, виртуальные тени, SDF-GI, трассировка лучей (DXR / SER), DLSS и FSR 3.1 Frame Generation.

Репозиторий содержит только пакет пайплайна (`Assets/GRRP`), его настройки по умолчанию (`Assets/Settings`) и прекомпилированную нативную библиотеку `GRRPNative.dll`. Исходники нативной части (C++/HLSL) не публикуются, а библиотеки, которые нельзя распространять (DLSS/Streamline, FidelityFX), скачиваются скриптом.

## Требования

- Unity **6000.3.19f1** (Unity 6.3), новый пустой проект (шаблон 3D / Built-in, пайплайн подменяется)
- Пакет `com.unity.render-pipelines.core` **17.3.0** (подтянет Burst, Collections, Mathematics, GPUDriven)
- Windows 10/11 x64, GPU с поддержкой DirectX 12
- PowerShell 5.1+ и доступ в интернет — только для первичной загрузки сторонних SDK

## Установка

1. Клонировать репозиторий (или скачать архивом):

   ```bat
   git clone https://github.com/BROVTX/GRRP_UnityCustomSRP.git
   ```

2. Запустить `DownloadSDKs.bat` из корня репозитория (двойным кликом или из терминала).
   Скрипт скачает Streamline, FidelityFX, DXC и NVAPI в `Assets/GRRP/Native~/ThirdParty`
   и скопирует рантайм-DLL в `Assets/GRRP/Plugins/x86_64`.

3. Скопировать папки `Assets/GRRP` и `Assets/Settings` в `Assets/` своего Unity-проекта.

4. Дождаться импорта и компиляции шейдеров. Назначить пайплайн:
   - *Project Settings → Graphics → Scriptable Render Pipeline Settings* → `Assets/Settings/GRRP Asset.asset`
   - *Project Settings → Quality* (все уровни) → тот же `GRRP Asset`
   - *Project Settings → Graphics → Default Volume Profile* → `Assets/Settings/GRRP Default Volume Profile.asset`

5. Сцена: создать новую сцену, камера и источник света получат настройки GRRP
   (*Add Component → GRRP*), при необходимости добавить Volume с профилем GRRP.

Проверка, что всё на месте: в консоли нет ошибок про `GRRPNative.dll`, у камеры и источников
света появились настройки GRRP, в Volume доступны override-компоненты GRRP.

## Что делает `DownloadSDKs.bat`

| SDK | Версия | Куда скачивается | Куда попадают DLL | Зачем |
|---|---|---|---|---|
| NVIDIA Streamline (DLSS SR/RR/FG, Reflex) | v2.14.16 | `Assets/GRRP/Native~/ThirdParty/Streamline` | `Assets/GRRP/Plugins/x86_64/sl.*.dll`, `nvngx_*.dll` | DLSS, DLSS Ray Reconstruction, DLSS Frame Generation, Reflex |
| AMD FidelityFX SDK (FSR 3.1) | v2.4.0 | `Assets/GRRP/Native~/ThirdParty/FidelityFX` | `Assets/GRRP/Plugins/x86_64/amd_fidelityfx_*.dll` | FSR 3.1 Frame Generation |
| Microsoft DirectXShaderCompiler | v1.10.2611 | `Assets/GRRP/Native~/ThirdParty/DXC` | — | Компиляция HLSL-ядер (нужен только для сборки нативной части) |
| NVIDIA NVAPI | main | `Assets/GRRP/Native~/ThirdParty/NVAPI` | — | NVAPI Hardware SER (нужен только для сборки нативной части) |

Версии зафиксированы в `DownloadSDKs.ps1` и соответствуют той, под которую собран `GRRPNative.dll`.
Перекачать всё заново: `DownloadSDKs.bat -Force`.

## Структура репозитория

```
Assets/
  GRRP/                     пакет пайплайна
    Runtime/                C# рантайм: рендер-граф, компоненты, пост-обработка, compute/шейдеры-ресурсы
    Editor/                 инспекторы, бейкеры геометрии (кластеры, SDF, RT), настройка проекта
    CoreBridge/             связка пайплайна со сценой
    Shaders/                поверхности Lit / LitSeparateMaps / Terrain / WindLit
    ShaderLibrary/          HLSL-библиотеки пайплайна
    Plugins/x86_64/         GRRPNative.dll (прекомпилированная) + .meta
    Tools~/GRRPBuilder.exe  бейкер мешей, вызывается из редактора
    Documentation~/         документация по фичам
  Settings/                 дефолтные настройки пайплайна
    GRRP Asset.asset                RP-ассет (Scriptable Render Pipeline Settings)
    GRRP Default Volume Profile.asset  профиль Volume по умолчанию
    GRRP Terrain.mat                материал террейна по умолчанию (ссылка из RP-ассета)
DownloadSDKs.bat / .ps1     загрузка сторонних SDK
THIRD-PARTY-NOTICES.md      лицензии сторонних компонентов (в репо и скачиваемых)
```

## Чего нет в репозитории

- `Assets/GRRP/Native~/` — исходники нативной части (`Source/*.cpp`, `Shaders/*.hlsl`,
  `CMakeLists.txt`, `Build.ps1`, кэш сборки `Build/`). `GRRPNative.dll` поставляется
  собранной, её исходный код закрыт.
- `nvngx_*.dll`, `sl.*.dll`, `amd_fidelityfx_*.dll` — лицензии NVIDIA Streamline и AMD
  FidelityFX не разрешают редистрибуцию; их кладёт `DownloadSDKs.bat`.
- Настройки и сцены проекта (`ProjectSettings/`, `Packages/`, `Assets/Scenes/`), демо-контент
  и тяжёлые ассеты (модели, NatureManufacture, `GRRPGenerated`, `GRRPTest`, `GRRPValidation`).
- Кэши Unity (`Library/`, `Temp/`, `Logs/`, `*.csproj`, `*.sln`) и бэкапы архивов.

## Документация

- [SDF-GI](Assets/GRRP/Documentation~/SDF-GI.ru.md)
- [Ray Tracing](Assets/GRRP/Documentation~/RayTracing.ru.md)
- [Soft Shadows](Assets/GRRP/Documentation~/Soft-Shadows.ru.md)
- [Local Lighting](Assets/GRRP/Documentation~/Local-Lighting.ru.md)
- [Tessellation](Assets/GRRP/Documentation~/Tessellation.ru.md)
- [Foliage, Raster, Wind](Assets/GRRP/Documentation~/Foliage-Raster-Wind.ru.md)
- [Upscaling (DLSS / FSR)](Assets/GRRP/Documentation~/Upscaling.ru.md)

## Сторонние компоненты

В репозитории используются FSR3Unity / FidelityFX (MIT, файлы `LICENSE.md` и `NOTICE.md` лежат в
`Assets/GRRP/Runtime/ThirdParty/FidelityFX`) и meshoptimizer (MIT, собран в `GRRPBuilder.exe`).
Полные тексты лицензий и список скачиваемых SDK (NVIDIA Streamline / DLSS, AMD FidelityFX SDK,
DirectXShaderCompiler, NVAPI) — в [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Скачиваемые
SDK в репозиторий не входят: запуская `DownloadSDKs.bat`, вы принимаете их лицензии.

## Диагностика

- **`sl.interposer.dll not found in Plugins/x86_64`, недоступны DLSS/FSR** — не запускался
  `DownloadSDKs.bat` либо он не смог скачать SDK (проверьте лог скрипта).
- **`GRRPNative.dll` не загружается** — убедитесь, что платформа сборки Windows x64 и GPU
  поддерживает DirectX 12; DLL должна лежать в `Assets/GRRP/Plugins/x86_64`.
- **Первый импорт долгий** — Unity компилирует библиотеку шейдеров, это нормально.
