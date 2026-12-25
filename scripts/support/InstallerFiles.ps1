# Reads the versioned list of files that only earlier releases distributed. Entries become NSIS Delete
# commands, so anything Windows could resolve to a different path than the text shows is rejected.
function Get-ObsoleteInstallerFile {
    param(
        [Parameter(Mandatory)]
        [string]$ListPath
    )

    $invalidCharacters = [IO.Path]::GetInvalidFileNameChars()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in @(Get-Content -LiteralPath $ListPath -Encoding utf8 -ErrorAction Stop)) {
        if ($entry.Length -eq 0 -or $entry.StartsWith('#')) { continue }
        foreach ($segment in $entry.Split('\')) {
            # Windows ignores trailing dots and spaces; this also covers '.' and '..'.
            if ($segment.Length -eq 0 -or $segment.IndexOfAny($invalidCharacters) -ge 0 -or
                $segment.EndsWith('.') -or $segment.EndsWith(' ')) {
                throw "Invalid obsolete file entry (expected a plain path relative to the installation folder): '$entry'."
            }
        }
        if (-not $seen.Add($entry)) { throw "Duplicate obsolete file entry: '$entry'." }
        $entry
    }
}

function Write-InstallerFileInclude {
    param(
        [Parameter(Mandatory)]
        [string]$PublishDirectory,
        [Parameter(Mandatory)]
        [string]$ObsoleteFilesPath,
        [Parameter(Mandatory)]
        [string]$OutputPath
    )

    $publishRoot = (Resolve-Path -LiteralPath $PublishDirectory -ErrorAction Stop).Path
    $entries = @(Get-ChildItem -LiteralPath $publishRoot -Recurse -Force -ErrorAction Stop)
    if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0) {
        throw 'Installer publish directory must not contain reparse points.'
    }

    $files = @($entries | Where-Object { -not $_.PSIsContainer } | Sort-Object FullName)
    if ($files.Count -eq 0) {
        throw 'Installer publish directory contains no files.'
    }

    $obsoleteFiles = @(Get-ObsoleteInstallerFile -ListPath $ObsoleteFilesPath)
    $publishedPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) { $null = $publishedPaths.Add([IO.Path]::GetRelativePath($publishRoot, $file.FullName)) }
    $stillPublished = @($obsoleteFiles | Where-Object { $publishedPaths.Contains($_) })
    if ($stillPublished.Count -gt 0) {
        throw "Obsolete file list contains files that this version still distributes: $($stillPublished -join ', ')."
    }

    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add('; Generated from the publish directory. Do not edit.')
    $lines.Add('!macro OnlyWingetInstallFiles')
    foreach ($file in $files) {
        $relativePath = [IO.Path]::GetRelativePath($publishRoot, $file.FullName)
        $relativeDirectory = [IO.Path]::GetDirectoryName($relativePath)
        $escapedDirectory = $relativeDirectory.Replace('$', '$$')
        $escapedFileName = $file.Name.Replace('$', '$$')
        $outputDirectory = if ([string]::IsNullOrEmpty($escapedDirectory)) { '$INSTDIR' } else { '$INSTDIR\' + $escapedDirectory }
        $lines.Add('  SetOutPath "' + $outputDirectory + '"')
        $lines.Add('  File "/oname=' + $escapedFileName + '" "${PUBLISH_DIR}\' + $relativePath + '"')
    }
    $lines.Add('!macroend')
    $lines.Add('!macro OnlyWingetUninstallFiles')
    foreach ($file in $files) {
        $escapedPath = [IO.Path]::GetRelativePath($publishRoot, $file.FullName).Replace('$', '$$')
        $lines.Add('  Delete "$INSTDIR\' + $escapedPath + '"')
    }
    $directories = @($entries | Where-Object { $_.PSIsContainer } | Sort-Object { $_.FullName.Length } -Descending)
    foreach ($directory in $directories) {
        $escapedPath = [IO.Path]::GetRelativePath($publishRoot, $directory.FullName).Replace('$', '$$')
        $lines.Add('  RMDir "$INSTDIR\' + $escapedPath + '"')
    }
    $lines.Add('!macroend')
    $lines.Add('!macro OnlyWingetRemoveObsoleteFiles')
    $obsoleteDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($obsoleteFile in $obsoleteFiles) {
        $lines.Add('  Delete "$INSTDIR\' + $obsoleteFile.Replace('$', '$$') + '"')
        $directory = [IO.Path]::GetDirectoryName($obsoleteFile)
        while (-not [string]::IsNullOrEmpty($directory)) {
            $null = $obsoleteDirectories.Add($directory)
            $directory = [IO.Path]::GetDirectoryName($directory)
        }
    }
    # RMDir without /r removes only empty folders; a longer path is always handled before its parents.
    foreach ($directory in @($obsoleteDirectories | Sort-Object Length -Descending)) {
        $lines.Add('  RMDir "$INSTDIR\' + $directory.Replace('$', '$$') + '"')
    }
    $lines.Add('!macroend')
    $lines | Set-Content -LiteralPath $OutputPath -Encoding utf8 -ErrorAction Stop
}
