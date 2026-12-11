param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$Msi,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$msiPath = (Resolve-Path $Msi).Path
$sha256 = (Get-FileHash -Algorithm SHA256 -Path $msiPath).Hash
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msiPath, 0)
$view = $database.OpenView("SELECT Value FROM Property WHERE Property = 'ProductCode'")
$view.Execute()
$productCode = $view.Fetch().StringData(1)
$view.Close()

$target = Join-Path $OutputDirectory "manifests\l\Logonsys\Laganor\$Version"
New-Item -ItemType Directory -Force -Path $target | Out-Null
Get-ChildItem -Path $PSScriptRoot -Filter '*.yaml' | ForEach-Object {
    $content = (Get-Content -Raw -Path $_.FullName).Replace('${VERSION}', $Version).Replace('${SHA256}', $sha256).Replace('${PRODUCT_CODE}', $productCode)
    [IO.File]::WriteAllText((Join-Path $target $_.Name), $content, (New-Object Text.UTF8Encoding($false)))
}
$target
