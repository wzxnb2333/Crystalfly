[CmdletBinding()]
param(
    [string]$Version,
    [string]$InstallDirectory,
    [string]$IsccPath,
    [string]$ErrorReportingConfig,
    [switch]$ManualReportsOnly,
    [switch]$UnsignedLocal,
    [switch]$RunTests
)

$ErrorActionPreference = 'Stop'

$UninstallRegistryPaths = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{5B0B81C8-D29A-46E5-A731-B889F5C2BE34}_is1',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{5B0B81C8-D29A-46E5-A731-B889F5C2BE34}_is1',
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{5B0B81C8-D29A-46E5-A731-B889F5C2BE34}_is1'
)

function Get-RegisteredInstallDirectory {
    param(
        [string[]]$RegistryPaths = $UninstallRegistryPaths
    )

    foreach ($registryPath in $RegistryPaths) {
        if (-not (Test-Path -LiteralPath $registryPath)) {
            continue
        }

        $entry = Get-ItemProperty -LiteralPath $registryPath -ErrorAction SilentlyContinue
        foreach ($propertyName in 'InstallLocation', 'Inno Setup: App Path') {
            $candidate = $entry.$propertyName
            if (-not [string]::IsNullOrWhiteSpace($candidate)) {
                return [string]$candidate
            }
        }
    }

    return $null
}

function Normalize-InstallDirectory {
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    if ([string]::IsNullOrWhiteSpace($Path) -or -not [IO.Path]::IsPathRooted($Path)) {
        throw "Installation directory '$Path' must be an absolute path."
    }

    $fullPath = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $root = ([IO.Path]::GetPathRoot($fullPath) ?? '').TrimEnd('\', '/')
    if ([string]::IsNullOrWhiteSpace($fullPath) -or [string]::Equals($fullPath, $root, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Installation directory '$Path' must not be a drive root."
    }

    return $fullPath
}

function Resolve-InstallDirectory {
    param(
        [string]$RequestedDirectory,
        [string]$EnvironmentDirectory = $env:CRYSTALFLY_INSTALL_DIR,
        [string]$RegisteredDirectory,
        [switch]$SkipRegistryLookup,
        [string]$DefaultProgramFiles = $env:ProgramFiles
    )

    $candidate = $RequestedDirectory
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        $candidate = $EnvironmentDirectory
    }
    if ([string]::IsNullOrWhiteSpace($candidate) -and -not $SkipRegistryLookup) {
        $candidate = if ([string]::IsNullOrWhiteSpace($RegisteredDirectory)) {
            Get-RegisteredInstallDirectory
        }
        else {
            $RegisteredDirectory
        }
    }
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        if ([string]::IsNullOrWhiteSpace($DefaultProgramFiles)) {
            throw 'Unable to determine default installation directory. Pass -InstallDirectory or set CRYSTALFLY_INSTALL_DIR.'
        }

        $candidate = Join-Path $DefaultProgramFiles 'Crystalfly'
    }

    Normalize-InstallDirectory -Path $candidate
}

function Get-ProjectVersion {
    param(
        [Parameter(Mandatory)]
        [string]$ProjectRoot
    )

    $propsPath = Join-Path $ProjectRoot 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) {
        throw "Project version file was not found at '$propsPath'."
    }

    [xml]$props = Get-Content -LiteralPath $propsPath -Raw
    $version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        Select-Object -First 1)
    if ($version.Count -ne 1 -or $version[0] -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') {
        throw "Directory.Build.props does not contain a valid release version."
    }

    [string]$version[0]
}

function Get-ReleaseInstallerPath {
    param(
        [Parameter(Mandatory)]
        [string]$ProjectRoot,
        [Parameter(Mandatory)]
        [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$')]
        [string]$ReleaseVersion
    )

    Join-Path $ProjectRoot "artifacts\installer\Crystalfly-$ReleaseVersion-win-x64-setup.exe"
}

function Get-InstallerArguments {
    param(
        [Parameter(Mandatory)]
        [string]$TargetDirectory
    )

    $normalizedDirectory = Normalize-InstallDirectory -Path $TargetDirectory

    @(
        '/VERYSILENT'
        '/SUPPRESSMSGBOXES'
        '/NORESTART'
        '/SP-'
        ('/DIR="{0}"' -f $normalizedDirectory)
    )
}

function Assert-CrystalflyIsStopped {
    param(
        [Parameter(Mandatory)]
        [string]$TargetDirectory
    )

    $targetExecutable = Join-Path $TargetDirectory 'Crystalfly.App.exe'
    $running = @(Get-Process -Name 'Crystalfly.App' -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Path -and [string]::Equals(
                [IO.Path]::GetFullPath($_.Path),
                $targetExecutable,
                [StringComparison]::OrdinalIgnoreCase)
        })
    if ($running.Count -gt 0) {
        throw "Crystalfly is running from '$TargetDirectory'. Close it before installing the update."
    }
}

function Assert-InstalledVersion {
    param(
        [Parameter(Mandatory)]
        [string]$TargetDirectory,
        [Parameter(Mandatory)]
        [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$')]
        [string]$ReleaseVersion
    )

    $executable = Join-Path $TargetDirectory 'Crystalfly.App.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "Installation did not create '$executable'."
    }

    $installedVersion = (Get-Item -LiteralPath $executable).VersionInfo.ProductVersion
    if ([string]::IsNullOrWhiteSpace($installedVersion) -or -not $installedVersion.StartsWith($ReleaseVersion, [StringComparison]::Ordinal)) {
        throw "Installed Crystalfly version '$installedVersion' does not match '$ReleaseVersion'."
    }
}

function Invoke-Installer {
    param(
        [Parameter(Mandatory)]
        [string]$InstallerPath,
        [Parameter(Mandatory)]
        [string[]]$Arguments
    )

    $process = Start-Process -FilePath $InstallerPath -ArgumentList ($Arguments -join ' ') `
        -Verb RunAs -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Installer failed with exit code $($process.ExitCode)."
    }
}

if ($MyInvocation.InvocationName -eq '.') {
    return
}

$projectRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-ProjectVersion -ProjectRoot $projectRoot
}

$resolvedInstallDirectory = Resolve-InstallDirectory -RequestedDirectory $InstallDirectory

$buildScript = Join-Path $PSScriptRoot 'build-release.ps1'
if (-not (Test-Path -LiteralPath $buildScript -PathType Leaf)) {
    throw "Release build script was not found at '$buildScript'."
}

$buildArguments = @('-NoProfile', '-File', $buildScript, '-Version', $Version)
if (-not [string]::IsNullOrWhiteSpace($IsccPath)) {
    $buildArguments += @('-IsccPath', $IsccPath)
}
if (-not [string]::IsNullOrWhiteSpace($ErrorReportingConfig)) {
    $buildArguments += @('-ErrorReportingConfig', [IO.Path]::GetFullPath($ErrorReportingConfig))
}

if ($UnsignedLocal) {
    $buildArguments += '-UnsignedLocal'
}
if ($ManualReportsOnly) {
    $buildArguments += '-ManualReportsOnly'
}
if ($RunTests) {
    $buildArguments += '-RunTests'
}
Assert-CrystalflyIsStopped -TargetDirectory $resolvedInstallDirectory
& pwsh @buildArguments
if ($LASTEXITCODE -ne 0) {
    throw "Release build failed with exit code $LASTEXITCODE."
}

$installer = Get-ReleaseInstallerPath -ProjectRoot $projectRoot -ReleaseVersion $Version
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
    throw "Release build did not create '$installer'."
}

Invoke-Installer -InstallerPath $installer -Arguments (Get-InstallerArguments -TargetDirectory $resolvedInstallDirectory)
Assert-InstalledVersion -TargetDirectory $resolvedInstallDirectory -ReleaseVersion $Version

Write-Host "Crystalfly $Version was installed to '$resolvedInstallDirectory'."
