# Run in the same PowerShell session that will start the API or integration tests.
param([switch]$WithScanner)
$ErrorActionPreference = 'Stop'
if ($env:RAILWAY_PROJECT_ID) { throw 'Local development only' }
$dir = Join-Path $env:LOCALAPPDATA 'WeKaza\LocalStorage'
$null = New-Item -ItemType Directory -Force -Path $dir
function Get-LocalStorageSecret([string] $Name) {
    $file = Join-Path $dir "$Name.xml"
    if (!(Test-Path -LiteralPath $file)) {
        $bytes = New-Object byte[] 32
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
        ConvertTo-SecureString ([Convert]::ToBase64String($bytes)) -AsPlainText -Force | Export-Clixml -Path $file -NoClobber
    }
    return [System.Net.NetworkCredential]::new('', (Import-Clixml -Path $file)).Password
}
$env:Storage__Provider = 'S3'
foreach ($area in @("Contracts", "Evidence", "Temporary", "Recovery")) {
    $target = if ($area -eq 'Recovery') { 'recovery' } else { 'primary' }
    $port = if ($target -eq 'primary') { 19000 } else { 19002 }
    $prefix = "Storage__${area}__"
    [Environment]::SetEnvironmentVariable($prefix + 'Endpoint', "http://127.0.0.1:$port")
    [Environment]::SetEnvironmentVariable($prefix + 'AccessKey', "local-$target")
    [Environment]::SetEnvironmentVariable($prefix + 'SecretKey', (Get-LocalStorageSecret $target))
    [Environment]::SetEnvironmentVariable($prefix + 'PathStyle', 'true')
    [Environment]::SetEnvironmentVariable($prefix + 'Region', 'us-east-1')
    [Environment]::SetEnvironmentVariable($prefix + 'Bucket', "wk-" + $area.ToLowerInvariant())
}
$env:Storage__KeyId = 'local1'
$env:Storage__Keys__local1 = Get-LocalStorageSecret 'local1'
if ($WithScanner) {
    $env:Documents__ScannerHost = '127.0.0.1'
    $env:Documents__ScannerPort = '13310'
    docker compose -f "$PSScriptRoot\compose.yaml" --profile documents up -d
} else {
    docker compose -f "$PSScriptRoot\compose.yaml" up -d
}
if ($LASTEXITCODE) { throw 'MinIO startup failed' }
foreach ($port in @(19000,19002)) {
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $null = Invoke-WebRequest "http://127.0.0.1:$port/minio/health/ready" -UseBasicParsing -TimeoutSec 2
            break
        } catch { if ($i -eq 29) { throw }; Start-Sleep -Seconds 1 }
    }
}
if ($WithScanner) {
    # The first start may download virus definitions before clamd can answer.
    for ($i = 0; $i -lt 120; $i++) {
        $client = [System.Net.Sockets.TcpClient]::new()
        try {
            $client.Connect('127.0.0.1', 13310)
            $client.ReceiveTimeout = 1500
            $stream = $client.GetStream()
            $ping = [Text.Encoding]::ASCII.GetBytes("zPING`0")
            $stream.Write($ping, 0, $ping.Length)
            $reply = [System.IO.BinaryReader]::new($stream).ReadBytes(5)
            if ([Text.Encoding]::ASCII.GetString($reply) -eq "PONG`0") { break }
        } catch {
            if ($i -eq 119) { throw 'ClamAV did not become ready. Check the scanner logs.' }
        } finally { $client.Dispose() }
        Start-Sleep -Seconds 2
    }
    if ($i -eq 120) { throw 'ClamAV did not return PONG.' }
}
Write-Output 'Local storage servers ready. Run the local storage integration tests to initialise buckets.'
