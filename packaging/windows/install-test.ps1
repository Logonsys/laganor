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

function Wait-Healthy([int]$Port) {
    for ($i = 0; $i -lt 60; $i++) {
        try {
            $response = Invoke-WebRequest -Uri "https://localhost:$Port/healthz" -SkipCertificateCheck -UseBasicParsing -TimeoutSec 5
            if ($response.StatusCode -eq 200) { return $true }
        } catch {
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

$taken = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 9555)
$taken.Start()
$refusedLog = Join-Path ([IO.Path]::GetTempPath()) 'laganor-install-refused.log'
$refused = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msiPath`"", '/qn', '/norestart', 'PORT=9555', '/l*v', "`"$refusedLog`"") -Wait -PassThru
$taken.Stop()
if ($refused.ExitCode -eq 0) { Fail 'the installation went on although PORT=9555 is taken' }
if (-not (Select-String -Path $refusedLog -Pattern 'port 9555 given with PORT is in use' -Quiet)) { Get-Content $refusedLog -Tail 40 | Write-Host; Fail 'the log does not say why PORT=9555 was refused' }
if (Get-Service laganord -ErrorAction SilentlyContinue) { Fail 'the refused installation left the service behind' }

$holder = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 8443)
$holder.Start()
$install = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msiPath`"", '/qn', '/norestart', '/l*v', "`"$log`"") -Wait -PassThru
$holder.Stop()
if ($install.ExitCode -ne 0) { Get-Content $log -Tail 60 | Write-Host; Fail "msiexec /i exited with $($install.ExitCode)" }
$moved = Select-String -Path $log -Pattern 'port 8443 is in use by .*; the console listens on port (\d+) instead' | Select-Object -First 1
if ($null -eq $moved) { Fail 'the log does not say which port the console took' }
$port = [int]$moved.Matches[0].Groups[1].Value
if ($port -le 8443) { Fail "the console took port $port" }

$address = Join-Path $data 'console.url'
if (-not (Test-Path $address)) { Fail 'console.url was not created' }
if (-not (Select-String -Path $address -Pattern "^URL=https://localhost:$port/$" -Quiet)) { Fail "console.url does not point at port ${port}: $(Get-Content $address -Raw)" }
$writers = (Get-Acl $address).Access | Where-Object { $_.IdentityReference.Value -eq 'NT SERVICE\laganord' -and $_.FileSystemRights -match 'Write' }
if ($null -eq $writers) { Fail 'the service account may not rewrite console.url' }
$menu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Laganor'
foreach ($shortcut in 'Laganor console.lnk', 'Laganor setup token.lnk') {
    if (-not (Test-Path (Join-Path $menu $shortcut))) { Fail "the Start menu has no $shortcut" }
}

$service = Get-CimInstance Win32_Service -Filter "Name='laganord'"
if ($null -eq $service) { Fail 'the laganord service was not installed' }
if ($service.StartName -ne 'NT SERVICE\laganord') { Fail "the service runs as $($service.StartName)" }
if ($service.StartMode -ne 'Auto') { Fail "the service start mode is $($service.StartMode)" }
$delayed = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\laganord').DelayedAutostart
if ($delayed -ne 1) { Fail 'the service is not set to delayed automatic start' }
$failure = & sc.exe qfailure laganord
if (-not ($failure -match 'RESTART')) { Fail 'the service has no restart recovery actions' }

if (-not (Wait-Healthy $port)) { Fail "the service did not answer /healthz on port $port within 120 seconds" }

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
if (-not (Wait-Healthy $port)) { Fail 'the service did not come back after a restart' }

$uninstall = Start-Process msiexec.exe -ArgumentList @('/x', "`"$msiPath`"", '/qn', '/norestart') -Wait -PassThru
if ($uninstall.ExitCode -ne 0) { Fail "msiexec /x exited with $($uninstall.ExitCode)" }
if (Get-Service laganord -ErrorAction SilentlyContinue) { Fail 'the service is still installed after removal' }
if (Test-Path "$env:ProgramFiles\Laganor\server\laganord.exe") { Fail 'the program files are still there after removal' }
if (-not (Test-Path (Join-Path $private 'secrets.vault'))) { Fail 'removal deleted the vault' }

Write-Host "Windows install test passed: $server"
