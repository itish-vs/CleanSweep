[CmdletBinding(DefaultParameterSetName='Local')]
param(
    [Parameter(Mandatory=$true)][string]$ExePath,
    [Parameter(Mandatory=$true, ParameterSetName='Local')][switch]$Local,
    [Parameter(Mandatory=$true, ParameterSetName='Existing')][string]$CertificateThumbprint,
    [string]$TimestampServer
)
$ErrorActionPreference = 'Stop'
$resolved = (Resolve-Path -LiteralPath $ExePath).Path
if ([IO.Path]::GetExtension($resolved) -ne '.exe') { throw 'Select a published EXE.' }
if ($Local) {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object {
        $_.Subject -eq 'CN=CleanSweep Local Development' -and $_.Issuer -eq $_.Subject -and
        $_.HasPrivateKey -and $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date).AddDays(1)
    } | Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=CleanSweep Local Development' `
            -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 `
            -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2)
    }
    Write-Warning 'Local self-signed certificate is not publicly trusted. No Windows trust settings will be changed.'
} else {
    $thumbprint = $CertificateThumbprint -replace '\s', ''
    if ($thumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'Invalid certificate thumbprint.' }
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert | Where-Object {
        $_.Thumbprint -eq $thumbprint -and $_.HasPrivateKey -and $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date)
    } | Select-Object -First 1
    if (-not $cert) { throw 'Usable code-signing certificate not found in personal certificate stores.' }
}
$argsForSignature = @{ FilePath = $resolved; Certificate = $cert; HashAlgorithm = 'SHA256' }
if ($TimestampServer) { $argsForSignature.TimestampServer = $TimestampServer }
$signature = Set-AuthenticodeSignature @argsForSignature
$verified = Get-AuthenticodeSignature -LiteralPath $resolved
if (-not $verified.SignerCertificate -or $verified.SignerCertificate.Thumbprint -ne $cert.Thumbprint -or
    $verified.Status -in @('NotSigned','HashMismatch','NotSupportedFileFormat','Incompatible')) {
    throw "Signature verification failed: $($verified.Status) $($verified.StatusMessage)"
}
if ($TimestampServer -and -not $verified.TimeStamperCertificate) { throw 'Requested timestamp was not present.' }
if (-not $Local -and $verified.Status -ne 'Valid') { throw "Public signature is not trusted: $($verified.StatusMessage)" }
Write-Host "Signer: $($verified.SignerCertificate.Subject)"
Write-Host "Authenticode status: $($verified.Status)"
if ($verified.Status -ne 'Valid') { Write-Warning $verified.StatusMessage }
