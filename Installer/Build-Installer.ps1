$ErrorActionPreference = "Stop"

$root = Split-Path $PSScriptRoot -Parent
$staging = Join-Path $PSScriptRoot "Staging"
$hostStaging = Join-Path $staging "Host"

if (Test-Path $staging) {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
New-Item -ItemType Directory -Path $hostStaging -Force | Out-Null

$hostExe = Join-Path $root "dist\WindowsHost\RemoteView.Host.exe"
$installScript = Join-Path $root "VirtualDriver\Install-Driver.ps1"
$uninstallScript = Join-Path $root "VirtualDriver\Uninstall-Driver.ps1"
$restartScript = Join-Path $root "VirtualDriver\Restart-Driver.ps1"
$enableScript = Join-Path $root "VirtualDriver\Enable-Driver.ps1"
$disableScript = Join-Path $root "VirtualDriver\Disable-Driver.ps1"

foreach ($path in @(
    $hostExe,
    $installScript,
    $uninstallScript,
    $restartScript,
    $enableScript,
    $disableScript
)) {
    if (-not (Test-Path $path)) {
        throw "Không tìm thấy tệp cần đóng gói: $path"
    }
}

Copy-Item -LiteralPath $hostExe -Destination $hostStaging
Copy-Item -LiteralPath $installScript -Destination $staging
Copy-Item -LiteralPath $uninstallScript -Destination $staging
Copy-Item -LiteralPath $restartScript -Destination $staging
Copy-Item -LiteralPath $enableScript -Destination $staging
Copy-Item -LiteralPath $disableScript -Destination $staging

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

& $iscc (Join-Path $PSScriptRoot "RemoteView.iss")
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup build thất bại ($LASTEXITCODE)."
}

$setup = Join-Path $root "dist\Installer\RemoteView-Setup.exe"
if (-not (Test-Path $setup)) {
    throw "Không tạo được installer."
}

Write-Host "Installer: $setup"
