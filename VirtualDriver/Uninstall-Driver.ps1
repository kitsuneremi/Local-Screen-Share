$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Hãy chạy script này bằng quyền Administrator."
}

$tempRoot = Join-Path $env:TEMP "RemoteView-NefCon-$([guid]::NewGuid())"

try {
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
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

    Expand-Archive -LiteralPath $nefconZip -DestinationPath $tempRoot -Force
    $nefcon = Join-Path $tempRoot "x64\nefconc.exe"
    if (-not (Test-Path -LiteralPath $nefcon)) {
        throw "Không tìm thấy nefcon x64 sau khi giải nén."
    }

    $expectedNefconHash = "dd5d6ee28800a328bae8cdfc3809d38e47e10eb7755d1845255ca9067a32dd0a"
    $actualNefconHash = (Get-FileHash -LiteralPath $nefcon -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualNefconHash -ne $expectedNefconHash) {
        throw "Checksum nefcon x64 không khớp."
    }

    $devices = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
        Where-Object { $_.HardwareID -match '^Root\\MttVDD$' })
    if ($devices.Count -gt 0) {
        & $nefcon --remove-device-node `
            --hardware-id "Root\MttVDD" `
            --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
        if ($LASTEXITCODE -ne 0) {
            throw "nefcon gỡ Virtual Display Driver thất bại ($LASTEXITCODE)."
        }
    }

    $enum = & pnputil.exe /enum-drivers | Out-String
    if ($LASTEXITCODE -ne 0) {
        throw "Không thể liệt kê gói driver ($LASTEXITCODE)."
    }
    $blocks = $enum -split '(?=Published Name)'
    foreach ($block in $blocks) {
        if ($block -match 'MttVDD\.inf' -and
            $block -match 'Published Name\s*:\s*(oem\d+\.inf)') {
            & pnputil.exe /delete-driver $Matches[1] /uninstall /force
            if ($LASTEXITCODE -ne 0) {
                throw "Không thể xóa gói driver MttVDD ($LASTEXITCODE)."
            }
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
