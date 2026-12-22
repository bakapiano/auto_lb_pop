param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$PrUrl,
    [string]$AccountEmail = '',
    [int]$Port = 18765
)

$ErrorActionPreference = 'Stop'
$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
& (Join-Path $baseDir 'Invoke-EdgePipe.ps1') -Action pop_torus -Url $PrUrl -AccountEmail $AccountEmail -WaitMs 15000 -Port $Port
