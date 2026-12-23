# Fetches the third-party SDKs that are not redistributed with this repository
# (NVIDIA Streamline/DLSS, AMD FidelityFX FSR, DirectXShaderCompiler, NVAPI) into
# Assets/GRRP/Native~/ThirdParty and copies the runtime DLLs into
# Assets/GRRP/Plugins/x86_64 where GRRPNative.dll looks for them.
param(
    [switch]$Force
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repoRoot   = $PSScriptRoot
$nativeDir  = Join-Path $repoRoot "Assets\GRRP\Native~"
$thirdParty = Join-Path $nativeDir "ThirdParty"
$pluginDir  = Join-Path $repoRoot "Assets\GRRP\Plugins\x86_64"
$tmpRoot    = Join-Path $env:TEMP "GRRP_SDK_Download"

# Pinned to the versions GRRPNative.dll was built against. Bump together with the DLL.
$StreamlineTag = "v2.14.16"
$FidelityFXTag = "v2.4.0"
$DxcTag        = "v1.10.2611"

function Get-GitHubRelease {
    param([string]$Repo, [string]$Tag)
    $headers = @{ "User-Agent" = "GRRP-DownloadSDKs" }
    $api = "https://api.github.com/repos/$Repo/releases/latest"
    if ($Tag) {
        try {
            return Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/tags/$Tag" -Headers $headers
        }
        catch {
            Write-Warning "[$Repo] Release $Tag not found, falling back to latest."
        }
    }
    return Invoke-RestMethod -Uri $api -Headers $headers
}

function Install-GitHubSdk {
    param(
        [string]$Name,
        [string]$Repo,
        [string]$Tag,
        [string]$TargetDir,
        [scriptblock]$SelectAsset,
        [scriptblock]$StageFiles
    )

    $tmp = Join-Path $tmpRoot $Name
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    New-Item -ItemType Directory -Force $tmp | Out-Null

    try {
        Write-Host "[$Name] Resolving $Repo release..."
        $release = Get-GitHubRelease -Repo $Repo -Tag $Tag
        $asset = & $SelectAsset $release.assets
        if ($asset) {
            $url = $asset.browser_download_url
            $archiveName = $asset.name
        }
        else {
            $url = $release.zipball_url
            $archiveName = "$Name-$($release.tag_name).zip"
        }

        $zipPath = Join-Path $tmp $archiveName
        Write-Host "[$Name] Downloading $archiveName ..."
        Invoke-WebRequest -Uri $url -OutFile $zipPath -Headers @{ "User-Agent" = "GRRP-DownloadSDKs" } -UseBasicParsing

        $extractDir = Join-Path $tmp "extracted"
        Write-Host "[$Name] Extracting..."
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

        if (Test-Path $TargetDir) { Remove-Item $TargetDir -Recurse -Force }
        New-Item -ItemType Directory -Force $TargetDir | Out-Null
        & $StageFiles $extractDir $TargetDir
        Write-Host "[$Name] Installed ($($release.tag_name))"
        return $true
    }
    catch {
        Write-Warning "[$Name] Failed: $($_.Exception.Message)"
        return $false
    }
    finally {
        if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

function Test-StreamlineInstalled {
    $incDir = Join-Path $thirdParty "Streamline\include"
    $binDir = Join-Path $thirdParty "Streamline\bin"
    $headers = @("sl.h", "sl_dlss_g.h", "sl_dlss_d.h", "sl_reflex.h", "sl_pcl.h")
    $dlls = @("sl.interposer.dll", "sl.common.dll", "sl.dlss_g.dll", "sl.dlss_d.dll", "sl.reflex.dll", "sl.pcl.dll", "nvngx_dlssg.dll", "nvngx_dlss.dll", "nvngx_dlssd.dll")
    foreach ($h in $headers) { if (-not (Test-Path (Join-Path $incDir $h))) { return $false } }
    foreach ($d in $dlls)    { if (-not (Test-Path (Join-Path $binDir $d))) { return $false } }
    return $true
}

function Test-FidelityFXInstalled {
    $apiInc = Join-Path $thirdParty "FidelityFX\api\include\ffx_api.h"
    $fgInc  = Join-Path $thirdParty "FidelityFX\framegeneration\include\ffx_framegeneration.h"
    $loader = Join-Path $thirdParty "FidelityFX\bin\amd_fidelityfx_loader_dx12.dll"
    return (Test-Path $apiInc) -and (Test-Path $fgInc) -and (Test-Path $loader)
}

function Test-DxcInstalled {
    $bin = Join-Path $thirdParty "DXC\bin\x64"
    return (Test-Path (Join-Path $bin "dxc.exe")) -and
           (Test-Path (Join-Path $bin "dxcompiler.dll")) -and
           (Test-Path (Join-Path $bin "dxil.dll"))
}

function Test-NvapiInstalled {
    $dir = Join-Path $thirdParty "NVAPI"
    foreach ($h in @("nvapi.h", "nvShaderExtnEnums.h", "nvHLSLExtns.h", "nvHLSLExtnsInternal.h")) {
        if (-not (Test-Path (Join-Path $dir $h))) { return $false }
    }
    return Test-Path (Join-Path $dir "amd64\nvapi64.lib")
}

function Copy-RuntimeDlls {
    param([string]$SourceDir)
    if (-not (Test-Path $SourceDir)) { return }
    New-Item -ItemType Directory -Force $pluginDir | Out-Null
    Get-ChildItem $SourceDir -File -Filter "*.dll" | ForEach-Object {
        $dst = Join-Path $pluginDir $_.Name
        if (Test-Path $dst) {
            $same = ((Get-Item $dst).Length -eq $_.Length) -and
                    ((Get-FileHash $_.FullName -Algorithm SHA256).Hash -eq (Get-FileHash $dst -Algorithm SHA256).Hash)
            if ($same) { return }
        }
        Copy-Item $_.FullName $dst -Force
        Write-Host "  -> Plugins/x86_64/$($_.Name)"
    }
}

Write-Host "GRRP third-party SDK downloader"
Write-Host "Repo root: $repoRoot"
Write-Host ""

$failed = @()

if ($Force -or -not (Test-StreamlineInstalled)) {
    $ok = Install-GitHubSdk -Name "Streamline" -Repo "NVIDIA-RTX/Streamline" -Tag $StreamlineTag `
        -TargetDir (Join-Path $thirdParty "Streamline") `
        -SelectAsset {
            param($assets)
            $assets | Where-Object {
                $_.name -match '^streamline-sdk-v[\d.]+\.zip$' -and $_.name -notmatch '(?i)aarch64|arm64'
            } | Select-Object -First 1
        } `
        -StageFiles {
            param($extractDir, $targetDir)
            $incOut = Join-Path $targetDir "include"
            $binOut = Join-Path $targetDir "bin"
            $slHeader = Get-ChildItem $extractDir -File -Recurse -Filter "sl.h" | Select-Object -First 1
            if (-not $slHeader) { throw "sl.h not found in archive" }
            New-Item -ItemType Directory -Force $incOut, $binOut | Out-Null
            Copy-Item (Join-Path $slHeader.DirectoryName "*") $incOut -Recurse -Force
            foreach ($pattern in @("sl.interposer.dll", "sl.common.dll", "sl.dlss_g.dll", "sl.dlss_d.dll", "sl.reflex.dll", "sl.pcl.dll", "nvngx_dlssg.dll", "nvngx_dlss.dll", "nvngx_dlssd.dll")) {
                $candidates = Get-ChildItem $extractDir -File -Recurse -Filter $pattern |
                    Where-Object { $_.FullName -notmatch '(?i)debug|development|arm64|aarch64' }
                $dll = $candidates | Where-Object { $_.FullName -match '(?i)\\x64\\|\\bin\\' } | Select-Object -First 1
                if (-not $dll) { $dll = $candidates | Select-Object -First 1 }
                if ($dll) { Copy-Item $dll.FullName $binOut -Force }
            }
        }
    if (-not $ok) { $failed += "Streamline" }
}
else {
    Write-Host "[Streamline] Already installed"
}

if ($Force -or -not (Test-FidelityFXInstalled)) {
    $ok = Install-GitHubSdk -Name "FidelityFX" -Repo "GPUOpen-LibrariesAndSDKs/FidelityFX-SDK" -Tag $FidelityFXTag `
        -TargetDir (Join-Path $thirdParty "FidelityFX") `
        -SelectAsset { param($assets) $null } `
        -StageFiles {
            param($extractDir, $targetDir)
            $apiOut = Join-Path $targetDir "api\include"
            $fgOut  = Join-Path $targetDir "framegeneration\include"
            $binOut = Join-Path $targetDir "bin"
            $apiHdr = Get-ChildItem $extractDir -File -Recurse -Filter "ffx_api.h" | Select-Object -First 1
            $fgHdr  = Get-ChildItem $extractDir -File -Recurse -Filter "ffx_framegeneration.h" | Select-Object -First 1
            if (-not $apiHdr -or -not $fgHdr) { throw "FidelityFX headers not found in archive" }
            New-Item -ItemType Directory -Force $apiOut, $fgOut, $binOut | Out-Null
            Copy-Item (Join-Path $apiHdr.DirectoryName "*") $apiOut -Recurse -Force
            Copy-Item (Join-Path $fgHdr.DirectoryName "*") $fgOut -Recurse -Force
            foreach ($pattern in @("amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_framegeneration_dx12.dll", "amd_fidelityfx_dx12.dll")) {
                $candidates = Get-ChildItem $extractDir -File -Recurse -Filter $pattern |
                    Where-Object { $_.FullName -notmatch '(?i)debug|arm64|aarch64' }
                $dll = $candidates | Where-Object { $_.FullName -match '(?i)signedbin|x64|release|bin' } | Select-Object -First 1
                if (-not $dll) { $dll = $candidates | Select-Object -First 1 }
                if ($dll) { Copy-Item $dll.FullName $binOut -Force }
            }
        }
    if (-not $ok) { $failed += "FidelityFX" }
}
else {
    Write-Host "[FidelityFX] Already installed"
}

if ($Force -or -not (Test-DxcInstalled)) {
    $ok = Install-GitHubSdk -Name "DXC" -Repo "microsoft/DirectXShaderCompiler" -Tag $DxcTag `
        -TargetDir (Join-Path $thirdParty "DXC") `
        -SelectAsset {
            param($assets)
            $assets | Where-Object {
                $_.name -match '^dxc_.*\.zip$' -and $_.name -notmatch '(?i)arm64|aarch64|linux|source'
            } | Select-Object -First 1
        } `
        -StageFiles {
            param($extractDir, $targetDir)
            $binOut = Join-Path $targetDir "bin\x64"
            $exe = Get-ChildItem $extractDir -File -Recurse -Filter "dxc.exe" |
                Where-Object { $_.FullName -match '(?i)\\x64\\' } | Select-Object -First 1
            if (-not $exe) { $exe = Get-ChildItem $extractDir -File -Recurse -Filter "dxc.exe" | Select-Object -First 1 }
            if (-not $exe) { throw "dxc.exe not found in archive" }
            New-Item -ItemType Directory -Force $binOut | Out-Null
            Copy-Item (Join-Path $exe.DirectoryName "*") $binOut -Recurse -Force
        }
    if (-not $ok) { $failed += "DXC" }
}
else {
    Write-Host "[DXC] Already installed"
}

if ($Force -or -not (Test-NvapiInstalled)) {
    $nvapiDir = Join-Path $thirdParty "NVAPI"
    $tmp = Join-Path $tmpRoot "NVAPI"
    try {
        if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
        New-Item -ItemType Directory -Force $tmp | Out-Null
        $zipPath = Join-Path $tmp "nvapi-main.zip"
        $extractDir = Join-Path $tmp "extracted"
        Write-Host "[NVAPI] Downloading NVIDIA/nvapi..."
        Invoke-WebRequest -Uri "https://github.com/NVIDIA/nvapi/archive/refs/heads/main.zip" -OutFile $zipPath -Headers @{ "User-Agent" = "GRRP-DownloadSDKs" } -UseBasicParsing
        Write-Host "[NVAPI] Extracting..."
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
        $hdrAnchor = Get-ChildItem $extractDir -File -Recurse -Filter "nvapi.h" | Select-Object -First 1
        $libFile = Get-ChildItem $extractDir -File -Recurse -Filter "nvapi64.lib" |
            Where-Object { $_.FullName -match '(?i)amd64|x64' } | Select-Object -First 1
        if (-not $libFile) { $libFile = Get-ChildItem $extractDir -File -Recurse -Filter "nvapi64.lib" | Select-Object -First 1 }
        if (-not $hdrAnchor -or -not $libFile) { throw "nvapi.h or amd64/nvapi64.lib not found in archive" }
        if (Test-Path $nvapiDir) { Remove-Item $nvapiDir -Recurse -Force }
        $amd64Out = Join-Path $nvapiDir "amd64"
        New-Item -ItemType Directory -Force $nvapiDir, $amd64Out | Out-Null
        Get-ChildItem $hdrAnchor.DirectoryName -File -Filter "*.h" | ForEach-Object { Copy-Item $_.FullName $nvapiDir -Force }
        Copy-Item $libFile.FullName (Join-Path $amd64Out "nvapi64.lib") -Force
        Write-Host "[NVAPI] Installed"
    }
    catch {
        Write-Warning "[NVAPI] Failed: $($_.Exception.Message)"
        $failed += "NVAPI"
    }
    finally {
        if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
else {
    Write-Host "[NVAPI] Already installed"
}

Write-Host ""
Write-Host "Copying runtime DLLs to Assets/GRRP/Plugins/x86_64 ..."
Copy-RuntimeDlls (Join-Path $thirdParty "FidelityFX\bin")
Copy-RuntimeDlls (Join-Path $thirdParty "Streamline\bin")

Write-Host ""
if ($failed.Count -gt 0) {
    Write-Host "[INCOMPLETE] Failed: $($failed -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "[OK] SDKs ready. Open the project in Unity 6000.3.19f1." -ForegroundColor Green
exit 0
