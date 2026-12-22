param([int]$Port = 18765)
$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$token = (Get-Content -Raw (Join-Path $baseDir 'token.txt')).Trim()
$logPath = Join-Path $baseDir 'bridge.log'
Add-Type -Path (Join-Path $baseDir 'EdgePipeServer.cs') -ReferencedAssemblies 'System.Web.Extensions'
$srv = New-Object EdgePipeServer($Port, $token, $logPath)
$srv.Start()