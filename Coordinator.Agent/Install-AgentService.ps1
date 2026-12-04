param(
	[Parameter(Mandatory = $true)]
	[string]$PublishedDirectory
)

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
	throw 'Run this installer from an elevated PowerShell session.'
}

$serviceName = 'TeamConnectCoordinatorAgent'
$legacyServiceName = 'EasyConnectCoordinatorAgent'
$source = (Resolve-Path $PublishedDirectory).Path
$executable = Join-Path $source 'TeamConnect.Coordinator.Agent.exe'
$configDirectory = Join-Path $env:ProgramData 'TeamConnect\Agent'
$configPath = Join-Path $configDirectory 'appsettings.json'
$legacyConfigPath = Join-Path $env:ProgramData 'EasyConnect\Agent\appsettings.json'
if (-not (Test-Path $executable)) {
	throw "Published agent executable not found: $executable"
}
if (-not (Test-Path $configPath) -and (Test-Path $legacyConfigPath)) {
	New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
	Copy-Item $legacyConfigPath $configPath
}
if (-not (Test-Path $configPath)) {
	throw "Create and secure the agent configuration before installation: $configPath"
}

$installDirectory = Join-Path $env:ProgramFiles 'TeamConnect\CoordinatorAgent'
New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $installDirectory -Recurse -Force

& icacls.exe $configPath /inheritance:r /grant:r '*S-1-5-18:(F)' '*S-1-5-32-544:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) {
	throw 'Could not restrict the agent configuration file permissions.'
}

$servicePath = Join-Path $installDirectory 'TeamConnect.Coordinator.Agent.exe'
$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
$legacyService = Get-Service -Name $legacyServiceName -ErrorAction SilentlyContinue
if ($null -ne $service) {
	Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
}
if ($null -ne $legacyService) {
	Stop-Service -Name $legacyServiceName -Force -ErrorAction SilentlyContinue
}

if ($null -eq $service) {
	New-Service -Name $serviceName `
		-DisplayName 'TeamConnect Coordinator Agent' `
		-Description 'Reports local RDP session status to the TeamConnect Coordinator.' `
		-BinaryPathName ('"{0}"' -f $servicePath) `
		-StartupType Automatic | Out-Null
} else {
	& sc.exe config $serviceName binPath= ('"{0}"' -f $servicePath) start= auto DisplayName= 'TeamConnect Coordinator Agent' | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw 'Could not update the TeamConnect Coordinator Agent service.'
	}
}

if ($null -ne $legacyService) {
	& sc.exe delete $legacyServiceName | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw 'Could not remove the legacy EasyConnect Coordinator Agent service.'
	}
}

Start-Service -Name $serviceName
Get-Service -Name $serviceName | Select-Object Name, Status, StartType
