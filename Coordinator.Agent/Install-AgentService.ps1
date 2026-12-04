param(
	[Parameter(Mandatory = $true)]
	[string]$PublishedDirectory
)

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
	throw 'Run this installer from an elevated PowerShell session.'
}

$source = (Resolve-Path $PublishedDirectory).Path
$executable = Join-Path $source 'EasyConnect.Coordinator.Agent.exe'
$configPath = Join-Path $env:ProgramData 'EasyConnect\Agent\appsettings.json'
if (-not (Test-Path $executable)) {
	throw "Published agent executable not found: $executable"
}
if (-not (Test-Path $configPath)) {
	throw "Create and secure the agent configuration before installation: $configPath"
}

$installDirectory = Join-Path $env:ProgramFiles 'EasyConnect\CoordinatorAgent'
New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $installDirectory -Recurse -Force

& icacls.exe $configPath /inheritance:r /grant:r '*S-1-5-18:(F)' '*S-1-5-32-544:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) {
	throw 'Could not restrict the agent configuration file permissions.'
}

$servicePath = Join-Path $installDirectory 'EasyConnect.Coordinator.Agent.exe'
$service = Get-Service -Name 'EasyConnectCoordinatorAgent' -ErrorAction SilentlyContinue
if ($null -eq $service) {
	New-Service -Name 'EasyConnectCoordinatorAgent' `
		-DisplayName 'EasyConnect Coordinator Agent' `
		-Description 'Reports local RDP session status to the EasyConnect Coordinator.' `
		-BinaryPathName ('"{0}"' -f $servicePath) `
		-StartupType Automatic | Out-Null
} else {
	Stop-Service -Name $service.Name -Force -ErrorAction SilentlyContinue
	& sc.exe config EasyConnectCoordinatorAgent binPath= ('"{0}"' -f $servicePath) start= auto | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw 'Could not update the existing Coordinator Agent service.'
	}
}

Start-Service -Name 'EasyConnectCoordinatorAgent'
Get-Service -Name 'EasyConnectCoordinatorAgent' | Select-Object Name, Status, StartType
