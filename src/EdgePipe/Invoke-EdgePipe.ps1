param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('health', 'ping', 'reload', 'list_tabs', 'open_tab', 'close_tab', 'navigate', 'pop_torus', 'click', 'hover', 'inspect', 'get_text')]
    [string]$Action,
    [string]$Url,
    [string]$AccountEmail,
    [int]$TabId,
    [string]$UrlContains,
    [string]$ClickText,
    [string]$ClickSelector,
    [int]$WaitMs = 15000,
    [int]$Port = 18765
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$token = (Get-Content -Raw -Encoding UTF8 (Join-Path $baseDir 'token.txt')).Trim()

# Bypass corporate proxy for loopback without using WebClient
[System.Net.WebRequest]::DefaultWebProxy = New-Object System.Net.WebProxy

if ($Action -eq 'health') {
    $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -Method Get -UseBasicParsing -TimeoutSec 10
    Write-Output $resp.Content
    return
}

$params = @{}
if ($Url)           { $params.url = $Url }
if ($PSBoundParameters.ContainsKey('AccountEmail')) { $params.accountEmail = $AccountEmail }
if ($TabId -gt 0)   { $params.tabId = $TabId }
if ($UrlContains)   { $params.urlContains = $UrlContains }
if ($ClickText)     { $params.clickText = $ClickText }
if ($ClickSelector) { $params.clickSelector = $ClickSelector }
if ($WaitMs -gt 0)  { $params.waitMs = $WaitMs }

$timeoutMs = $WaitMs + 30000
$body = @{ action = $Action; params = $params; timeoutMs = $timeoutMs } | ConvertTo-Json -Depth 8 -Compress
$bodyBytes = [System.Text.Encoding]::UTF8.GetBytes($body)
$headers = @{ 'X-EdgePipe-Token' = $token }
$resp = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/cmd" -Method Post -Headers $headers `
    -ContentType 'application/json; charset=utf-8' -Body $bodyBytes -UseBasicParsing -TimeoutSec ([int]($timeoutMs / 1000) + 10)
Write-Output $resp.Content
