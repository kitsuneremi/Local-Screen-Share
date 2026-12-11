param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$WDKBuildFolder = "10.0.26100.0"
)

$ErrorActionPreference = "Stop"
$solution = Join-Path $PSScriptRoot "IddSampleDriver.sln"

$msbuild = Get-Command msbuild.exe -ErrorAction SilentlyContinue
if (-not $msbuild) {
    $candidate = Get-ChildItem @(
        "C:\Program Files\Microsoft Visual Studio\2022",
        "C:\Program Files (x86)\Microsoft Visual Studio\2022"
    ) -Filter MSBuild.exe -Recurse -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $candidate) {
        throw "Không tìm thấy MSBuild. Hãy cài Visual Studio 2022 + Windows Driver Kit."
    }
    $msbuild = $candidate.FullName
} else {
    $msbuild = $msbuild.Source
}

& $msbuild $solution /t:Build /p:Configuration=$Configuration /p:Platform=x64 /p:WDKBuildFolder=$WDKBuildFolder /p:SkipPackageVerification=true /m
if ($LASTEXITCODE -ne 0) {
    throw "Build virtual driver thất bại ($LASTEXITCODE)."
}
