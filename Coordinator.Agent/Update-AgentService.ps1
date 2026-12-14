param(
	# Also consider pre-releases (for example v0.1.0-preview.1) when looking for the newest version.
	[switch]$Prerelease,

	# Install from an already downloaded Agent package instead of downloading it from GitHub.
	[string]$PackagePath,

	# Reinstall even when the installed version is the same as the one in the package.
	[switch]$Force
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
	throw 'Run this script from an elevated PowerShell session.'
}

$repository = 'mstrini/TeamConnect'
$assetName = 'TeamConnect-Agent-win-x64.zip'
$serviceName = 'TeamConnectCoordinatorAgent'
$executableName = 'TeamConnect.Coordinator.Agent.exe'
$installDirectory = Join-Path $env:ProgramFiles 'TeamConnect\CoordinatorAgent'
$backupDirectory = "$installDirectory.previous"
$installedExecutable = Join-Path $installDirectory $executableName

$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -eq $service -or -not (Test-Path $installedExecutable)) {
	throw "The TeamConnect Coordinator Agent is not installed in $installDirectory. Install it first with Install-AgentService.ps1."
}

function Get-VersionText([string]$version) {
	# Drops the build metadata (+commit) that .NET adds to the product version.
	return ($version -split '\+')[0].Trim()
}

$installedVersion = Get-VersionText (Get-Item $installedExecutable).VersionInfo.ProductVersion
Write-Host "Installed version: $installedVersion"

$workDirectory = Join-Path ([IO.Path]::GetTempPath()) ("TeamConnectAgentUpdate-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workDirectory -Force | Out-Null

try {
	if ($PackagePath) {
		$zipPath = (Resolve-Path $PackagePath).Path
		$targetVersion = $null
	} else {
		[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
		$headers = @{ 'User-Agent' = 'TeamConnect-Agent-Updater'; 'Accept' = 'application/vnd.github+json' }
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
			Write-Host 'The Agent is already up to date.'
			return
		}

		$zipPath = Join-Path $workDirectory $assetName
		Write-Host "Downloading $($asset.browser_download_url) ..."
		$previousProgressPreference = $ProgressPreference
		$ProgressPreference = 'SilentlyContinue'
		try {
			Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -UseBasicParsing -Headers @{ 'User-Agent' = 'TeamConnect-Agent-Updater' }
		} finally {
			$ProgressPreference = $previousProgressPreference
		}

		# GitHub reports the SHA-256 digest of release assets; compare it when available.
		if ($asset.digest -match '^sha256:(?<hash>[0-9a-fA-F]{64})$') {
			$actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
			if ($actualHash -ne $Matches.hash) {
				throw "The downloaded package does not match the SHA-256 digest published by GitHub."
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
			Write-Host 'The Agent is already up to date.'
			return
		}
	}

	Write-Host "Stopping $serviceName ..."
	Stop-Service -Name $serviceName -Force
	(Get-Service -Name $serviceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))

	# Keep the previous binaries so a failed update can be rolled back. The configuration in
	# %ProgramData%\TeamConnect\Agent is not part of the installation directory and stays untouched.
	if (Test-Path $backupDirectory) {
		Remove-Item -Path $backupDirectory -Recurse -Force
	}
	Copy-Item -Path $installDirectory -Destination $backupDirectory -Recurse -Force

	try {
		Copy-Item -Path (Join-Path $stagingDirectory '*') -Destination $installDirectory -Recurse -Force
		Start-Service -Name $serviceName
		Start-Sleep -Seconds 10
		if ((Get-Service -Name $serviceName).Status -ne 'Running') {
			throw 'The service did not keep running after the update.'
		}
	} catch {
		Write-Warning "Update failed: $($_.Exception.Message) Restoring the previous version."
		Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
		Copy-Item -Path (Join-Path $backupDirectory '*') -Destination $installDirectory -Recurse -Force
		Start-Service -Name $serviceName -ErrorAction SilentlyContinue
		throw "The update failed and the previous version was restored. Check the Agent log in %ProgramData%\TeamConnect\Agent\logs."
	}

	Write-Host "Updated the TeamConnect Coordinator Agent from $installedVersion to $packageVersion. The previous version is kept in $backupDirectory."
} finally {
	Remove-Item -Path $workDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
