$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script:OnlyWingetScriptsRoot = Split-Path $PSScriptRoot -Parent
$script:OnlyWingetRepositoryRoot = Split-Path $script:OnlyWingetScriptsRoot -Parent

. (Join-Path $PSScriptRoot 'OutputRoot.ps1')

$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
$env:VSLANG = '1033'
$env:PreferredUILang = 'en-US'
$env:PREFERRED_UI_LANGUAGES = 'en-US'
try {
    [System.Threading.Thread]::CurrentThread.CurrentUICulture = [System.Globalization.CultureInfo]::GetCultureInfo('en-US')
    [System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::GetCultureInfo('en-US')
} catch {
    $null = $_
}

function Test-OnlyWingetAutoInstallAllowed {
    param(
        [string]$Description
    )

    if ($env:ONLYWINGET_SKIP_AUTO_INSTALL -eq '1') {
        throw "$Description missing. Automatic installation disabled by ONLYWINGET_SKIP_AUTO_INSTALL=1."
    }

    Write-Host "Installazione automatica prerequisito: $Description" -ForegroundColor Cyan
    return $true
}

function Invoke-OnlyWingetExternalInstall {
    param(
        [string]$Command,
        [string[]]$Arguments,
        [string]$Description
    )

    Write-Host "Installazione prerequisito: $Description" -ForegroundColor Cyan
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Installation failed: $Description"
    }
}

function Get-RequiredDotNetSdkMajor {
    $globalJsonPath = Join-Path $script:OnlyWingetRepositoryRoot 'global.json'
    if (-not (Test-Path -LiteralPath $globalJsonPath)) {
        return '10'
    }

    $globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
    $version = [string]$globalJson.sdk.version
    if ([string]::IsNullOrWhiteSpace($version)) {
        return '10'
    }

    return $version.Split('.')[0]
}

function Install-DotNetSdk {
    $major = Get-RequiredDotNetSdkMajor
    $winget = Get-Command 'winget' -ErrorAction SilentlyContinue
    if ($null -eq $winget) {
        throw ".NET SDK $major richiesto, ma winget non e' disponibile per installarlo automaticamente."
    }

    Invoke-OnlyWingetExternalInstall `
        -Command $winget.Source `
        -Arguments @(
            'install',
            '--id',
            "Microsoft.DotNet.SDK.$major",
            '--exact',
            '--source',
            'winget',
            '--accept-source-agreements',
            '--accept-package-agreements',
            '--silent'
        ) `
        -Description ".NET SDK $major"
}


function Install-PowerShellModuleIfMissing {
    param(
        [string]$Name
    )

    $module = Get-Module -ListAvailable -Name $Name |
        Sort-Object Version -Descending |
        Select-Object -First 1
    if ($null -ne $module) {
        return $module
    }

    if (-not (Test-OnlyWingetAutoInstallAllowed -Description "Modulo PowerShell $Name")) {
        throw "Modulo PowerShell richiesto non installato: $Name"
    }

    if (-not (Get-PackageProvider -Name 'NuGet' -ErrorAction SilentlyContinue)) {
        try { Install-PackageProvider -Name 'NuGet' -MinimumVersion 2.8.5.201 -Force -Scope CurrentUser -ErrorAction SilentlyContinue } catch { Write-Verbose "PackageProvider installation warning: $_" }
    }
    try { Set-PSRepository -Name 'PSGallery' -InstallationPolicy Trusted -ErrorAction SilentlyContinue } catch { Write-Verbose "PSRepository update warning: $_" }

    Install-Module -Name $Name -Scope CurrentUser -Repository PSGallery -Force -AllowClobber -SkipPublisherCheck -ErrorAction Stop

    $module = Get-Module -ListAvailable -Name $Name |
        Sort-Object Version -Descending |
        Select-Object -First 1
    if ($null -eq $module) {
        throw "Modulo PowerShell $Name not found after installation."
    }

    return $module
}

# Interactive execution was removed.


function Assert-Command {
    param(
        [string]$Name
    )

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        if ($Name -eq 'dotnet' -and (Test-OnlyWingetAutoInstallAllowed -Description '.NET SDK')) {
            Install-DotNetSdk
        }
    }

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required command not found: $Name"
    }
}

function Assert-Path {
    param(
        [string]$Path,
        [string]$Description
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "$Description not found: $Path"
    }
}

function Get-NormalizedFullPath {
    param(
        [string]$Path
    )

    return [System.IO.Path]::GetFullPath($Path).TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar)
}

function Test-IsSameOrChildPath {
    param(
        [string]$Path,
        [string]$ParentPath
    )

    $fullPath = Get-NormalizedFullPath -Path $Path
    $fullParentPath = Get-NormalizedFullPath -Path $ParentPath

    return $fullPath.Equals($fullParentPath, [System.StringComparison]::OrdinalIgnoreCase) -or
        $fullPath.StartsWith($fullParentPath + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)
}

function Assert-RepositoryPathInAllowedRoot {
    param(
        [string]$Path,
        [string]$RepositoryRoot,
        [string[]]$AllowedRoots,
        [string]$Description = 'Percorso'
    )

    $fullPath = Get-NormalizedFullPath -Path $Path
    $fullRepositoryRoot = Get-NormalizedFullPath -Path $RepositoryRoot

    if ($fullPath.Equals($fullRepositoryRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-IsSameOrChildPath -Path $fullPath -ParentPath $fullRepositoryRoot)) {
        throw "$Description rifiutato perche' fuori repository o coincidente con la radice repository: $Path"
    }

    foreach ($allowedRoot in $AllowedRoots) {
        if (Test-IsSameOrChildPath -Path $fullPath -ParentPath $allowedRoot) {
            # A lexical child can still point outside the checkout through a junction.
            $current = $fullRepositoryRoot
            foreach ($part in $fullPath.Substring($fullRepositoryRoot.Length + 1).Split([IO.Path]::DirectorySeparatorChar)) {
                $current = [IO.Path]::Combine($current, $part)
                try {
                    $attributes = [IO.File]::GetAttributes($current)
                } catch [IO.FileNotFoundException] {
                    break
                } catch [IO.DirectoryNotFoundException] {
                    break
                }
                if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "$Description refused a reparse point: $current"
                }
            }
            return $fullPath
        }
    }

    throw "$Description rifiutato perche' fuori dai percorsi generati consentiti: $Path"
}

function Get-OnlyWingetProcess {
    . (Join-Path $PSScriptRoot 'CloseOwnedApplication.ps1')
    $managedOutputRoot = Get-OutputRoot -RepositoryRoot $script:OnlyWingetRepositoryRoot
    $paths = @(foreach ($relativeRoot in @('bin/OnlyWinget', 'obj/OnlyWinget', 'publish/OnlyWinget', 'installer/win-x64/publish')) {
        $outputRoot = Join-Path $managedOutputRoot $relativeRoot
        if (Test-Path -LiteralPath $outputRoot) {
            Get-ChildItem -LiteralPath $outputRoot -Filter 'OnlyWinget.exe' -File -Recurse | Select-Object -ExpandProperty FullName
        }
    })
    Get-OwnedApplicationProcess -ExecutablePaths $paths
}

function Assert-ExecutableNotLocked {
    param(
        [switch]$KillProcess,
        [string]$ActionName = 'Operazione'
    )

    $running = @(Get-OnlyWingetProcess)
    if ($running.Count -eq 0) {
        return
    }

    try {
        if ($KillProcess) {
            . (Join-Path $PSScriptRoot 'CloseOwnedApplication.ps1')
            Close-OwnedApplicationProcess -Processes $running
            return
        }

        $runningPids = ($running | ForEach-Object { $_.Id }) -join ', '
        throw "$ActionName bloccata: OnlyWinget e in esecuzione nei file di output (PID: $runningPids). Chiudi l'app o rilancia con -StopRunningInstance."
    }
    finally { foreach ($process in $running) { $process.Dispose() } }
}
