$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Hãy chạy script này bằng quyền Administrator."
}

$devices = @(Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.HardwareID -match '^Root\\MttVDD$' })

if ($devices.Count -eq 0) {
    throw "Không tìm thấy Virtual Display Driver đang cài."
}

foreach ($device in $devices) {
    if ($device.Status -eq "OK") {
        continue
    }

    & pnputil.exe /enable-device $device.InstanceId
    if ($LASTEXITCODE -ne 0) {
        throw "Không thể bật Virtual Display Driver ($LASTEXITCODE)."
    }
}

$deadline = [DateTime]::UtcNow.AddSeconds(15)
do {
    $ready = @(Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object {
            $_.HardwareID -match '^Root\\MttVDD$' -and
            $_.Status -eq "OK"
        })
    if ($ready.Count -gt 0) {
        break
    }
    Start-Sleep -Milliseconds 500
} while ([DateTime]::UtcNow -lt $deadline)

if ($ready.Count -eq 0) {
    throw "Virtual Display Driver không trở lại trạng thái OK."
}
