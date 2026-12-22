param(
    [Parameter(Mandatory = $true)][string]$SubscriptionId,
    [Parameter(Mandatory = $true)][string]$ResourceGroup,
    [Parameter(Mandatory = $true)][string]$ParametersFile,
    [string]$Location = 'westus2'
)

$ErrorActionPreference = 'Stop'
$bicepPath = Join-Path $PSScriptRoot 'main.bicep'

az group create --subscription $SubscriptionId --name $ResourceGroup --location $Location -o none
az deployment group create `
    --subscription $SubscriptionId `
    --resource-group $ResourceGroup `
    --name "pr-pop-listener-$(Get-Date -Format 'yyyyMMdd-HHmmss')" `
    --template-file $bicepPath `
    --parameters "@$ParametersFile" `
    -o table
