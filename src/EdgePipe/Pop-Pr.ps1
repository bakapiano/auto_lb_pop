param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$PrUrl,
    [string]$AccountEmail = '',
    [int]$Port = 18765
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$token = (Get-Content -Raw (Join-Path $baseDir 'token.txt')).Trim()

$wc = New-Object System.Net.WebClient
$wc.Proxy = $null
$wc.Encoding = [System.Text.Encoding]::UTF8
$wc.Headers.Add('X-EdgePipe-Token', $token)
$wc.Headers.Add('Content-Type', 'application/json; charset=utf-8')
$body = @{
    action = 'pop_torus'
    params = @{ url = $PrUrl; accountEmail = $AccountEmail; waitMs = 15000 }
    timeoutMs = 50000
} | ConvertTo-Json -Depth 6 -Compress
$wc.UploadString("http://127.0.0.1:$Port/cmd", 'POST', $body)
