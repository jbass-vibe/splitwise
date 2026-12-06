<#
.SYNOPSIS
  Provisions the Local Splitwise ASP.NET Core (.NET 10) site in Windows 11 IIS
  alongside HomeBudget on port 8081 (HTTP) and 8444 (HTTPS), sets hardened NTFS ACLs
  on C:\inetpub\Splitwise and C:\ProgramData\Splitwise, and scopes Windows Firewall
  to Private-profile LocalSubnet only.
.PARAMETER CertThumbprint
  Optional X.509 certificate thumbprint in Cert:\LocalMachine\My to bind on HTTPS port 8444.
  If omitted, the script searches for a certificate matching CN=splitwise.local or SAN splitwise.local.
#>
param(
    [string]$CertThumbprint = ""
)

$ErrorActionPreference = "Stop"

$SiteName = "Splitwise"
$AppPoolName = "Splitwise"
$PublishPath = "C:\inetpub\Splitwise"
$DataPath = "C:\ProgramData\Splitwise"
$BackupPath = "C:\ProgramData\Splitwise\Backups"
$KeysPath = "C:\ProgramData\Splitwise\keys"
$CertsPath = "C:\ProgramData\Splitwise\certs"
$HttpPort = 8081
$HttpsPort = 8444

Write-Host "1. Creating publish, data, backup, keys, and certs directories..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $PublishPath | Out-Null
New-Item -ItemType Directory -Force -Path $DataPath | Out-Null
New-Item -ItemType Directory -Force -Path $BackupPath | Out-Null
New-Item -ItemType Directory -Force -Path $KeysPath | Out-Null
New-Item -ItemType Directory -Force -Path $CertsPath | Out-Null

Import-Module WebAdministration

Write-Host "2. Configuring IIS Application Pool ($AppPoolName)..." -ForegroundColor Cyan
if (-not (Test-Path "IIS:\AppPools\$AppPoolName")) {
    New-WebAppPool -Name $AppPoolName | Out-Null
}
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name "managedRuntimeVersion" -Value ""
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name "startMode" -Value "AlwaysRunning"

Write-Host "3. Configuring IIS Website ($SiteName) on HTTP Port $HttpPort..." -ForegroundColor Cyan
if (Test-Path "IIS:\Sites\$SiteName") {
    Remove-Website -Name $SiteName
}
New-Website -Name $SiteName -Port $HttpPort -PhysicalPath $PublishPath -ApplicationPool $AppPoolName -Force | Out-Null

# Bind HTTPS on port 8444 if a matching certificate is provided or already imported in LocalMachine\My
if ([string]::IsNullOrWhiteSpace($CertThumbprint)) {
    $matchedCert = Get-ChildItem -Path Cert:\LocalMachine\My |
        Where-Object { $_.Subject -like "*splitwise.local*" -or ($_.DnsNameList.Unicode -contains "splitwise.local") } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1
    if ($null -ne $matchedCert) {
        $CertThumbprint = $matchedCert.Thumbprint
    }
}

if (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
    Write-Host "   Binding HTTPS Port $HttpsPort with certificate $CertThumbprint..." -ForegroundColor Cyan
    if (-not (Get-WebBinding -Name $SiteName -Protocol "https" -Port $HttpsPort -ErrorAction SilentlyContinue)) {
        New-WebBinding -Name $SiteName -Protocol "https" -Port $HttpsPort -IPAddress "*" | Out-Null
    }
    $binding = Get-WebBinding -Name $SiteName -Protocol "https" -Port $HttpsPort
    $binding.AddSslCertificate($CertThumbprint, "My")
} else {
    Write-Host "   No splitwise.local certificate found in Cert:\LocalMachine\My yet; skipping HTTPS :$HttpsPort binding (see docs/https_setup_runbook.md)." -ForegroundColor Yellow
}

Write-Host "4. Applying hardened NTFS permissions to $PublishPath and $DataPath..." -ForegroundColor Cyan
icacls $PublishPath /grant "IIS AppPool\${AppPoolName}:(OI)(CI)RX" /T | Out-Null

icacls $DataPath /inheritance:r | Out-Null
icacls $DataPath /grant "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "IIS AppPool\${AppPoolName}:(OI)(CI)M" /T | Out-Null

Write-Host "5. Configuring LAN-Only Windows Defender Firewall Rules (Private Profile, LocalSubnet)..." -ForegroundColor Cyan
foreach ($port in @($HttpPort, $HttpsPort)) {
    $FirewallRuleName = "Splitwise-LAN-Port-$port"
    Remove-NetFirewallRule -DisplayName $FirewallRuleName -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName $FirewallRuleName `
        -Direction Inbound `
        -Action Allow `
        -Protocol TCP `
        -LocalPort $port `
        -Profile Private `
        -RemoteAddress LocalSubnet | Out-Null
}

Start-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
Start-Website -Name $SiteName -ErrorAction SilentlyContinue

Write-Host "Local Splitwise deployed:" -ForegroundColor Green
Write-Host "  HTTP : http://localhost:$HttpPort" -ForegroundColor Green
if (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
    Write-Host "  HTTPS: https://splitwise.local:$HttpsPort" -ForegroundColor Green
}
