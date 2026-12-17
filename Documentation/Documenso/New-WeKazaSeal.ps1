# Run with PowerShell 7 on a protected workstation. This never updates Railway.
#Requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidateSet('Test','Staging','Production')][string]$EnvironmentName,
    [Parameter(Mandatory)][ValidatePattern('^[\p{L}\p{N} .&()_-]{2,100}$')][string]$LegalName,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9._+-]+@[a-zA-Z0-9.-]+$')][string]$Contact,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9.-]+$')][string]$Domain,
    [Parameter(Mandatory)][string]$PrivateDirectory,
    [Parameter(Mandatory)][SecureString]$Password
)
$ErrorActionPreference = 'Stop'
if ($Password.Length -lt 20) { throw 'Use at least 20 characters.' }
$directory = (Resolve-Path -LiteralPath $PrivateDirectory).Path
$base = Join-Path $directory "WeKaza-$EnvironmentName"
if ((Test-Path -LiteralPath "$base.cer") -or (Test-Path -LiteralPath "$base.p12")) { throw 'Choose an empty destination.' }
$key = [System.Security.Cryptography.RSA]::Create(3072)
try {
    $label = if ($EnvironmentName -eq 'Production') { 'WeKaza' } else { "WeKaza $EnvironmentName ONLY" }
    $name = [System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new("CN=$label, O=$LegalName, C=PT")
    $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new($name, $key,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $request.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
        [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $true))
    $san = [System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName($Domain)
    $san.AddEmailAddress($Contact)
    $request.CertificateExtensions.Add($san.Build())
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddYears(1))
    try {
        foreach ($extension in 'p12','cer') {
            $bytes = if ($extension -eq 'p12') { $cert.Export('Pkcs12', $Password) } else { $cert.RawData }
            $output = [IO.File]::Open("$base.$extension", [IO.FileMode]::CreateNew)
            try { $output.Write($bytes, 0, $bytes.Length) } finally { $output.Dispose() }
        }
        $cert.GetCertHashString([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    } finally { $cert.Dispose() }
} finally { $key.Dispose() }
