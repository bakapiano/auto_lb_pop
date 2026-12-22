param(
    [int]$Port = 18765,
    [string]$DefaultAccountEmail = '',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$tokenPath = Join-Path $baseDir 'token.txt'
$configPath = Join-Path $baseDir 'extension\config.js'

if ((Test-Path $tokenPath) -and -not $Force) {
    $token = (Get-Content -Raw $tokenPath).Trim()
    Write-Output "Reusing existing token in $tokenPath (pass -Force to rotate)."
} else {
    $bytes = New-Object byte[] 16
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $token = ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''
    [System.IO.File]::WriteAllText($tokenPath, $token, [System.Text.UTF8Encoding]::new($false))
    Write-Output "Generated new token in $tokenPath."
}

$escapedEmail = $DefaultAccountEmail.Replace('\', '\\').Replace('"', '\"')
$configJs = @"
self.EDGEPIPE_CONFIG = {
  wsUrl: "ws://127.0.0.1:$Port/ws",
  token: "$token",
  defaultAccountEmail: "$escapedEmail"
};
"@
[System.IO.File]::WriteAllText($configPath, $configJs, [System.Text.UTF8Encoding]::new($false))
Write-Output "Wrote $configPath. Load '$(Join-Path $baseDir 'extension')' as an unpacked extension in Edge, then run Start-EdgePipeBridge.cmd."
