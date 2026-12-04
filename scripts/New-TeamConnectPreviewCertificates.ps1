[CmdletBinding()]
param(
	[Parameter(Mandatory = $true)]
	[ValidateSet('Issue', 'Install')]
	[string]$Mode,

	[string]$OutputDirectory,

	[string]$BundleDirectory,

	[ValidateSet('Coordinator', 'Agent')]
	[string]$Role,

	[ValidateRange(1, 100)]
	[int]$AgentIndex,

	[string[]]$AgentMachineIds,

	[string[]]$AgentDnsNames,

	[string]$CoordinatorDnsName = 'teamconnect-coordinator.example.invalid',

	[ValidateRange(30, 1825)]
	[int]$ValidityDays = 365
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$rootSubject = 'CN=TeamConnect Preview Root CA'
$clientAuthenticationEku = '1.3.6.1.5.5.7.3.2'
$serverAuthenticationEku = '1.3.6.1.5.5.7.3.1'

function Test-Administrator {
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	$principal = [Security.Principal.WindowsPrincipal]::new($identity)
	return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-Sha256Fingerprint {
	param([Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)
	return $Certificate.GetCertHashString([System.Security.Cryptography.HashAlgorithmName]::SHA256).ToUpperInvariant()
}

function Get-PasswordText {
	param([Parameter(Mandatory = $true)][Security.SecureString]$SecurePassword)
	$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($SecurePassword)
	try {
		return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
	}
	finally {
		[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
	}
}

function Set-PrivateDirectoryAcl {
	param([Parameter(Mandatory = $true)][string]$Path)
	$acl = [System.Security.AccessControl.DirectorySecurity]::new()
	$acl.SetAccessRuleProtection($true, $false)
	$identities = @(
		[Security.Principal.WindowsIdentity]::GetCurrent().User,
		[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
		[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
	)
	foreach ($sid in $identities) {
		$rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
			$sid,
			[System.Security.AccessControl.FileSystemRights]::FullControl,
			[System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit,
			[System.Security.AccessControl.PropagationFlags]::None,
			[System.Security.AccessControl.AccessControlType]::Allow)
		$acl.AddAccessRule($rule)
	}
	Set-Acl -LiteralPath $Path -AclObject $acl
}

function Export-ProtectedPfx {
	param(
		[Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
		[Parameter(Mandatory = $true)][string]$Path,
		[Parameter(Mandatory = $true)][Security.SecureString]$Password
	)
	$plainPassword = Get-PasswordText -SecurePassword $Password
	try {
		$bytes = $Certificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $plainPassword)
		[System.IO.File]::WriteAllBytes($Path, $bytes)
		[Array]::Clear($bytes, 0, $bytes.Length)
	}
	finally {
		$plainPassword = $null
	}
}

if ($Mode -eq 'Issue') {
	$AgentMachineIds = @($AgentMachineIds)
	$AgentDnsNames = @($AgentDnsNames)
	if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
		throw 'Specify OutputDirectory for the protected certificate bundle.'
	}
	if ($AgentMachineIds.Count -eq 0 -or $AgentMachineIds.Count -ne $AgentDnsNames.Count) {
		throw 'Provide equally sized, non-empty AgentMachineIds and AgentDnsNames arrays.'
	}
	$invalidMachineIds = @($AgentMachineIds | Where-Object { [string]::IsNullOrWhiteSpace($_) -or $_.Length -gt 100 })
	if ($invalidMachineIds.Count -gt 0) {
		throw 'Every agent machine ID must contain between 1 and 100 characters.'
	}
	$uniqueMachineIds = @($AgentMachineIds | Select-Object -Unique)
	if ($uniqueMachineIds.Count -ne $AgentMachineIds.Count) {
		throw 'AgentMachineIds must be unique.'
	}
	if ([string]::IsNullOrWhiteSpace($CoordinatorDnsName) -or [System.Uri]::CheckHostName($CoordinatorDnsName) -ne [System.UriHostNameType]::Dns) {
		throw "CoordinatorDnsName must be a DNS hostname present in the Coordinator certificate SAN: $CoordinatorDnsName"
	}
	foreach ($dnsName in $AgentDnsNames) {
		if ([string]::IsNullOrWhiteSpace($dnsName) -or [System.Uri]::CheckHostName($dnsName) -ne [System.UriHostNameType]::Dns) {
			throw "Agent DNS name must be a DNS hostname present in the Agent certificate SAN: $dnsName"
		}
	}
	$normalizedAgentDnsNames = @($AgentDnsNames | ForEach-Object { $_.TrimEnd('.').ToLowerInvariant() })
	$uniqueAgentDnsNames = @($normalizedAgentDnsNames | Select-Object -Unique)
	if ($uniqueAgentDnsNames.Count -ne $AgentDnsNames.Count) {
		throw 'AgentDnsNames must be unique.'
	}
	if (Test-Path -LiteralPath $OutputDirectory) {
		if ((Get-ChildItem -LiteralPath $OutputDirectory -Force | Measure-Object).Count -gt 0) {
			throw 'OutputDirectory must be new or empty; refusing to overwrite certificate material.'
		}
	}
	else {
		New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
	}
	$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
	Set-PrivateDirectoryAcl -Path $OutputDirectory
	$pfxPassword = Read-Host 'Enter a strong password to protect all generated PFX files' -AsSecureString
	if ($pfxPassword.Length -lt 16) {
		throw 'Use a PFX password of at least 16 characters.'
	}
	$passwordConfirmation = Read-Host 'Confirm the PFX password' -AsSecureString
	$passwordText = Get-PasswordText -SecurePassword $pfxPassword
	$confirmationText = Get-PasswordText -SecurePassword $passwordConfirmation
	if ($passwordText -cne $confirmationText) {
		throw 'The PFX passwords do not match.'
	}
	$passwordText = $null
	$confirmationText = $null

	$root = Get-ChildItem Cert:\CurrentUser\My |
		Where-Object { $_.Subject -eq $rootSubject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays($ValidityDays + 30) } |
		Sort-Object NotAfter -Descending |
		Select-Object -First 1
	if ($null -eq $root) {
		$root = New-SelfSignedCertificate `
			-Type Custom `
			-Subject $rootSubject `
			-CertStoreLocation Cert:\CurrentUser\My `
			-KeyAlgorithm RSA `
			-KeyLength 3072 `
			-HashAlgorithm SHA256 `
			-KeyUsage CertSign, CRLSign, DigitalSignature `
			-KeyExportPolicy NonExportable `
			-NotAfter (Get-Date).AddYears(5) `
			-TextExtension @('2.5.29.19={critical}{text}ca=1&pathlength=0')
	}

	$rootPath = Join-Path $OutputDirectory 'TeamConnect-Preview-Root-CA.cer'
	Export-Certificate -Cert $root -FilePath $rootPath -Type CERT | Out-Null
	$leafNotAfter = [DateTime]::new([Math]::Min($root.NotAfter.Ticks, (Get-Date).AddDays($ValidityDays).Ticks))

	$coordinatorCertificate = New-SelfSignedCertificate `
		-Type Custom `
		-Subject "CN=$CoordinatorDnsName" `
		-DnsName $CoordinatorDnsName `
		-Signer $root `
		-CertStoreLocation Cert:\CurrentUser\My `
		-KeyAlgorithm RSA `
		-KeyLength 3072 `
		-KeySpec Signature `
		-KeyUsage DigitalSignature `
		-KeyExportPolicy Exportable `
		-HashAlgorithm SHA256 `
		-NotAfter $leafNotAfter `
		-TextExtension @("2.5.29.37={text}$clientAuthenticationEku")
	$coordinatorFingerprint = Get-Sha256Fingerprint -Certificate $coordinatorCertificate
	$exportArguments = @{
		Certificate = $coordinatorCertificate
		Path = Join-Path $OutputDirectory 'CoordinatorClient.pfx'
		Password = $pfxPassword
	}
	Export-ProtectedPfx @exportArguments
	Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($coordinatorCertificate.Thumbprint)" -Force

	$agentEntries = @()
	for ($index = 0; $index -lt $AgentMachineIds.Count; $index++) {
		$dnsName = $AgentDnsNames[$index].TrimEnd('.')
		$agentCertificate = New-SelfSignedCertificate `
			-Type Custom `
			-Subject "CN=$dnsName" `
			-DnsName $dnsName `
			-Signer $root `
			-CertStoreLocation Cert:\CurrentUser\My `
			-KeyAlgorithm RSA `
			-KeyLength 3072 `
			-KeySpec Signature `
			-KeyUsage DigitalSignature, KeyEncipherment `
			-KeyExportPolicy Exportable `
			-HashAlgorithm SHA256 `
			-NotAfter $leafNotAfter `
			-TextExtension @("2.5.29.37={text}$serverAuthenticationEku")
		$agentFingerprint = Get-Sha256Fingerprint -Certificate $agentCertificate
		$pfxName = 'Agent-{0:D2}.pfx' -f ($index + 1)
		$exportArguments = @{
			Certificate = $agentCertificate
			Path = Join-Path $OutputDirectory $pfxName
			Password = $pfxPassword
		}
		Export-ProtectedPfx @exportArguments
		Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($agentCertificate.Thumbprint)" -Force
		$agentEntries += [pscustomobject]@{
			Index = $index + 1
			MachineId = $AgentMachineIds[$index]
			AgentHost = $dnsName
			AgentPort = 8467
			AgentCertificateSha256 = $agentFingerprint
			PfxFile = $pfxName
		}
	}

	$manifest = [pscustomobject]@{
		Purpose = 'TeamConnect Preview mTLS certificates. Protect this bundle and distribute PFX files only to their target hosts.'
		RootCertificateFile = [System.IO.Path]::GetFileName($rootPath)
		CoordinatorClientCertificateDnsName = $CoordinatorDnsName
		CoordinatorClientCertificateIssuer = $root.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $true)
		CoordinatorClientCertificateSha256 = $coordinatorFingerprint
		CoordinatorClientPfxFile = 'CoordinatorClient.pfx'
		Agents = $agentEntries
	}
	$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'certificate-config.json') -Encoding UTF8
	Write-Output "Created a restricted preview certificate bundle at: $OutputDirectory"
	Write-Output "Coordinator client SHA-256: $coordinatorFingerprint"
	Write-Output 'Copy the certificate identity settings and Agent pins from the JSON manifest into the configuration files; never copy PFX files into the repository.'
	Write-Warning 'The non-exportable root CA private key remains in the Current User Personal certificate store on this issuing computer. Protect this computer; if the key is lost, issue a new preview CA and replace its trusted root on all hosts.'
	exit 0
}

if ($Mode -eq 'Install') {
	if (-not (Test-Administrator)) {
		throw 'Run Install mode from an elevated PowerShell session.'
	}
	if ([string]::IsNullOrWhiteSpace($BundleDirectory) -or [string]::IsNullOrWhiteSpace($Role)) {
		throw 'Specify BundleDirectory and Role (Coordinator or Agent).'
	}
	$BundleDirectory = (Resolve-Path -LiteralPath $BundleDirectory).Path
	$manifestPath = Join-Path $BundleDirectory 'certificate-config.json'
	if (-not (Test-Path -LiteralPath $manifestPath)) {
		throw "Certificate manifest not found: $manifestPath"
	}
	$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
	$rootPath = Join-Path $BundleDirectory $manifest.RootCertificateFile
	if (-not (Test-Path -LiteralPath $rootPath)) {
		throw "Root CA certificate not found: $rootPath"
	}
	$rootCertificate = Import-Certificate -FilePath $rootPath -CertStoreLocation Cert:\LocalMachine\Root
	if ($null -eq $rootCertificate) {
		throw 'The preview root CA could not be installed in Local Computer Trusted Root Certification Authorities.'
	}

	if ($Role -eq 'Coordinator') {
		$pfxPath = Join-Path $BundleDirectory $manifest.CoordinatorClientPfxFile
		$expectedFingerprint = $manifest.CoordinatorClientCertificateSha256
	}
	else {
		if ($AgentIndex -lt 1) {
			throw 'Specify the matching AgentIndex from certificate-config.json.'
		}
		$entry = $manifest.Agents | Where-Object { $_.Index -eq $AgentIndex } | Select-Object -First 1
		if ($null -eq $entry) {
			throw "AgentIndex $AgentIndex is not present in the certificate manifest."
		}
		$pfxPath = Join-Path $BundleDirectory $entry.PfxFile
		$expectedFingerprint = $entry.AgentCertificateSha256
	}
	if (-not (Test-Path -LiteralPath $pfxPath)) {
		throw "The private certificate file for role '$Role' is not present: $pfxPath"
	}

	$pfxPassword = Read-Host "Enter the PFX password for $Role" -AsSecureString
	$importArguments = @{
		FilePath = $pfxPath
		CertStoreLocation = 'Cert:\LocalMachine\My'
		Password = $pfxPassword
	}
	$installed = Import-PfxCertificate @importArguments
	if ($null -eq $installed) {
		throw "The $Role certificate could not be imported into Local Computer Personal."
	}
	$actualFingerprint = Get-Sha256Fingerprint -Certificate $installed
	if ($actualFingerprint -ne $expectedFingerprint) {
		throw "Imported certificate fingerprint does not match the manifest. Expected $expectedFingerprint; got $actualFingerprint."
	}
	$requiredEku = if ($Role -eq 'Coordinator') { $clientAuthenticationEku } else { $serverAuthenticationEku }
	$hasRequiredEku = $installed.Extensions |
		Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
		ForEach-Object { $_.EnhancedKeyUsages } |
		Where-Object { $_.Value -eq $requiredEku }
	if (-not $installed.HasPrivateKey -or (Get-Date) -lt $installed.NotBefore -or (Get-Date) -gt $installed.NotAfter -or $null -eq $hasRequiredEku) {
		throw "Imported $Role certificate is expired, lacks its private key, or lacks the required EKU $requiredEku."
	}
	Write-Output "Installed $Role certificate in Local Computer\Personal."
	Write-Output "SHA-256: $actualFingerprint"
	if ($Role -eq 'Coordinator') {
		Write-Warning 'Grant the IIS application-pool identity read access to this certificate private key using certlm.msc before starting the API.'
	}
}
