[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

function Assert-Rejected {
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Action,
        [Parameter(Mandatory)]
        [string]$ExpectedMessage
    )

    try {
        & $Action
    }
    catch {
        if ($_.Exception.Message -like "*$ExpectedMessage*") {
            return
        }
        throw "Unexpected rejection: $($_.Exception.Message)"
    }

    throw "Expected rejection containing '$ExpectedMessage'."
}

$installScript = Join-Path $PSScriptRoot 'build-and-install.ps1'
$source = Get-Content -LiteralPath $installScript -Raw

if ($source -match 'D:\\Program Files\\Crystalfly') {
    throw 'Build-and-install must not hardcode a machine-specific install path.'
}
if ($source -notmatch '\[string\]\$InstallDirectory' -or $source -notmatch 'Resolve-InstallDirectory') {
    throw 'Build-and-install must resolve InstallDirectory dynamically with an explicit override parameter.'
}
foreach ($requiredArgument in '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-') {
    if ($source -notmatch [regex]::Escape($requiredArgument)) {
        throw "Build-and-install must pass $requiredArgument to Inno Setup."
    }
}
if ($source -notmatch 'Assert-CrystalflyIsStopped' -or $source -notmatch 'Assert-InstalledVersion') {
    throw 'Build-and-install must check both the running process and installed version.'
}
if ($source -notmatch '& pwsh @buildArguments') {
    throw 'Build-and-install must invoke the release build in a child PowerShell process.'
}
if ($source -notmatch '\[switch\]\$UnsignedLocal' -or $source -notmatch "buildArguments \+= '-UnsignedLocal'") {
    throw 'Build-and-install must forward the explicit unsigned-local switch.'
}

. $installScript

if ($RunTests) {
    throw 'Build-and-install must skip full regression by default.'
}
$parseErrors = $null
$installAst = [System.Management.Automation.Language.Parser]::ParseInput($source, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Install script has syntax errors: $parseErrors"
}
$testSwitches = @($installAst.EndBlock.Statements | Where-Object {
    $_ -is [System.Management.Automation.Language.IfStatementAst] -and
    $_.Clauses[0].Item1.Extent.Text -eq '$RunTests'
})
if ($testSwitches.Count -ne 1) {
    throw 'Build-and-install must forward RunTests only through its explicit switch.'
}
& {
    $buildArguments = @('build-release.ps1')
    $testSwitch = [scriptblock]::Create($testSwitches[0].Extent.Text)
    $RunTests = $false
    . $testSwitch
    if ($buildArguments.Count -ne 1) {
        throw 'Default build-and-install must not enable release tests.'
    }
    $RunTests = $true
    . $testSwitch
    if ($buildArguments.Count -ne 2 -or $buildArguments[1] -ne '-RunTests') {
        throw 'Explicit RunTests must be forwarded to the release build.'
    }
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) "Crystalfly.InstallTests\$([Guid]::NewGuid().ToString('N'))"
try {
    New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $testRoot 'Directory.Build.props') -Encoding utf8 -Value @'
<Project>
  <PropertyGroup>
    <Version>9.8.7</Version>
  </PropertyGroup>
</Project>
'@

    if ((Get-ProjectVersion -ProjectRoot $testRoot) -ne '9.8.7') {
        throw 'Project version was not read from Directory.Build.props.'
    }
    if ((Get-ReleaseInstallerPath -ProjectRoot $testRoot -ReleaseVersion '9.8.7') -ne (Join-Path $testRoot 'artifacts\installer\Crystalfly-9.8.7-win-x64-setup.exe')) {
        throw 'Release installer path is incorrect.'
    }

    $requestedPath = Join-Path $testRoot 'CustomInstall'
    $envPath = Join-Path $testRoot 'EnvInstall'
    $registeredPath = Join-Path $testRoot 'RegisteredInstall\'
    $defaultProgramFiles = Join-Path $testRoot 'ProgramFiles'

    if ((Resolve-InstallDirectory -RequestedDirectory $requestedPath -EnvironmentDirectory $envPath -RegisteredDirectory $registeredPath -DefaultProgramFiles $defaultProgramFiles) -ne $requestedPath) {
        throw 'Explicit -InstallDirectory must take highest precedence.'
    }
    if ((Resolve-InstallDirectory -EnvironmentDirectory $envPath -RegisteredDirectory $registeredPath -DefaultProgramFiles $defaultProgramFiles) -ne $envPath) {
        throw 'CRYSTALFLY_INSTALL_DIR must take precedence over registry and default paths.'
    }
    if ((Resolve-InstallDirectory -EnvironmentDirectory '' -RegisteredDirectory $registeredPath -DefaultProgramFiles $defaultProgramFiles) -ne (Join-Path $testRoot 'RegisteredInstall')) {
        throw 'Registered install location must be normalized and preferred over default Program Files.'
    }
    if ((Resolve-InstallDirectory -EnvironmentDirectory '' -SkipRegistryLookup -DefaultProgramFiles $defaultProgramFiles) -ne (Join-Path $defaultProgramFiles 'Crystalfly')) {
        throw 'Fallback install directory must default to Program Files\Crystalfly.'
    }

    $arguments = Get-InstallerArguments -TargetDirectory $requestedPath
    if (($arguments -join ' ') -notmatch [regex]::Escape(('/DIR="{0}"' -f $requestedPath))) {
        throw 'Installer directory argument is incorrect.'
    }
    Assert-Rejected -ExpectedMessage 'must be an absolute path' -Action {
        Get-InstallerArguments -TargetDirectory 'relative\Crystalfly' | Out-Null
    }
    Assert-Rejected -ExpectedMessage 'must not be a drive root' -Action {
        Get-InstallerArguments -TargetDirectory 'C:\' | Out-Null
    }

    Set-Content -LiteralPath (Join-Path $testRoot 'Directory.Build.props') -Encoding utf8 -Value '<Project />'
    Assert-Rejected -ExpectedMessage 'does not contain a valid release version' -Action {
        Get-ProjectVersion -ProjectRoot $testRoot | Out-Null
    }
    Assert-Rejected -ExpectedMessage 'Installation did not create' -Action {
        Assert-InstalledVersion -TargetDirectory $testRoot -ReleaseVersion '9.8.7'
    }
}
finally {
    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}

'Build-and-install validation passed.'
