param(
	[Parameter(Mandatory = $true)]
	[string]$PublishedDirectory,

	[ValidateSet('LocalService', 'NetworkService', 'LocalSystem')]
	[string]$ServiceAccount = 'LocalService',

	# Firewall profiles the inbound rule applies to. All by default: a VPN connection can put the Coordinator's
	# network into the Public profile. The rule is limited to the Coordinator addresses, the port and the Agent anyway.
	[ValidateSet('Domain', 'Private', 'Public')]
	[string[]]$FirewallProfile = @('Domain', 'Private', 'Public')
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
$installDirectory = Join-Path $env:ProgramFiles 'TeamConnect\CoordinatorAgent'
if (-not (Test-Path $executable)) {
	throw "Published agent executable not found: $executable"
}
if (-not (Test-Path $configPath)) {
	$exampleConfigPath = Join-Path $source 'appsettings.example.json'
	if (-not (Test-Path $exampleConfigPath)) {
		throw "Agent configuration template not found: $exampleConfigPath"
	}
	New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
	Copy-Item $exampleConfigPath $configPath
	throw "Created a new configuration template at $configPath. Configure the machine ID, certificates, and coordinator IP, then rerun this installer. The legacy EasyConnect configuration was left untouched."
}

# The service control manager knows the built-in service accounts only by these English names, on every Windows
# language. The localised name (e.g. German "Lokaler Dienst") is taken for an ordinary account that needs a
# password, and the service then fails to log on and start.
$serviceIdentity = switch ($ServiceAccount) {
	'LocalService' { 'NT AUTHORITY\LocalService' }
	'NetworkService' { 'NT AUTHORITY\NetworkService' }
	'LocalSystem' { 'LocalSystem' }
}
$serviceAccountSid = switch ($ServiceAccount) {
	'LocalService' { 'S-1-5-19' }
	'NetworkService' { 'S-1-5-20' }
	'LocalSystem' { 'S-1-5-18' }
}
# Only for messages, in the Windows language.
$serviceAccountDisplayName = ([System.Security.Principal.SecurityIdentifier]::new($serviceAccountSid)).Translate([System.Security.Principal.NTAccount]).Value

$configuration = Get-Content -Path $configPath -Raw | ConvertFrom-Json
$agentSettings = $configuration.Agent
if ($null -eq $agentSettings -or $agentSettings.ListenPort -lt 1 -or $agentSettings.ListenPort -gt 65535) {
	throw 'Agent ListenPort must be configured between 1 and 65535.'
}
$listenAddress = $null
$agentCertificatePin = if ([string]::IsNullOrWhiteSpace($agentSettings.AgentCertificateThumbprint)) {
	$agentSettings.AgentCertificateSha256
} else {
	$agentSettings.AgentCertificateThumbprint
}
if ([string]::IsNullOrWhiteSpace($agentSettings.MachineId) -or
	-not [System.Net.IPAddress]::TryParse($agentSettings.ListenAddress, [ref]$listenAddress) -or
	$agentCertificatePin -notmatch '^(?:[0-9A-Fa-f]{40}|[0-9A-Fa-f]{64})$' -or
	[System.Uri]::CheckHostName($agentSettings.CoordinatorCertificateDnsName) -ne [System.UriHostNameType]::Dns -or
	[string]::IsNullOrWhiteSpace($agentSettings.CoordinatorCertificateIssuer)) {
	throw 'Set the machine ID, listener IP, Agent certificate thumbprint, Coordinator DNS name, and Coordinator certificate issuer before installing the agent.'
}
$allowedAddresses = @($agentSettings.AllowedCoordinatorAddresses)
if ($allowedAddresses.Count -eq 0) {
	throw 'Configure at least one AllowedCoordinatorAddresses IP before installing the agent.'
}
foreach ($address in $allowedAddresses) {
	$parsedAddress = $null
	if (-not [System.Net.IPAddress]::TryParse($address, [ref]$parsedAddress)) {
		throw "Allowed coordinator address is not a valid IP address: $address"
	}
}

& icacls.exe $configPath /inheritance:r /grant:r '*S-1-5-18:(F)' '*S-1-5-32-544:(F)' ("*{0}:(R)" -f $serviceAccountSid) | Out-Null
if ($LASTEXITCODE -ne 0) {
	throw 'Could not restrict the agent configuration file permissions.'
}

$configuredLogDirectory = [string]$configuration.FileLogging.Directory
if ([string]::IsNullOrWhiteSpace($configuredLogDirectory)) {
	$logDirectory = Join-Path $configDirectory 'logs'
} else {
	$expandedLogDirectory = [Environment]::ExpandEnvironmentVariables($configuredLogDirectory)
	$logDirectory = if ([System.IO.Path]::IsPathRooted($expandedLogDirectory)) {
		$expandedLogDirectory
	} else {
		Join-Path $installDirectory $expandedLogDirectory
	}
}
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
& icacls.exe $logDirectory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)(F)' '*S-1-5-32-544:(OI)(CI)(F)' ("*{0}:(OI)(CI)(M)" -f $serviceAccountSid) | Out-Null
if ($LASTEXITCODE -ne 0) {
	throw 'Could not restrict the agent log directory permissions.'
}

$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
$legacyService = Get-Service -Name $legacyServiceName -ErrorAction SilentlyContinue
if ($null -ne $service) {
	Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
}
if ($null -ne $legacyService) {
	Stop-Service -Name $legacyServiceName -Force -ErrorAction SilentlyContinue
}

New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $installDirectory -Recurse -Force
$servicePath = Join-Path $installDirectory 'TeamConnect.Coordinator.Agent.exe'

$firewallRuleName = 'TeamConnect Coordinator Agent TCP'
Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $firewallRuleName `
	-Direction Inbound -Action Allow -Protocol TCP -LocalPort $agentSettings.ListenPort `
	-RemoteAddress $allowedAddresses -Program $servicePath -Profile $FirewallProfile | Out-Null

# The service account needs to read the Agent certificate's private key, or the service stops right after starting.
# Grant read access to that one key file only; LocalSystem can read it already.
function Get-PrivateKeyFile([System.Security.Cryptography.X509Certificates.X509Certificate2]$certificate) {
	$names = @()
	foreach ($key in @(
			[System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate),
			[System.Security.Cryptography.X509Certificates.ECDsaCertificateExtensions]::GetECDsaPrivateKey($certificate))) {
		if ($null -eq $key) { continue }
		if ($key -is [System.Security.Cryptography.RSACng] -or $key -is [System.Security.Cryptography.ECDsaCng]) {
			$names += $key.Key.UniqueName
		} elseif ($key -is [System.Security.Cryptography.RSACryptoServiceProvider]) {
			$names += $key.CspKeyContainerInfo.UniqueKeyContainerName
		}
	}
	$cryptoDirectory = Join-Path $env:ProgramData 'Microsoft\Crypto'
	foreach ($name in $names | Where-Object { $_ }) {
		foreach ($directory in 'Keys', 'RSA\MachineKeys') {
			$path = Join-Path (Join-Path $cryptoDirectory $directory) $name
			if (Test-Path -LiteralPath $path) { return $path }
		}
	}
	return $null
}

$normalizedPin = ($agentCertificatePin -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
$sha256 = [System.Security.Cryptography.SHA256]::Create()
$agentCertificate = Get-ChildItem Cert:\LocalMachine\My | Where-Object {
	$_.Thumbprint -eq $normalizedPin -or
	[BitConverter]::ToString($sha256.ComputeHash($_.RawData)).Replace('-', '') -eq $normalizedPin
} | Select-Object -First 1
if ($null -eq $agentCertificate) {
	Write-Warning "The Agent certificate $agentCertificatePin is not in Local Computer\Personal. Import it there; the service cannot start without it."
} elseif (-not $agentCertificate.HasPrivateKey) {
	Write-Warning "The Agent certificate $($agentCertificate.Subject) in Local Computer\Personal has no private key. Import it from the PFX file; the service cannot start without it."
} elseif ($ServiceAccount -ne 'LocalSystem') {
	$keyFile = $null
	try { $keyFile = Get-PrivateKeyFile $agentCertificate } catch { }
	if ($keyFile) {
		& icacls.exe $keyFile /grant ("*{0}:(R)" -f $serviceAccountSid) | Out-Null
		if ($LASTEXITCODE -eq 0) {
			Write-Host "Granted $serviceAccountDisplayName read access to the private key of $($agentCertificate.Subject)."
		} else {
			$keyFile = $null
		}
	}
	if (-not $keyFile) {
		Write-Warning "Could not grant $serviceAccountDisplayName read access to the Agent certificate's private key. Grant it in certlm.msc: Personal > Certificates > the Agent certificate > All Tasks > Manage Private Keys."
	}
}

if ($null -eq $service) {
	New-Service -Name $serviceName `
		-DisplayName 'TeamConnect Coordinator Agent' `
		-Description 'Reports local RDP session status to the TeamConnect Coordinator.' `
		-BinaryPathName ('"{0}"' -f $servicePath) `
		-StartupType Automatic | Out-Null
}

$serviceConfigurationOutput = & sc.exe config $serviceName binPath= ('"{0}"' -f $servicePath) start= auto obj= $serviceIdentity DisplayName= 'TeamConnect Coordinator Agent' 2>&1
if ($LASTEXITCODE -ne 0) {
	$serviceConfigurationError = $serviceConfigurationOutput -join [Environment]::NewLine
	throw "Could not configure the TeamConnect Coordinator Agent service to run as $serviceAccountDisplayName (exit code $LASTEXITCODE). $serviceConfigurationError"
}

if ($null -ne $legacyService) {
	& sc.exe delete $legacyServiceName | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw 'Could not remove the legacy EasyConnect Coordinator Agent service.'
	}
}

Start-Service -Name $serviceName
Start-Sleep -Seconds 5
if ((Get-Service -Name $serviceName).Status -ne 'Running') {
	Write-Warning "The service did not keep running. Check the Agent log in $logDirectory and the Windows Application event log."
}
Get-CimInstance Win32_Service -Filter "Name='$serviceName'" | Select-Object Name, StartName, State, StartMode
