$ErrorActionPreference = "Stop"

$logDirectory = Join-Path $env:ProgramData "RemoteView"
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$installLog = Join-Path $logDirectory "driver-install-details.log"

function Write-InstallLog([string]$message) {
    Add-Content -LiteralPath $installLog -Value "$(Get-Date -Format o) $message" -Encoding UTF8
}

function Set-RecoveryDisplayMode([xml]$settings, [string]$settingsFile) {
    $nodes = @{
        Count = $settings.SelectSingleNode("/vdd_settings/monitors/count")
        GlobalRefresh = $settings.SelectSingleNode("/vdd_settings/global/g_refresh_rate")
        Width = $settings.SelectSingleNode("/vdd_settings/resolutions/resolution/width")
        Height = $settings.SelectSingleNode("/vdd_settings/resolutions/resolution/height")
        Refresh = $settings.SelectSingleNode("/vdd_settings/resolutions/resolution/refresh_rate")
    }
    if ($nodes.Values -contains $null) {
        throw "Không thể đặt chế độ khôi phục: vdd_settings.xml thiếu phần tử cần thiết."
    }

    $nodes["Count"].InnerText = "0"
    $nodes["GlobalRefresh"].InnerText = "60"
    $nodes["Width"].InnerText = "1920"
    $nodes["Height"].InnerText = "1080"
    $nodes["Refresh"].InnerText = "60"
    $settings.Save($settingsFile)
}

$tempRoot = Join-Path $env:TEMP "RemoteView-VDD-$([guid]::NewGuid())"
$configDirectory = "C:\VirtualDisplayDriver"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Hãy chạy script này bằng quyền Administrator."
}

$installMutex = New-Object System.Threading.Mutex($false, "Global\RemoteViewDriverInstall")
$mutexAcquired = $false

try {
    try {
        $mutexAcquired = $installMutex.WaitOne()
    }
    catch [System.Threading.AbandonedMutexException] {
        $mutexAcquired = $true
        Write-InstallLog "Previous driver install ended unexpectedly; continuing after acquiring its lock."
    }

    if (-not $mutexAcquired) {
        throw "Another Virtual Display Driver installation is still running."
    }

    Write-InstallLog "Starting Virtual Display Driver install. Script=$PSCommandPath"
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
    $monitorCount = $settings.SelectSingleNode("/vdd_settings/monitors/count")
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

    $aclOutput = & icacls.exe $configDirectory /grant '*S-1-5-32-545:(OI)(CI)M' 2>&1
    $aclExitCode = $LASTEXITCODE
    foreach ($line in $aclOutput) {
        Write-InstallLog "icacls: $line"
    }
    if ($aclExitCode -ne 0) {
        throw "Không thể cấp quyền ghi cấu hình cho RemoteView ($aclExitCode)."
    }

    $existingDevice = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
        Where-Object { $_.HardwareID -match '^Root\\MttVDD$' } |
        Select-Object -First 1
    if ($existingDevice) {
        $existingProblem = Get-PnpDeviceProperty `
            -InstanceId $existingDevice.InstanceId `
            -KeyName "DEVPKEY_Device_ProblemCode" `
            -ErrorAction SilentlyContinue
        $existingProblemCode = if ($existingProblem) { [int]$existingProblem.Data } else { 0 }
        Write-InstallLog "Existing device status=$($existingDevice.Status), problemCode=$existingProblemCode."

        if ($existingProblemCode -eq 43) {
            Write-InstallLog "UMDF reported Code 43; resetting VDD to 1920x1080@60 and recreating its device node."
            Set-RecoveryDisplayMode $settings $settingsFile

            $removeOutput = & $nefcon --remove-device-node `
                --hardware-id "Root\MttVDD" `
                --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318" 2>&1
            $removeExitCode = $LASTEXITCODE
            foreach ($line in $removeOutput) {
                Write-InstallLog "nefcon remove node: $line"
            }
            if ($removeExitCode -ne 0) {
                throw "Không thể tạo lại device node đang lỗi Code 43 ($removeExitCode)."
            }

            $removeDeadline = [DateTime]::UtcNow.AddSeconds(15)
            do {
                $existingDevice = Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
                    Where-Object { $_.HardwareID -match '^Root\\MttVDD$' } |
                    Select-Object -First 1
                if (-not $existingDevice) {
                    break
                }
                Start-Sleep -Milliseconds 500
            } while ([DateTime]::UtcNow -lt $removeDeadline)

            if ($existingDevice) {
                throw "Windows chưa gỡ device node cũ của Virtual Display Driver."
            }
        }
        elseif ($existingProblemCode -eq 22) {
            Write-InstallLog "Device is explicitly disabled (Code 22); enabling it before driver update."
            $enableOutput = & pnputil.exe /enable-device $existingDevice.InstanceId 2>&1
            $enableExitCode = $LASTEXITCODE
            foreach ($line in $enableOutput) {
                Write-InstallLog "pnputil enable: $line"
            }
            if ($enableExitCode -ne 0) {
                throw "Không thể bật Virtual Display Driver đang bị disable ($enableExitCode)."
            }
        }
        elseif ($existingProblemCode -ne 0) {
            Write-InstallLog "Existing device has problem code $existingProblemCode; reinstalling without an enable request."
        }
    }

    $nefconOutput = & $nefcon install $inf.FullName "Root\MttVDD" --no-duplicates --remove-duplicates 2>&1
    $nefconExitCode = $LASTEXITCODE
    foreach ($line in $nefconOutput) {
        Write-InstallLog "nefcon: $line"
    }
    if ($nefconExitCode -ne 0) {
        throw "nefcon cài Virtual Display Driver thất bại ($nefconExitCode)."
    }

    $stableSince = $null
    $lastProblemCode = 0
    Write-InstallLog "Checking device health for 90 seconds before reporting success."
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    do {
        $device = Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.HardwareID -match '^Root\\MttVDD$' } |
            Select-Object -First 1
        if ($device) {
            $problem = Get-PnpDeviceProperty `
                -InstanceId $device.InstanceId `
                -KeyName "DEVPKEY_Device_ProblemCode" `
                -ErrorAction SilentlyContinue
            $lastProblemCode = if ($problem) { [int]$problem.Data } else { 0 }
            if ($device.Status -eq "OK" -and $lastProblemCode -eq 0) {
                if ($null -eq $stableSince) {
                    $stableSince = [DateTime]::UtcNow
                }
                elseif ([DateTime]::UtcNow -ge $stableSince.AddSeconds(90)) {
                    break
                }
            }
            else {
                $stableSince = $null
            }
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)

    if (-not $device -or $device.Status -ne "OK" -or $lastProblemCode -ne 0 -or
        $null -eq $stableSince -or [DateTime]::UtcNow -lt $stableSince.AddSeconds(90)) {
        throw "Virtual Display Driver không ổn định sau khi cài (Status=$($device.Status), ProblemCode=$lastProblemCode)."
    }

    Write-Host "Virtual Display Driver đã được cài và đang chạy."
    Write-InstallLog "SUCCESS: Virtual Display Driver stayed healthy for 90 seconds."
}
catch {
    Write-InstallLog "FAILED: $($_.Exception.ToString())"
    throw
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
    if ($mutexAcquired) {
        $installMutex.ReleaseMutex()
    }
    $installMutex.Dispose()
}
