param(
    [Parameter(Mandatory = $true)][string]$Version
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$prefix = ($Version -split '-', 2)[0]
$suffix = if ($Version.Contains('-')) { ($Version -split '-', 2)[1] } else { '' }
if ($prefix -notmatch '^\d+\.\d+\.\d+$') {
    throw "The version '$Version' must start with major.minor.patch."
}

$publish = Join-Path $root 'artifacts\publish\win-x64'
if (Test-Path $publish) {
    Remove-Item -Recurse -Force $publish
}

$server = Join-Path $publish 'server'
$cli = Join-Path $publish 'cli'
dotnet publish (Join-Path $root 'src\Laganor.Server\Laganor.Server.csproj') -c Release -r win-x64 --self-contained true "-p:VersionPrefix=$prefix" "-p:VersionSuffix=$suffix" -o $server
if ($LASTEXITCODE -ne 0) { throw 'Publishing laganord failed.' }
dotnet publish (Join-Path $root 'src\Laganor.Cli\Laganor.Cli.csproj') -c Release -r win-x64 --self-contained true "-p:VersionPrefix=$prefix" "-p:VersionSuffix=$suffix" -o $cli
if ($LASTEXITCODE -ne 0) { throw 'Publishing laganor failed.' }
Get-ChildItem -Path $publish -Recurse -Filter '*.pdb' | Remove-Item -Force

$actions = Join-Path $root 'artifacts\installer-actions'
dotnet build (Join-Path $PSScriptRoot 'CustomActions\LaganorActions.csproj') -c Release -o $actions
if ($LASTEXITCODE -ne 0) { throw 'Building the installer custom actions failed.' }

$output = Join-Path $root 'artifacts\packages'
dotnet build (Join-Path $PSScriptRoot 'Laganor.Installer.wixproj') -c Release `
    "-p:LaganorVersion=$Version" "-p:LaganorMsiVersion=$prefix" `
    "-p:LaganorServerDirectory=$server" "-p:LaganorCliDirectory=$cli" "-p:LaganorActionsDirectory=$actions" `
    "-p:OutputPath=$output\"
if ($LASTEXITCODE -ne 0) { throw 'Building the MSI failed.' }
Get-ChildItem -Path $output -Filter '*.msi'
