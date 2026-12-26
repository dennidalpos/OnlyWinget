# Release

## Version

The current project version is declared in `src/OnlyWinget/OnlyWinget.csproj`. Change the version only with owner approval. For a patch release, update these four properties together and check that the landing links match the intended download filenames.

```xml
<Version>1.0.PATCH</Version>
<AssemblyVersion>1.0.PATCH.0</AssemblyVersion>
<FileVersion>1.0.PATCH.0</FileVersion>
<InformationalVersion>1.0.PATCH</InformationalVersion>
```

Use annotated tags named `v1.0.PATCH`.

## Required Checks

Run the local gate in an isolated checkout of the candidate. `Check` clears that checkout's generated outputs.

```powershell
.\scripts\run.ps1 -Task Check -Configuration Release -NonInteractive
```

On GitHub Actions, the `build-gate` workflow runs on pushes to `main` and on pull requests, and `release-automation` runs on `v*` tags. Both workflows install Chocolatey package `nsis` version `3.13.0` and verify compiler `v3.13` before running Check. Use NSIS for the local native ownership fixtures and packaging. See the [NSIS release](https://nsis.sourceforge.io/Download).

On a clean Windows test host, run the lifecycle test against the candidate installer. The default `AllUsers` scope requires elevation.

```powershell
.\scripts\run.ps1 -Task ValidateInstallerLifecycle -Configuration Release -NoRestore -NonInteractive
```

The default lifecycle run validates clean install/uninstall only and reports upgrade as not_run. For a real upgrade, use the lifecycle script directly with `-PreviousSetupPath` pointing to a genuine earlier release and optional `-PreviousVersion` to assert its installed version. `-PreviousVersion` alone fails before machine changes; a rebuild of the current payload under an older label is not upgrade evidence. Reconciliation of removed or renamed installer-owned files still requires an authentic older payload.

Clean install/uninstall checks do not establish successful upgrade reconciliation or real Windows Update download/install qualification. Those checks require their own target environments and evidence.

The December 2026 verification of 1.0.8 covered the local and GitHub Release gates, isolated startup of the portable app with a language change, theme changes in a local build, and a real per-machine upgrade from a local 1.0.7 build on Windows 11: every file of the portable ZIP was present and identical in the installation folder. A later local 1.0.8 build from `main` was then installed silently (`/AllUsers /S`) over the local build of the `v1.0.8` tag: its 713 files matched the portable ZIP, setup removed the 99 obsolete files, the application data did not change and the installed app started. Uninstalling the current version, per-user installation and native theme changes on Windows 10 still require host checks.

Setup and uninstall delete the files listed in `src/OnlyWinget.Setup/ObsoleteFiles.txt`, which only earlier versions distributed, and then remove their folders if empty. Files that are not in the list stay in place. The NSIS fixture in `scripts/test-installer-owned-files.ps1` covers this behavior, and a real upgrade on Windows 11 confirmed it for setup. Uninstall has only been checked with the fixture.

Before publishing a release, add the files that the new version drops to `ObsoleteFiles.txt`. Compare the previous published portable ZIP with the ZIP of the release candidate:

```powershell
$previous, $candidate = 'PREVIOUS.zip', 'CANDIDATE.zip' | ForEach-Object {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $_))
    , @($zip.Entries | Where-Object Name | ForEach-Object { $_.FullName.Replace('/', '\') })
    $zip.Dispose()
}
$previous | Where-Object { $_ -notin $candidate } | Sort-Object
```

Add each printed path on its own line, keep the list sorted, and package again. Remove an entry if a later version distributes that file again: packaging fails when a listed file is in the publish directory, or when an entry is not a plain relative path. The ZIP does not contain the files that only the setup installs, in `ThirdPartyNotices/NSIS`; when one of them is renamed or removed, add its old path by hand.

```mermaid
flowchart TD
    Candidate["Review the release candidate"] --> Gate["Run the local Release gate"]
    Gate --> Setup["Record setup and ZIP hashes"]
    Setup --> Hosts["Run the applicable host checks"]
    Setup --> Notices["Verify licenses and notices in both payloads"]
    Hosts --> Ready{"Checks complete and publication approved?"}
    Notices --> Ready
    Ready -->|Yes| Publish["Publish the verified tag and artifact pair"]
    Ready -->|No| Hold["Keep the artifacts local"]
```

The packaging task permits only one run per worktree. Setup and portable outputs are built under unique staging directories on the destination volume, then validated before promotion. The setup must be a nonempty MZ executable; every ZIP file is checked against the published payload by path, length and SHA-256, including hidden files. Each final file is replaced individually with `File.Replace` (or moved on first publication), while a flushed journal and verified backups retain the previous pair for rollback.

A failed promotion restores the prior pair; the next packaging invocation recovers an interrupted promotion before rebuilding. Corrupt journals/backups fail closed and remain for inspection. The two filenames do not form one atomic filesystem transaction: readers can briefly observe different generations between replacements, so consume artifacts after packaging exits successfully. Process interruption is covered by the regression; hardware/power-loss behavior is not qualified. Interrupted staging directories can remain as generated evidence; ordinary successful/failed runs remove their own staging files.

The release workflow checks out the explicit tag, validates all four project version properties against it and runs the full `Check` gate on that commit before publication. Immediately before publication it verifies HEAD still matches the resolved SHA, the remote tag still resolves to that SHA, and both exact-version supported assets exist and are nonempty. Missing asset patterns also fail the release action.

For manual dispatch, supply an existing `vMAJOR.MINOR.PATCH` tag; a dispatch from a branch without an explicit tag fails. The selected dispatch branch cannot substitute its payload for the tag's payload. No release is published if the gate or validation fails.

Distribution is NSIS setup EXE plus self-contained portable ZIP only. Build-gate uploads both supported formats and retains TRX/build-report evidence.

The standalone `build-gate` workflow remains available for branch/PR verification. Its two-commit checkout supports the isolated release mismatch regression; release checkout fetches full history and tags.

Local release-contract regression:

```powershell
.\scripts\test-release-validation.ps1
```

This uses isolated local clones and sentinel assets, accepts lightweight/annotated tags, and rejects wrong checkout refs, versions, expected SHAs, missing/empty assets and remote tag drift. It creates no commits or release and runs in the full gate. It does not qualify real publication from a release tag.

`scripts/test-package-artifacts.ps1` runs the production artifact helpers against isolated sentinels and a minimal real NSIS fixture. It covers compiler/compression/validation/promotion failures, child-process interruption and recovery, corrupt journals/backups, hidden payload files and first publication. The full `Check` gate includes this regression.

## Artifact

Review [CREDITS.md](../CREDITS.md#redistribution-check) and compare `ThirdPartyNotices` in the exact portable ZIP and installed setup against the packaging output. The setup also supplies `ThirdPartyNotices/NSIS` with the matching LZMA license, source availability notice and source archive. Record SHA-256 for both artifacts. Builds are not byte-for-byte reproducible: packaging again replaces the pair in `artifacts/dist` with files that have different hashes, so compare the hashes before using or uploading a recorded pair. The release workflow builds its own pair, so the GitHub Release assets and the locally verified landing downloads also have different hashes. Confirm the Microsoft redistribution and end-user terms before distribution.

`landing/build/` contains a tracked directory marker. Download binaries and their backups stay local. Check the exact filenames and SHA-256 hashes against the intended build before uploading the landing files.

Landing preparation holds the packaging lock, stages both downloads and replaces the page only after the pair is complete. If interrupted, rerun preparation in the same checkout before uploading. Preserve any `.package-recovery` directory until recovery succeeds. Upload only the intended downloads and website files. Keep staging directories, recovery data and older backups off the host.

Install and uninstall request graceful closure only for `$INSTDIR\OnlyWinget.exe`, using the embedded PowerShell helper. It waits up to five seconds per verified owned process; a refused close exits nonzero before file extraction or file/registry removal. Exited processes, null modules and expected access errors are ignored without closing the process; unexpected query errors still stop the operation. Other executable copies are preserved. An unreadable path provides no ownership evidence and does not prove the installation is unlocked. The 32-bit NSIS bootstrap invokes 64-bit Windows PowerShell through `Sysnative`; no process-name kill or forced termination is used. `scripts/test-process-ownership.ps1` covers deterministic inaccessible/null-module candidates in PowerShell 7 and Windows PowerShell 5.1, plus the production macro on isolated windows during both install and uninstall, another running portable copy and a refused close.

Publish the unified setup EXE and portable ZIP:

```text
artifacts/dist/OnlyWinget/Release/OnlyWinget-1.0.PATCH-setup.exe
artifacts/dist/OnlyWinget/Release/OnlyWinget-1.0.PATCH-portable-x64.zip
```

## Tag

Tag creation, push and GitHub release publication require explicit authorization. The commands below are a release template; replace `PATCH` with the approved version.

```powershell
git tag -a v1.0.PATCH -m "OnlyWinget 1.0.PATCH"
git push origin v1.0.PATCH
```

Publish the GitHub release from that verified tag and attach the setup EXE and portable ZIP.
