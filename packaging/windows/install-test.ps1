param(
    [Parameter(Mandatory = $true)][string]$Msi
)

$ErrorActionPreference = 'Stop'
$msiPath = (Resolve-Path $Msi).Path
$log = Join-Path ([IO.Path]::GetTempPath()) 'laganor-install.log'
$data = Join-Path $env:ProgramData 'Laganor'

function Fail([string]$message) {
    Write-Error "install test failed: $message" -ErrorAction Continue
    Get-WinEvent -LogName Application -MaxEvents 30 -ErrorAction SilentlyContinue | Where-Object { $_.ProviderName -like '*laganor*' -or $_.Message -like '*laganor*' } | Format-List TimeCreated, Message | Out-String | Write-Host
    exit 1
}

function Wait-Healthy {
    for ($i = 0; $i -lt 60; $i++) {
        try {
            $response = Invoke-WebRequest -Uri 'https://localhost:8443/healthz' -SkipCertificateCheck -UseBasicParsing -TimeoutSec 5
            if ($response.StatusCode -eq 200) { return $true }
        } catch {
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

$install = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msiPath`"", '/qn', '/norestart', '/l*v', "`"$log`"") -Wait -PassThru
if ($install.ExitCode -ne 0) { Get-Content $log -Tail 60 | Write-Host; Fail "msiexec /i exited with $($install.ExitCode)" }

$service = Get-CimInstance Win32_Service -Filter "Name='laganord'"
if ($null -eq $service) { Fail 'the laganord service was not installed' }
if ($service.StartName -ne 'NT SERVICE\laganord') { Fail "the service runs as $($service.StartName)" }
if ($service.StartMode -ne 'Auto') { Fail "the service start mode is $($service.StartMode)" }
$delayed = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\laganord').DelayedAutostart
if ($delayed -ne 1) { Fail 'the service is not set to delayed automatic start' }
$failure = & sc.exe qfailure laganord
if (-not ($failure -match 'RESTART')) { Fail 'the service has no restart recovery actions' }

if (-not (Wait-Healthy)) { Fail 'the service did not answer /healthz within 120 seconds' }

$server = & "$env:ProgramFiles\Laganor\server\laganord.exe" --version
$cli = & "$env:ProgramFiles\Laganor\cli\laganor.exe" --version
if ($server -ne $cli) { Fail "laganord ($server) and laganor ($cli) differ" }

$env:LAGANOR_SECRETS__PRIVATEDIRECTORYACCOUNTS__0 = 'NT SERVICE\laganord'
$token = & "$env:ProgramFiles\Laganor\cli\laganor.exe" local setup-token
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace(($token -join ''))) { Fail 'laganor local setup-token did not show the token' }

$private = Join-Path $data 'private'
if (-not (Test-Path (Join-Path $private 'secrets.vault'))) { Fail 'the vault was not created' }
if (-not (Test-Path (Join-Path $private 'secrets.vault.dpapi'))) { Fail 'the vault key is not protected with DPAPI' }
$acl = Get-Acl $private
if (-not $acl.AreAccessRulesProtected) { Fail 'the private directory inherits permissions' }
$names = $acl.Access | ForEach-Object { $_.IdentityReference.Value }
if ($names -notcontains 'NT SERVICE\laganord') { Fail 'the service account has no access to the private directory' }
if ($names | Where-Object { $_ -like '*Users' -or $_ -eq 'Everyone' }) { Fail "the private directory grants: $($names -join ', ')" }
$staging = Get-Acl (Join-Path $data 'staging')
if (($staging.Access | ForEach-Object { $_.IdentityReference.Value }) -notcontains 'NT SERVICE\laganord') { Fail 'the service account cannot write to staging' }

Restart-Service laganord
if (-not (Wait-Healthy)) { Fail 'the service did not come back after a restart' }

$uninstall = Start-Process msiexec.exe -ArgumentList @('/x', "`"$msiPath`"", '/qn', '/norestart') -Wait -PassThru
if ($uninstall.ExitCode -ne 0) { Fail "msiexec /x exited with $($uninstall.ExitCode)" }
if (Get-Service laganord -ErrorAction SilentlyContinue) { Fail 'the service is still installed after removal' }
if (Test-Path "$env:ProgramFiles\Laganor\server\laganord.exe") { Fail 'the program files are still there after removal' }
if (-not (Test-Path (Join-Path $private 'secrets.vault'))) { Fail 'removal deleted the vault' }

Write-Host "Windows install test passed: $server"
