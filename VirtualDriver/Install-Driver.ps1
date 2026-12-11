$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Hãy chạy script này bằng quyền Administrator."
}

$tempRoot = Join-Path $env:TEMP "RemoteView-VDD-$([guid]::NewGuid())"
$configDirectory = "C:\VirtualDisplayDriver"

try {
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

    $release = Invoke-RestMethod `
        -Uri "https://api.github.com/repos/VirtualDrivers/Virtual-Display-Driver/releases/latest" `
        -Headers @{ "User-Agent" = "RemoteView" } `
        -ErrorAction Stop
    $driverAsset = $release.assets |
        Where-Object { $_.name -eq "VirtualDisplayDriver-x64.Driver.Only.zip" } |
        Select-Object -First 1
    if (-not $driverAsset) {
        throw "Release mới nhất không có gói driver x64."
    }

    $driverDigest = $driverAsset.digest
    if ($driverDigest -notmatch '^sha256:[a-fA-F0-9]{64}$') {
        throw "GitHub không công bố checksum hợp lệ cho gói driver."
    }

    $driverZip = Join-Path $tempRoot "driver.zip"
    Invoke-WebRequest `
        -Uri $driverAsset.browser_download_url `
        -OutFile $driverZip `
        -UseBasicParsing `
        -ErrorAction Stop
    $expectedDriverHash = $driverDigest.Substring(7).ToLowerInvariant()
    $actualDriverHash = (Get-FileHash -LiteralPath $driverZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualDriverHash -ne $expectedDriverHash) {
        throw "Checksum gói driver không khớp."
    }

    $driverPackage = Join-Path $tempRoot "driver"
    Expand-Archive -LiteralPath $driverZip -DestinationPath $driverPackage -Force

    $nefconZip = Join-Path $tempRoot "nefcon.zip"
    Invoke-WebRequest `
        -Uri "https://github.com/nefarius/nefcon/releases/download/v1.17.40/nefcon_v1.17.40.zip" `
        -OutFile $nefconZip `
        -UseBasicParsing `
        -ErrorAction Stop
    $expectedNefconZipHash = "812bae7ed7dfb7d6d2284bc7de2f8ccebc92ed2a0b1ae893c53b337096e50c1a"
    $actualNefconZipHash = (Get-FileHash -LiteralPath $nefconZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualNefconZipHash -ne $expectedNefconZipHash) {
        throw "Checksum công cụ nefcon không khớp."
    }

    $nefconPackage = Join-Path $tempRoot "nefcon"
    Expand-Archive -LiteralPath $nefconZip -DestinationPath $nefconPackage -Force
    $nefcon = Join-Path $nefconPackage "x64\nefconc.exe"
    if (-not (Test-Path -LiteralPath $nefcon)) {
        throw "Không tìm thấy nefcon x64 sau khi giải nén."
    }

    $expectedNefconHash = "dd5d6ee28800a328bae8cdfc3809d38e47e10eb7755d1845255ca9067a32dd0a"
    $actualNefconHash = (Get-FileHash -LiteralPath $nefcon -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualNefconHash -ne $expectedNefconHash) {
        throw "Checksum nefcon x64 không khớp."
    }

    $inf = Get-ChildItem -LiteralPath $driverPackage -Filter "MttVDD.inf" -Recurse -File |
        Select-Object -First 1
    if (-not $inf) {
        throw "Gói driver không có MttVDD.inf."
    }

    $packageDir = $inf.Directory.FullName
    foreach ($file in @(
        (Join-Path $packageDir "MttVDD.dll"),
        (Join-Path $packageDir "MttVDD.cat")
    )) {
        $signature = Get-AuthenticodeSignature -LiteralPath $file -ErrorAction Stop
        if ($signature.Status -ne "Valid") {
            throw "Không thể xác minh chữ ký của $(Split-Path -Leaf $file) ($($signature.Status))."
        }
    }

    New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $packageDir -File) {
        if ($file.Name -eq "vdd_settings.xml" -and
            (Test-Path -LiteralPath (Join-Path $configDirectory $file.Name))) {
            continue
        }
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $configDirectory $file.Name) -Force
    }

    $settingsFile = Join-Path $configDirectory "vdd_settings.xml"
    if (-not (Test-Path -LiteralPath $settingsFile)) {
        throw "Không tìm thấy vdd_settings.xml sau khi giải nén driver."
    }

    $settings = [xml](Get-Content -LiteralPath $settingsFile -Raw)
    $monitorCount = $settings.vdd_settings.monitors.count
    if ($null -eq $monitorCount) {
        throw "vdd_settings.xml không có phần tử monitors/count."
    }
    $monitorCount.InnerText = "0"
    $settings.Save($settingsFile)

    New-Item -Path "HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver" -Force | Out-Null
    Set-ItemProperty `
        -Path "HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver" `
        -Name "VDDPATH" `
        -Value $configDirectory `
        -Force

    & icacls.exe $configDirectory /grant '*S-1-5-32-545:(OI)(CI)M'
    if ($LASTEXITCODE -ne 0) {
        throw "Không thể cấp quyền ghi cấu hình cho RemoteView."
    }

    $existingDevice = Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
        Where-Object {
            $_.HardwareID -match '^Root\\MttVDD$' -and
            $_.Status -eq "OK"
        } |
        Select-Object -First 1
    if ($existingDevice) {
        & pnputil.exe /disable-device $existingDevice.InstanceId
        if ($LASTEXITCODE -ne 0) {
            throw "Không thể tắt Virtual Display Driver hiện có ($LASTEXITCODE)."
        }
        Write-Host "Virtual Display Driver đã tồn tại và đã được tắt."
        return
    }

    & $nefcon install $inf.FullName "Root\MttVDD" --no-duplicates
    if ($LASTEXITCODE -ne 0) {
        throw "nefcon cài Virtual Display Driver thất bại ($LASTEXITCODE)."
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $device = Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.HardwareID -match '^Root\\MttVDD$' } |
            Select-Object -First 1
        if ($device -and $device.Status -eq "OK") {
            break
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)

    if (-not $device -or $device.Status -ne "OK") {
        throw "nefcon đã chạy nhưng Windows không khởi động Virtual Display Driver."
    }

    & pnputil.exe /disable-device $device.InstanceId
    if ($LASTEXITCODE -ne 0) {
        throw "Không thể tắt Virtual Display Driver sau khi cài ($LASTEXITCODE)."
    }

    Write-Host "Virtual Display Driver đã được cài và tắt."
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
