$ErrorActionPreference = "Stop"

$root = Split-Path $PSScriptRoot -Parent
$projectFile = Join-Path $root "WindowsHost\RemoteView.Host.csproj"
$projectXml = [xml](Get-Content -LiteralPath $projectFile -Raw)
$versionNode = $projectXml.SelectSingleNode("/Project/PropertyGroup/Version")
if (-not $versionNode) {
    throw "Không tìm thấy version trong $projectFile."
}
$version = $versionNode.InnerText
$hostDirectory = Join-Path $root "dist\WindowsHost"
$hostExeCandidates = @(
    (Join-Path $hostDirectory "RemoteView.Host-$version.exe"),
    (Join-Path $hostDirectory "RemoteView.Host.exe")
)
$hostExe = $hostExeCandidates |
    Where-Object { Test-Path -LiteralPath $_ } |
    Select-Object -First 1
$installScript = Join-Path $root "VirtualDriver\Install-Driver.ps1"
$uninstallScript = Join-Path $root "VirtualDriver\Uninstall-Driver.ps1"
$restartScript = Join-Path $root "VirtualDriver\Restart-Driver.ps1"
$enableScript = Join-Path $root "VirtualDriver\Enable-Driver.ps1"
$disableScript = Join-Path $root "VirtualDriver\Disable-Driver.ps1"

foreach ($path in @($hostExe, $installScript, $uninstallScript, $restartScript)) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) {
        throw "Không tìm thấy tệp cần đóng gói: $path"
    }
}
foreach ($path in @($enableScript, $disableScript)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Không tìm thấy tệp cần đóng gói: $path"
    }
}

if ((Get-Item -LiteralPath $hostExe).VersionInfo.ProductVersion -ne $version) {
    throw "Host binary không khớp phiên bản ${version}: $hostExe"
}

$isccCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($isccCommand) {
    $iscc = $isccCommand.Source
} else {
    $isccCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $iscc) {
    throw "Không tìm thấy ISCC.exe."
}

$buildTemp = Join-Path $env:TEMP "RemoteView-Installer-$([guid]::NewGuid())"
try {
    $staging = Join-Path $buildTemp "Staging"
    $hostStaging = Join-Path $staging "Host"
    New-Item -ItemType Directory -Path $hostStaging -Force | Out-Null
    Copy-Item -LiteralPath $hostExe -Destination (Join-Path $hostStaging "RemoteView.Host.exe")
    Copy-Item -LiteralPath $installScript -Destination $staging
    Copy-Item -LiteralPath $uninstallScript -Destination $staging
    Copy-Item -LiteralPath $restartScript -Destination $staging
    Copy-Item -LiteralPath $enableScript -Destination $staging
    Copy-Item -LiteralPath $disableScript -Destination $staging

    $outputDirectory = Join-Path $root "dist\Installer"
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    $iss = Get-Content -LiteralPath (Join-Path $PSScriptRoot "RemoteView.iss") -Raw
    $iss = $iss.Replace(
        '#define SourceDir "Staging"',
        '#define SourceDir "' + $staging.Replace('\', '\\') + '"')
    $iss = $iss.Replace(
        '#define OutputDir "..\dist\Installer"',
        '#define OutputDir "' + $outputDirectory.Replace('\', '\\') + '"')
    $iss = $iss.Replace(
        'OutputBaseFilename=RemoteView-Setup',
        "OutputBaseFilename=RemoteView-Setup-$version")
    $issPath = Join-Path $buildTemp "RemoteView.iss"
    Set-Content -LiteralPath $issPath -Value $iss -Encoding UTF8

    & $iscc $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup build thất bại ($LASTEXITCODE)."
    }

    $setup = Join-Path $outputDirectory "RemoteView-Setup-$version.exe"
    if (-not (Test-Path -LiteralPath $setup)) {
        throw "Không tạo được installer."
    }

    Write-Host "Installer: $setup"
}
finally {
    if (Test-Path -LiteralPath $buildTemp) {
        Remove-Item -LiteralPath $buildTemp -Recurse -Force
    }
}
