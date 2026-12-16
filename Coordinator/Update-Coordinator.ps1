<#
.SYNOPSIS
	Installs or updates the TeamConnect Coordinator in an IIS application directory.

.DESCRIPTION
	Downloads TeamConnect-Coordinator-win-x64.zip from the newest GitHub release (or uses -PackagePath), checks its
	SHA-256 digest, stops the application pool, replaces the binaries and starts the pool again. The previous version
	is kept in "<TargetDirectory>.previous" and restored when the Coordinator answers its health check with a server
	error after the update.

	Kept as they are: coordinator.json, the logs directory (including reservations.json) and every other file that is
	not part of the package. An existing web.config is kept too, unless -ReplaceWebConfig is given.

	Missing -AppPoolName or -TargetDirectory are asked for; the directory defaults to the one IIS uses for the pool.

.EXAMPLE
	.\Update-Coordinator.ps1

.EXAMPLE
	.\Update-Coordinator.ps1 -AppPoolName TeamConnect -TargetDirectory 'C:\inetpub\TeamConnect'

.EXAMPLE
	.\Update-Coordinator.ps1 -AppPoolName TeamConnect -TargetDirectory 'C:\inetpub\TeamConnect' -PackagePath 'C:\Install\TeamConnect-Coordinator-win-x64.zip'
#>
param(
	# The IIS application pool that runs the Coordinator.
	[string]$AppPoolName,

	# The application directory of the Coordinator (where TeamConnect.Coordinator.Api.exe and web.config are).
	[string]$TargetDirectory,

	# Install from an already downloaded Coordinator package instead of downloading it from GitHub.
	[string]$PackagePath,

	# Also consider pre-releases (for example v0.1.0-preview.1) when looking for the newest version.
	[switch]$Prerelease,

	# Reinstall even when the installed version is the same as the newest one.
	[switch]$Force,

	# Replace an existing web.config with the one from the package (it is kept by default, as it may be customised).
	[switch]$ReplaceWebConfig,

	# The Coordinator's /health address for the check after the update, e.g. https://coordinator.example.com/health.
	# Derived from the IIS bindings when not given.
	[string]$HealthUrl
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
	throw 'Run this script from an elevated PowerShell session.'
}

$repository = 'mstrini/TeamConnect'
$assetName = 'TeamConnect-Coordinator-win-x64.zip'
$executableName = 'TeamConnect.Coordinator.Api.exe'
$appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'
if (-not (Test-Path $appcmd)) {
	throw 'IIS is not installed on this computer (appcmd.exe was not found).'
}

function Invoke-Appcmd([string[]]$Arguments) {
	$output = & $appcmd @Arguments 2>&1
	if ($LASTEXITCODE -ne 0) {
		throw "appcmd $($Arguments -join ' ') failed: $($output -join ' ')"
	}
	return $output
}

function Get-VersionText([string]$version) {
	# Drops the build metadata (+commit) that .NET adds to the product version.
	return ($version -split '\+')[0].Trim()
}

function Get-AppPoolState([string]$name) {
	return (Invoke-Appcmd @('list', 'apppool', $name, '/text:state') | Select-Object -First 1).Trim()
}

function Wait-AppPoolState([string]$name, [string]$state) {
	for ($i = 0; $i -lt 60; $i++) {
		if ((Get-AppPoolState $name) -eq $state) { return }
		Start-Sleep -Milliseconds 500
	}
	throw "The application pool '$name' did not reach the state '$state'."
}

# The IIS applications (e.g. "Default Web Site/teamconnect") that run in the pool.
function Get-PoolApplications([string]$name) {
	return @(& $appcmd list app "/apppool.name:$name" '/text:APP.NAME' 2>$null | Where-Object { $_ })
}

# --- Application pool ---------------------------------------------------------------------------------------------

$pools = @(Invoke-Appcmd @('list', 'apppool', '/text:name'))
if (-not $AppPoolName) {
	$suggested = $pools | Where-Object { $_ -match 'TeamConnect|Coordinator' } | Select-Object -First 1
	Write-Host "Application pools: $($pools -join ', ')"
	$answer = Read-Host "Application pool of the Coordinator$(if ($suggested) { " [$suggested]" })"
	$AppPoolName = if ($answer) { $answer.Trim() } else { $suggested }
}
if (-not $AppPoolName -or $pools -notcontains $AppPoolName) {
	throw "The application pool '$AppPoolName' does not exist."
}

$applications = Get-PoolApplications $AppPoolName

# --- Target directory ---------------------------------------------------------------------------------------------

if (-not $TargetDirectory) {
	$suggested = $null
	foreach ($application in $applications) {
		$physicalPath = & $appcmd list vdir "/app.name:$application" '/text:physicalPath' 2>$null | Select-Object -First 1
		if ($physicalPath) {
			$suggested = [Environment]::ExpandEnvironmentVariables($physicalPath.Trim())
			break
		}
	}
	$answer = Read-Host "Coordinator directory$(if ($suggested) { " [$suggested]" })"
	$TargetDirectory = if ($answer) { $answer.Trim().Trim('"') } else { $suggested }
}
if (-not $TargetDirectory) {
	throw 'No target directory was given.'
}
$TargetDirectory = [IO.Path]::GetFullPath($TargetDirectory).TrimEnd('\')
$backupDirectory = "$TargetDirectory.previous"
$installedExecutable = Join-Path $TargetDirectory $executableName

$isInstalled = Test-Path $installedExecutable
if ($isInstalled) {
	$installedVersion = Get-VersionText (Get-Item $installedExecutable).VersionInfo.ProductVersion
	Write-Host "Installed version: $installedVersion"
} else {
	$installedVersion = $null
	if ((Test-Path $TargetDirectory) -and (Get-ChildItem $TargetDirectory -Force | Select-Object -First 1)) {
		$answer = Read-Host "$TargetDirectory contains no Coordinator but other files. Install into it anyway? (y/N)"
		if ($answer -notmatch '^(y|yes|j|ja)$') { return }
	}
	Write-Host "No Coordinator found in $TargetDirectory; it is installed there."
}

# --- Health check -------------------------------------------------------------------------------------------------

# Candidate /health addresses from the bindings of the pool's first application; the host name of a binding when
# there is one, otherwise localhost.
function Get-HealthUrls {
	if ($HealthUrl) { return @($HealthUrl) }
	$urls = @()
	foreach ($application in $applications) {
		$siteName, $path = $application -split '/', 2
		$bindings = (& $appcmd list site $siteName '/text:bindings' 2>$null | Select-Object -First 1) -split ','
		foreach ($binding in $bindings) {
			if ($binding -match '^(?<scheme>https?)/(?<ip>[^:]*):(?<port>\d+):(?<host>.*)$') {
				$hostName = if ($Matches.host) { $Matches.host } else { 'localhost' }
				$port = $Matches.port
				$default = ($Matches.scheme -eq 'http' -and $port -eq '80') -or ($Matches.scheme -eq 'https' -and $port -eq '443')
				$urls += "$($Matches.scheme)://$hostName$(if (-not $default) { ":$port" })/$(if ($path) { "$path/" })health"
			}
		}
		break
	}
	return $urls
}

# Returns $true when the Coordinator answers /health, $false when it answers with a server error (it failed to
# start), and $null when no address could be reached, so the result is unknown.
function Test-CoordinatorHealth {
	foreach ($url in Get-HealthUrls) {
		$status = $null
		for ($attempt = 0; $attempt -lt 3; $attempt++) {
			try {
				$response = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 30
				if ($response.StatusCode -eq 200) {
					Write-Host "Health check passed: $url"
					return $true
				}
			} catch {
				$status = $_.Exception.Response.StatusCode.value__
				if ($status -ge 500) {
					Write-Warning "Health check $url answered $status."
					Start-Sleep -Seconds 3
					continue
				}
				if ($status) { Write-Warning "Health check $url answered $status." }
				else { Write-Warning "Health check $url could not be reached: $($_.Exception.Message)" }
				break
			}
		}
		if ($status -ge 500) { return $false }
	}
	return $null
}

# --- Download -----------------------------------------------------------------------------------------------------

$workDirectory = Join-Path ([IO.Path]::GetTempPath()) ("TeamConnectCoordinatorUpdate-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workDirectory -Force | Out-Null

try {
	if ($PackagePath) {
		$zipPath = (Resolve-Path $PackagePath).Path
	} else {
		[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
		$headers = @{ 'User-Agent' = 'TeamConnect-Coordinator-Updater'; 'Accept' = 'application/vnd.github+json' }
		if ($Prerelease) {
			# Assign first: Windows PowerShell 5.1 passes a JSON array down the pipeline as one object.
			$releases = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases?per_page=20" -Headers $headers
			$release = $releases |
				Where-Object { -not $_.draft -and ($_.assets | Where-Object name -eq $assetName) } |
				Select-Object -First 1
		} else {
			$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases/latest" -Headers $headers
		}
		$asset = $release.assets | Where-Object name -eq $assetName | Select-Object -First 1
		if ($null -eq $release -or $null -eq $asset) {
			throw "No GitHub release with $assetName was found."
		}

		$targetVersion = $release.tag_name -replace '^v', ''
		Write-Host "Newest release:    $targetVersion ($($release.html_url))"
		if (-not $Force -and $targetVersion -eq $installedVersion) {
			Write-Host 'The Coordinator is already up to date.'
			return
		}

		$zipPath = Join-Path $workDirectory $assetName
		Write-Host "Downloading $($asset.browser_download_url) ..."
		$previousProgressPreference = $ProgressPreference
		$ProgressPreference = 'SilentlyContinue'
		try {
			Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -UseBasicParsing -Headers @{ 'User-Agent' = 'TeamConnect-Coordinator-Updater' }
		} finally {
			$ProgressPreference = $previousProgressPreference
		}

		# GitHub reports the SHA-256 digest of release assets; compare it when available.
		if ($asset.digest -match '^sha256:(?<hash>[0-9a-fA-F]{64})$') {
			$actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
			if ($actualHash -ne $Matches.hash) {
				throw 'The downloaded package does not match the SHA-256 digest published by GitHub.'
			}
			Write-Host 'SHA-256 digest verified.'
		}
	}

	$stagingDirectory = Join-Path $workDirectory 'package'
	Expand-Archive -Path $zipPath -DestinationPath $stagingDirectory -Force
	$newExecutable = Join-Path $stagingDirectory $executableName
	if (-not (Test-Path $newExecutable)) {
		throw "The package does not contain $executableName."
	}
	$packageVersion = Get-VersionText (Get-Item $newExecutable).VersionInfo.ProductVersion
	if ($PackagePath) {
		Write-Host "Package version:   $packageVersion"
		if (-not $Force -and $packageVersion -eq $installedVersion) {
			Write-Host 'The Coordinator is already up to date.'
			return
		}
	}

	# coordinator.json is not in the package; the customised web.config stays unless asked otherwise.
	$keepWebConfig = $isInstalled -and -not $ReplaceWebConfig -and (Test-Path (Join-Path $TargetDirectory 'web.config'))
	if ($keepWebConfig) {
		$packageWebConfig = Join-Path $stagingDirectory 'web.config'
		if ((Get-FileHash $packageWebConfig).Hash -ne (Get-FileHash (Join-Path $TargetDirectory 'web.config')).Hash) {
			Write-Warning 'web.config differs from the one in the package and is kept. Compare it with web.config.new, or run again with -ReplaceWebConfig.'
			Move-Item $packageWebConfig (Join-Path $stagingDirectory 'web.config.new') -Force
		} else {
			Remove-Item $packageWebConfig
		}
	}

	# --- Replace ------------------------------------------------------------------------------------------------------

	$wasRunning = (Get-AppPoolState $AppPoolName) -eq 'Started'
	if ($wasRunning) {
		Write-Host "Stopping application pool $AppPoolName ..."
		Invoke-Appcmd @('stop', 'apppool', "/apppool.name:$AppPoolName") | Out-Null
		Wait-AppPoolState $AppPoolName 'Stopped'
	}

	if ($isInstalled) {
		# Keep the previous version so a failed update can be rolled back; the logs stay out of the copy.
		if (Test-Path $backupDirectory) {
			Remove-Item -Path $backupDirectory -Recurse -Force
		}
		New-Item -ItemType Directory -Path $backupDirectory | Out-Null
		Get-ChildItem -Path $TargetDirectory -Force | Where-Object Name -ne 'logs' |
			Copy-Item -Destination $backupDirectory -Recurse -Force
	} else {
		New-Item -ItemType Directory -Path $TargetDirectory -Force | Out-Null
	}

	# The worker process may hold the files for a moment after the pool stopped.
	for ($attempt = 1; ; $attempt++) {
		try {
			Copy-Item -Path (Join-Path $stagingDirectory '*') -Destination $TargetDirectory -Recurse -Force
			break
		} catch {
			if ($attempt -ge 10) { throw }
			Start-Sleep -Seconds 2
		}
	}

	if (-not $isInstalled) {
		# The Coordinator writes its logs and reservation notes there; the pool identity needs Modify.
		$logDirectory = Join-Path $TargetDirectory 'logs'
		New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
		& icacls $logDirectory /grant "IIS AppPool\$($AppPoolName):(OI)(CI)M" | Out-Null
	}

	if ($wasRunning -or -not $isInstalled) {
		Write-Host "Starting application pool $AppPoolName ..."
		Invoke-Appcmd @('start', 'apppool', "/apppool.name:$AppPoolName") | Out-Null
		Wait-AppPoolState $AppPoolName 'Started'
	}

	if (-not $isInstalled) {
		Write-Host "Installed the TeamConnect Coordinator $packageVersion in $TargetDirectory."
		if (-not (Test-Path (Join-Path $TargetDirectory 'coordinator.json'))) {
			Write-Warning 'Create coordinator.json from coordinator.example.json before using the Coordinator (see the setup guide).'
		}
		return
	}

	$healthy = Test-CoordinatorHealth
	if ($healthy -eq $false) {
		Write-Warning 'The Coordinator does not start after the update. Restoring the previous version.'
		Invoke-Appcmd @('stop', 'apppool', "/apppool.name:$AppPoolName") | Out-Null
		Wait-AppPoolState $AppPoolName 'Stopped'
		Copy-Item -Path (Join-Path $backupDirectory '*') -Destination $TargetDirectory -Recurse -Force
		Invoke-Appcmd @('start', 'apppool', "/apppool.name:$AppPoolName") | Out-Null
		throw "The update failed and the previous version ($installedVersion) was restored. Check the Coordinator log in $(Join-Path $TargetDirectory 'logs') and the Windows Application event log."
	}
	if ($null -eq $healthy) {
		Write-Warning 'The health check could not reach the Coordinator; open its /health page to check it, or pass -HealthUrl.'
	}

	Write-Host "Updated the TeamConnect Coordinator from $installedVersion to $packageVersion. The previous version is kept in $backupDirectory."
} finally {
	Remove-Item -Path $workDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
