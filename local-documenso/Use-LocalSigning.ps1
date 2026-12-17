# Run in the terminal that will start the Development API. No persistent environment changes.
if ($env:ASPNETCORE_ENVIRONMENT -ne 'Development') { throw 'Set ASPNETCORE_ENVIRONMENT to Development first.' }
$settings = Get-Content -LiteralPath "$PSScriptRoot/.local/settings.env" -Raw | ConvertFrom-StringData
$apiKey = (Get-Content -LiteralPath "$PSScriptRoot/.local/apikey.txt" -Raw -ErrorAction Stop).Trim()
if (!$apiKey -or !$settings.WEBHOOK_SECRET -or !$settings.SEAL_SHA256) { throw 'Missing local signing configuration.' }
$env:ElectronicSignature__Provider = 'Documenso'
$env:ElectronicSignature__Documenso__BaseUrl = 'http://localhost:4311'
$env:ElectronicSignature__Documenso__ReturnOrigin = 'http://localhost:5173'
$env:ElectronicSignature__Documenso__ApiKey = $apiKey
$env:ElectronicSignature__Documenso__WebhookSecret = $settings.WEBHOOK_SECRET
$env:ElectronicSignature__Documenso__SealSha256 = $settings.SEAL_SHA256
$env:ElectronicSignature__Documenso__TimestampSignerSha256 = $settings.WK_TSA_PIN
