param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('health', 'ping', 'reload', 'list_tabs', 'open_tab', 'close_tab', 'navigate', 'pop_torus', 'click', 'hover', 'inspect', 'get_text')]
    [string]$Action,
    [string]$Url,
    [int]$TabId,
    [string]$UrlContains,
    [string]$ClickText,
    [string]$ClickSelector,
    [int]$WaitMs = 15000,
    [int]$Port = 18765
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$token = (Get-Content -Raw (Join-Path $baseDir 'token.txt')).Trim()

$wc = New-Object System.Net.WebClient
$wc.Proxy = $null
$wc.Encoding = [System.Text.Encoding]::UTF8

if ($Action -eq 'health') {
    $wc.DownloadString("http://127.0.0.1:$Port/health")
    return
}

$params = @{}
if ($Url)           { $params.url = $Url }
if ($TabId -gt 0)   { $params.tabId = $TabId }
if ($UrlContains)   { $params.urlContains = $UrlContains }
if ($ClickText)     { $params.clickText = $ClickText }
if ($ClickSelector) { $params.clickSelector = $ClickSelector }
if ($WaitMs -gt 0)  { $params.waitMs = $WaitMs }

$body = @{ action = $Action; params = $params; timeoutMs = ($WaitMs + 30000) } | ConvertTo-Json -Depth 8 -Compress
$wc.Headers.Add('X-EdgePipe-Token', $token)
$wc.Headers.Add('Content-Type', 'application/json; charset=utf-8')
$wc.UploadString("http://127.0.0.1:$Port/cmd", 'POST', $body)