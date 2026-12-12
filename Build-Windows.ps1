[CmdletBinding()]
param(
    [switch]$SignLocal,
    [string]$CertificateThumbprint,
    [string]$TimestampServer
)
$ErrorActionPreference = 'Stop'
if ($SignLocal -and $CertificateThumbprint) { throw 'Choose -SignLocal or -CertificateThumbprint, not both.' }
if ($TimestampServer -and -not ($SignLocal -or $CertificateThumbprint)) { throw 'Timestamping requires signing.' }
$project = Join-Path $PSScriptRoot 'CleanSweep.csproj'
$publishDirectory = Join-Path $PSScriptRoot 'publish\win-x64'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and reopen PowerShell.'
}
$sdkList = dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or -not ($sdkList -match '^10\.')) { throw '.NET 10 SDK is required.' }
# Stage outside final publish folder; failed builds/signatures do not replace existing output.
$stage = Join-Path $PSScriptRoot ('publish\stage-' + [Guid]::NewGuid().ToString('N'))
try {
    dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed. Review build errors above.' }
    $exe = Join-Path $stage 'CleanSweep.exe'
    $settings = Join-Path $stage 'localsetting.json'
    if (-not (Test-Path -LiteralPath $exe) -or -not (Test-Path -LiteralPath $settings)) {
        throw 'Publish did not create CleanSweep.exe and localsetting.json.'
    }
    $extra = @(Get-ChildItem -LiteralPath $stage -Force | Where-Object { $_.Name -notin @('CleanSweep.exe', 'localsetting.json') })
    if ($extra.Count -gt 0) { throw ('Unexpected publish output: ' + ($extra.Name -join ', ')) }
    if ($SignLocal -or $CertificateThumbprint) {
        $signArgs = @{ ExePath = $exe }
        if ($SignLocal) { $signArgs.Local = $true }
        if ($CertificateThumbprint) { $signArgs.CertificateThumbprint = $CertificateThumbprint }
        if ($TimestampServer) { $signArgs.TimestampServer = $TimestampServer }
        & (Join-Path $PSScriptRoot 'Sign-Windows.ps1') @signArgs
    }
    New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null
    Copy-Item -LiteralPath $exe -Destination (Join-Path $publishDirectory 'CleanSweep.exe') -Force
    $destinationSettings = Join-Path $publishDirectory 'localsetting.json'
    if (-not (Test-Path -LiteralPath $destinationSettings)) {
        Copy-Item -LiteralPath $settings -Destination $destinationSettings
    } else { Write-Host 'Existing localsetting.json preserved.' }
    Write-Host "Published: $publishDirectory"
    Get-FileHash -LiteralPath (Join-Path $publishDirectory 'CleanSweep.exe') -Algorithm SHA256
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
