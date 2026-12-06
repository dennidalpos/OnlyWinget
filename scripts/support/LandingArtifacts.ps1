. (Join-Path $PSScriptRoot 'ScriptHelpers.ps1')
. (Join-Path $PSScriptRoot 'PackageArtifacts.ps1')

function Copy-CurrentLandingArtifactPair {
    param([string]$RepositoryRoot, [ValidateSet('Debug','Release')][string]$Configuration = 'Release')
    $artifacts = Get-OutputRoot -RepositoryRoot $RepositoryRoot
    $lockPath = Join-Path $artifacts '.package.lock'
    $dist = Join-Path $artifacts "dist/OnlyWinget/$Configuration"
    $build = Join-Path $RepositoryRoot 'landing/build'
    $htmlPath = Join-Path $RepositoryRoot 'landing/index.html'
    foreach ($path in @($lockPath, $dist, $build, $htmlPath)) {
        $null = Assert-RepositoryPathInAllowedRoot $path $RepositoryRoot @($RepositoryRoot)
    }
    $lock = [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
    try {
        Repair-PackagePromotion -OutputDirectory $dist
        Repair-PackagePromotion -OutputDirectory $build
        Copy-LandingArtifactsUnderLock $RepositoryRoot $dist $build $htmlPath
    } finally { $lock.Dispose() }
}

function Copy-LandingArtifactsUnderLock {
    param([string]$RepositoryRoot, [string]$dist, [string]$build, [string]$htmlPath)
    [xml]$project = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'src/OnlyWinget/OnlyWinget.csproj')
    $version = [string]($project.Project.PropertyGroup | Where-Object Version | Select-Object -ExpandProperty Version -First 1)
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Project release version is missing or invalid.' }
    $names = @("OnlyWinget-$version-setup.exe", "OnlyWinget-$version-portable-x64.zip")
    foreach ($name in $names) {
        $source = Join-Path $dist $name
        $null = Assert-RepositoryPathInAllowedRoot $source $RepositoryRoot @($dist)
        $null = Assert-RepositoryPathInAllowedRoot (Join-Path $build $name) $RepositoryRoot @($build)
        if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or (Get-Item -LiteralPath $source).Length -eq 0) {
            throw "Current release artifact is missing or empty: $source"
        }
    }
    $html = [IO.File]::ReadAllText($htmlPath)
    $patterns = @('href="build/(?:OnlyWinget-[\d.]+-setup|setup)\.exe"',
        'href="build/(?:OnlyWinget-[\d.]+-portable-x64|portable)\.zip"')
    for ($index = 0; $index -lt $names.Count; $index++) {
        if ([regex]::Matches($html, $patterns[$index]).Count -ne 1) { throw 'Expected one supported download link per release artifact.' }
        $html = [regex]::Replace($html, $patterns[$index], ('href="build/' + $names[$index] + '"'))
    }
    New-Item -ItemType Directory -Path $build -Force | Out-Null
    $stage = Join-Path $build ('.package-stage-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage -ErrorAction Stop | Out-Null
    $stagedHtml = Join-Path $stage 'index.html'
    $paths = @($names | ForEach-Object { Join-Path $stage $_ })
    try {
        [IO.File]::WriteAllText($stagedHtml, $html, [Text.UTF8Encoding]::new($false))
        foreach ($name in $names) {
            [IO.File]::Copy((Join-Path $dist $name), (Join-Path $stage $name))
        }
        Publish-PackageArtifactPair -OutputDirectory $build -StagedPaths $paths
        # Previous versioned downloads remain available until the page switches.
        [IO.File]::Replace($stagedHtml, $htmlPath, [NullString]::Value)
    } finally {
        foreach ($path in ($paths + $stagedHtml)) { [IO.File]::Delete($path) }
        [IO.Directory]::Delete($stage)
    }
    Write-Host "PASS: landing links and both prepared downloads match $version."
}
