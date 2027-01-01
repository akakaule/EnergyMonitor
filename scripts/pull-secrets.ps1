<#
.SYNOPSIS
    Copies the Eloverblik and Telegram tokens, the Sensibo API key and the Shelly Cloud keys from Key Vault into the web
    project's user secrets. The Sensibo and Shelly keys are optional: each is skipped when the vault does not have it.

.DESCRIPTION
    For a development workstation. Requires `az login` with read access to the vault's secrets.
    The tokens are piped to `dotnet user-secrets` on stdin, so they never appear on a command line,
    and other user secrets are kept. Run it again after a token is renewed in the vault.

.EXAMPLE
    ./scripts/pull-secrets.ps1 -RealUpstreams
#>
param(
    [string] $Vault = 'kv-em-dev-skljlmd6ey75m',
    # Also set UseRealUpstreams=true on the AppHost, so `aspire run` talks to the real services
    # instead of the fakes.
    [switch] $RealUpstreams,
    [string] $Project = (Join-Path $PSScriptRoot '..\src\EnergyMonitor.Web')
)

$ErrorActionPreference = 'Stop'

function Get-VaultSecret([string] $Name) {
    $value = az keyvault secret show --vault-name $Vault --name $Name --query value -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($value)) {
        throw "Could not read '$Name' from Key Vault '$Vault'. Run 'az login' with an account that can read its secrets."
    }
    return $value.Trim()
}

$secrets = [ordered]@{}
foreach ($name in 'Eloverblik--RefreshToken', 'Telegram--BotToken') {
    $secrets[$name -replace '--', ':'] = Get-VaultSecret $name
}
$sensibo = az keyvault secret show --vault-name $Vault --name 'Sensibo--ApiKey' --query value -o tsv 2>$null
if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($sensibo)) {
    $secrets['Sensibo:ApiKey'] = $sensibo.Trim()
}
$sensibo = $null
foreach ($name in 'Shelly--AuthKey', 'Shelly--Properties--hjem--AuthKey') {
    $shelly = az keyvault secret show --vault-name $Vault --name $name --query value -o tsv 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($shelly)) {
        $secrets[$name -replace '--', ':'] = $shelly.Trim()
    }
}
$shelly = $null
$stored = @($secrets.Keys) -join ', '

$secrets | ConvertTo-Json -Compress | dotnet user-secrets set --project $Project | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'dotnet user-secrets set failed.' }
$secrets.Clear()

if ($RealUpstreams) {
    dotnet user-secrets set --project (Join-Path $PSScriptRoot '..\src\EnergyMonitor.AppHost') UseRealUpstreams true | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'dotnet user-secrets set failed.' }
}

Write-Host "Stored $stored from '$Vault' in the user secrets of $(Split-Path -Leaf (Resolve-Path $Project))."
if ($RealUpstreams) { Write-Host 'Set UseRealUpstreams=true on the AppHost.' }
