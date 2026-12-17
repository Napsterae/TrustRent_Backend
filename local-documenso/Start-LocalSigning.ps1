$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (!(Test-Path .local/settings.env)) {
        $openssl = (Get-Command openssl -ErrorAction SilentlyContinue).Source
        if (!$openssl) { $openssl = "$env:ProgramFiles/Git/usr/bin/openssl.exe" }
        if (!(Test-Path $openssl)) { throw 'Install OpenSSL or Git for Windows.' }
        New-Item -ItemType Directory -Force .local | Out-Null
        function New-SigningTestSecret {
            $value = & $openssl rand -hex 32
            if ($LASTEXITCODE) { throw 'Secret generation failed' }
            return $value
        }
        $env:WK_TEMP_CERT_PASSWORD = New-SigningTestSecret
        & $openssl req -x509 -newkey rsa:3072 -days 180 -sha256 -subj '/CN=WeKaza LOCAL TEST ONLY' -addext 'keyUsage=critical,digitalSignature' -passout env:WK_TEMP_CERT_PASSWORD -keyout .local/key.pem -out .local/public.pem
        if ($LASTEXITCODE) { throw 'Certificate generation failed' }
        & $openssl pkcs12 -export -in .local/public.pem -inkey .local/key.pem -passin env:WK_TEMP_CERT_PASSWORD -passout env:WK_TEMP_CERT_PASSWORD -out .local/test.p12
        if ($LASTEXITCODE) { throw 'PKCS12 generation failed' }
        $pin = (& $openssl x509 -in .local/public.pem -noout -fingerprint -sha256).Split('=')[-1].Replace(':','')
        @(
            "DB_PASSWORD=$(New-SigningTestSecret)"
            "AUTH_SECRET=$(New-SigningTestSecret)"
            "ENC_KEY=$(New-SigningTestSecret)"
            "ENC_SECONDARY=$(New-SigningTestSecret)"
            "P12_BASE64=$([Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path .local/test.p12))))"
            "P12_PASSWORD=$env:WK_TEMP_CERT_PASSWORD"
            "SEAL_SHA256=$pin"
            "WEBHOOK_SECRET=$(New-SigningTestSecret)"
        ) | Set-Content -Encoding ascii .local/settings.env
    }
    docker compose --env-file .local/settings.env up -d
    if ($LASTEXITCODE) { throw 'Docker Compose failed' }
    Write-Output 'Local test service http://localhost:4311 and inbox http://localhost:8431'
} finally {
    Remove-Item Env:WK_TEMP_CERT_PASSWORD -ErrorAction SilentlyContinue
    Pop-Location
}
