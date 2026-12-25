$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'support/InstallerFiles.ps1')
. (Join-Path $PSScriptRoot 'support/OutputRoot.ps1')

$makensis = 'C:\Program Files (x86)\NSIS\makensis.exe'
if (-not (Test-Path -LiteralPath $makensis)) {
    $makensis = (Get-Command makensis -ErrorAction Stop).Source
}
$repoRoot = Split-Path $PSScriptRoot -Parent
$testRoot = Join-Path (Initialize-OutputRoot -RepositoryRoot $repoRoot) ('installer-file-tests/' + [Guid]::NewGuid().ToString('N'))
$publishDirectory = Join-Path $testRoot 'publish'
$nestedDirectory = Join-Path $publishDirectory 'nested'
$installDirectory = Join-Path $testRoot 'install'
$installedNestedDirectory = Join-Path $installDirectory 'nested'
New-Item -ItemType Directory -Path $nestedDirectory, $installedNestedDirectory -Force | Out-Null
$ownedRootFile = Join-Path $publishDirectory 'owned.txt'
$ownedNestedFile = Join-Path $nestedDirectory 'owned $literal.txt'
Set-Content -LiteralPath $ownedRootFile -Value 'owned' -Encoding utf8
Set-Content -LiteralPath $ownedNestedFile -Value 'owned nested' -Encoding utf8
$unrelatedRootFile = Join-Path $installDirectory 'user.txt'
$unrelatedNestedFile = Join-Path $installedNestedDirectory 'user.txt'
Set-Content -LiteralPath $unrelatedRootFile -Value 'preserve root' -Encoding utf8
Set-Content -LiteralPath $unrelatedNestedFile -Value 'preserve nested' -Encoding utf8

# Files left by an earlier version: 'legacy $dir' becomes empty, 'notices\Pkg' keeps the new version's
# folder and 'notices\Kept' keeps files that are not in the list. The absent entry must be harmless.
$obsoleteEntries = @('obsolete.dll', 'legacy $dir\1.0\license.txt', 'notices\Pkg\1.0\license.txt', 'notices\Kept\1.0\license.txt')
$obsoleteFiles = @($obsoleteEntries | ForEach-Object { Join-Path $installDirectory $_ })
$emptiedDirectories = @('legacy $dir\1.0', 'legacy $dir', 'notices\Pkg\1.0' | ForEach-Object { Join-Path $installDirectory $_ })
$ownedNoticeFile = Join-Path $publishDirectory 'notices\Pkg\2.0\license.txt'
$installedNoticeFile = Join-Path $installDirectory 'notices\Pkg\2.0\license.txt'
$unrelatedOldFolderFile = Join-Path $installDirectory 'notices\Kept\1.0\user.txt'
$unlistedFile = Join-Path $installDirectory 'notices\Kept\0.9\license.txt'
function Set-FixtureFile {
    param([string[]]$Path, [string]$Value)
    foreach ($file in $Path) {
        New-Item -ItemType Directory -Path (Split-Path $file -Parent) -Force | Out-Null
        Set-Content -LiteralPath $file -Value $Value -Encoding utf8
    }
}
function Assert-ObsoleteFilesRemoved {
    param([string]$Operation)
    foreach ($path in $obsoleteFiles + $emptiedDirectories) {
        if (Test-Path -LiteralPath $path) { throw "$Operation did not remove obsolete path: $path" }
    }
    if ((Get-Content -LiteralPath $unrelatedOldFolderFile -Raw).Trim() -ne 'preserve old folder' -or
        (Get-Content -LiteralPath $unlistedFile -Raw).Trim() -ne 'preserve unlisted') {
        throw "$Operation modified or deleted files that are not in the obsolete list."
    }
}
Set-FixtureFile -Path $obsoleteFiles -Value 'obsolete'
Set-FixtureFile -Path $ownedNoticeFile -Value 'owned notice'
Set-FixtureFile -Path $unrelatedOldFolderFile -Value 'preserve old folder'
Set-FixtureFile -Path $unlistedFile -Value 'preserve unlisted'
$obsoleteListPath = Join-Path $testRoot 'ObsoleteFiles.txt'
Set-Content -LiteralPath $obsoleteListPath -Value (@('# Comment', '') + $obsoleteEntries + 'absent\1.0\license.txt') -Encoding utf8

$includePath = Join-Path $testRoot 'InstalledFiles.nsh'
Write-InstallerFileInclude -PublishDirectory $publishDirectory -ObsoleteFilesPath $obsoleteListPath -OutputPath $includePath
$rejectedListPath = Join-Path $testRoot 'RejectedFiles.txt'
$rejectedIncludePath = Join-Path $testRoot 'Rejected.nsh'
$setupPath = Join-Path $testRoot 'fixture.exe'
$scriptPath = Join-Path $testRoot 'fixture.nsi'
@'
Unicode true
RequestExecutionLevel user
Name "OnlyWinget ownership regression"
OutFile "${TEST_SETUP}"
!include "${TEST_INCLUDE}"
Section
  SetRegView 64
  !insertmacro OnlyWingetInstallFiles
  SetOutPath "$INSTDIR"
  !insertmacro OnlyWingetRemoveObsoleteFiles
  WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd
Section "Uninstall"
  SetRegView 64
  SetOutPath "$TEMP"
  !insertmacro OnlyWingetUninstallFiles
  !insertmacro OnlyWingetRemoveObsoleteFiles
  RMDir "$INSTDIR"
SectionEnd
'@ | Set-Content -LiteralPath $scriptPath -Encoding utf8

try {
    # The fixture has its own sections, so check that the real setup calls the macro at the same points.
    $setupScript = Get-Content -LiteralPath (Join-Path $repoRoot 'src/OnlyWinget.Setup/OnlyWinget.nsi') -Raw
    foreach ($pattern in @(
            '(?s)Section "MainSection"(?:(?!SectionEnd).)*OnlyWingetInstallFiles(?:(?!SectionEnd).)*SetOutPath "\$INSTDIR"\r?\n\s*!insertmacro OnlyWingetRemoveObsoleteFiles',
            '(?s)Section "Uninstall"(?:(?!SectionEnd).)*!insertmacro OnlyWingetRemoveObsoleteFiles(?:(?!SectionEnd).)*RMDir "\$INSTDIR"')) {
        if ($setupScript -notmatch $pattern) { throw "OnlyWinget.nsi does not remove obsolete files as expected: $pattern" }
    }

    $rejectedLists = @(
        @{ Entries = @('NOTICES\pkg\2.0\license.txt'); Message = 'still distributes' }
        @{ Entries = @('old.txt', 'OLD.TXT'); Message = 'Duplicate obsolete' }
    ) + @('..\old.txt', 'a\..\old.txt', '.\old.txt', 'C:\old.txt', 'C:old.txt', '\old.txt', '\\server\share\old.txt', 'a\\old.txt', 'a\',
        '*.txt', 'old?.txt', 'old".txt', 'notices/Pkg/2.0/license.txt', 'owned.txt.', 'owned.txt ' |
            ForEach-Object { @{ Entries = @($_); Message = 'Invalid obsolete' } })
    foreach ($rejectedList in $rejectedLists) {
        Set-Content -LiteralPath $rejectedListPath -Value $rejectedList.Entries -Encoding utf8
        $failure = ''
        try { Write-InstallerFileInclude -PublishDirectory $publishDirectory -ObsoleteFilesPath $rejectedListPath -OutputPath $rejectedIncludePath }
        catch { $failure = $_.Exception.Message }
        if ($failure -notmatch $rejectedList.Message -or (Test-Path -LiteralPath $rejectedIncludePath)) {
            throw "Obsolete file list was not rejected as expected: '$($rejectedList.Entries -join "', '")'. Error: '$failure'"
        }
    }

    & $makensis "/DPUBLISH_DIR=$publishDirectory" "/DTEST_INCLUDE=$includePath" "/DTEST_SETUP=$setupPath" $scriptPath > $null
    if ($LASTEXITCODE -ne 0) { throw 'NSIS ownership fixture compilation failed.' }
    $installProcess = Start-Process -FilePath $setupPath -ArgumentList '/S', "/D=$installDirectory" -WindowStyle Hidden -Wait -PassThru
    if ($installProcess.ExitCode -ne 0) { throw 'NSIS ownership fixture installation failed.' }
    Assert-ObsoleteFilesRemoved -Operation 'Installation'
    if ((Get-Content -LiteralPath $installedNoticeFile -Raw).Trim() -ne 'owned notice') { throw 'Installation did not keep the new notice.' }

    # Uninstall must also handle obsolete files that are still present.
    Set-FixtureFile -Path $obsoleteFiles -Value 'obsolete'
    $uninstallerPath = Join-Path $installDirectory 'Uninstall.exe'
    $uninstallProcess = Start-Process -FilePath $uninstallerPath -ArgumentList '/S', "_?=$installDirectory" -WindowStyle Hidden -Wait -PassThru
    if ($uninstallProcess.ExitCode -ne 0) { throw 'NSIS ownership fixture uninstallation failed.' }
    Assert-ObsoleteFilesRemoved -Operation 'Uninstallation'
    foreach ($installedFile in @((Join-Path $installDirectory 'owned.txt'), (Join-Path $installedNestedDirectory 'owned $literal.txt'), $installedNoticeFile)) {
        if (Test-Path -LiteralPath $installedFile) { throw "Installer-owned file was not removed: $installedFile" }
    }
    if ((Get-Content -LiteralPath $unrelatedRootFile -Raw).Trim() -ne 'preserve root' -or
        (Get-Content -LiteralPath $unrelatedNestedFile -Raw).Trim() -ne 'preserve nested') {
        throw 'Unrelated files were modified or deleted.'
    }
    Write-Host 'PASS: NSIS removes owned and obsolete files and preserves unrelated files.'
}
finally {
    # Remove only the exact fixture files created by this test, then empty directories.
    foreach ($file in @($ownedRootFile, $ownedNestedFile, $ownedNoticeFile, $unrelatedRootFile, $unrelatedNestedFile, $unrelatedOldFolderFile, $unlistedFile,
            $obsoleteListPath, $rejectedListPath, $rejectedIncludePath, $includePath, $setupPath, $scriptPath, $installedNoticeFile,
            (Join-Path $installDirectory 'owned.txt'), (Join-Path $installedNestedDirectory 'owned $literal.txt'), (Join-Path $installDirectory 'Uninstall.exe')) + $obsoleteFiles) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force -ErrorAction Stop }
    }
    $noticeDirectories = foreach ($root in $publishDirectory, $installDirectory) {
        'notices\Pkg\2.0', 'notices\Pkg', 'notices\Kept\1.0', 'notices\Kept\0.9', 'notices\Kept', 'notices' | ForEach-Object { Join-Path $root $_ }
    }
    foreach ($directory in $emptiedDirectories + $noticeDirectories + @($nestedDirectory, $publishDirectory, $installedNestedDirectory, $installDirectory, $testRoot)) {
        if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -ErrorAction Stop }
    }
}
