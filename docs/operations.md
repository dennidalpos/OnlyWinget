# Operations

## Theme changes and Windows 10

Windows 10 uses the native system title bar; Windows 11 uses the custom title bar when supported. The native title bar follows Windows appearance settings independently of the app's selected theme. Where Mica is unavailable, a theme-aware solid background covers the window. Code that sets a theme color applies a style by key, because a brush read from the application resources keeps the Windows theme, while a `ThemeResource` setter follows the element. The app applies the requested theme at the root once and queues custom caption updates after XAML theme propagation.

WinUI resource overrides must preserve the original value type. In particular, `ControlStrokeColorDefault` is a `Color`, not a `SolidColorBrush`: control border gradients consume it as a color. The resource contract regression checks this override; offline tests and builds do not establish successful theme switching on Windows 10. Qualify Light → Dark → System, restart with Dark saved, and verify page actions and minimize/maximize/close on a Windows 10 host before release.

## Runner Task Entrypoint

Run tasks via the `run.ps1` script from the repository root in PowerShell 7+:

```powershell
.\scripts\run.ps1 -Task Setup -NonInteractive
```

`run.ps1` requires `-Task`.

## Setup

```powershell
.\scripts\run.ps1 -Task Setup -NonInteractive
```

## Fast Local Check

```powershell
.\scripts\run.ps1 -Task Format -NoRestore -NonInteractive
.\scripts\run.ps1 -Task Typecheck -Configuration Release -NoRestore -NonInteractive
.\scripts\run.ps1 -Task Test -Configuration Release -NoRestore -NonInteractive
```

## Full Gate

```powershell
.\scripts\run.ps1 -Task Check -Configuration Release -NonInteractive
```

The full gate first deletes this checkout's `artifacts/` (including its `tmp/` scratch folder), then restores, checks formatting, lints scripts, runs isolated regressions, typechecks, tests, builds and packages. It writes diagnostics under `artifacts/`. Run it only when removal of those generated directories is authorized and needed evidence has been preserved. Missing local prerequisites are installed where practical; `ONLYWINGET_SKIP_AUTO_INSTALL=1` disables automatic installation.

The pre-commit test/build gate is separate and does not run `Clean` or `Check`:

```powershell
dotnet test --nologo
dotnet build -c Release --nologo
```

Stop if tests fail before running the build. The scripts use the exact SDK in `global.json` and locked NuGet restore; `-NoRestore` assumes a successful restore for the selected configuration. `Dev` launches an existing build; it does not compile it unless `scripts/dev.ps1 -Build` is used directly.

Default build/intermediate outputs are in `artifacts/`, as configured by `Directory.Build.props`; script logs and package paths also use that repository-local root. Managed agent runs retain operational evidence in their configured central runtime. A direct MSBuild `-p:ArtifactsRoot=<absolute-directory>/` override redirects .NET build outputs, but does not redirect all PowerShell scripts. Resource tests locate sources by walking upward from their binary directory: an external output root needs a retained source fixture there, or an explicitly recorded repository-local output exception.

## Common Commands

| Task | Command |
| --- | --- |
| Restore | `.\scripts\run.ps1 -Task Setup -NonInteractive` |
| Format check | `.\scripts\run.ps1 -Task Format -NoRestore -NonInteractive` |
| PowerShell lint | `.\scripts\run.ps1 -Task Lint -NonInteractive` |
| Typecheck | `.\scripts\run.ps1 -Task Typecheck -Configuration Release -NoRestore -NonInteractive` |
| Test | `.\scripts\run.ps1 -Task Test -Configuration Release -NoRestore -NonInteractive` |
| Build | `.\scripts\run.ps1 -Task Build -Configuration Release -NonInteractive` |
| Run app | `.\scripts\run.ps1 -Task Dev -Configuration Release -NonInteractive` |
| Package setup | `.\scripts\run.ps1 -Task Package -Configuration Release -NoRestore -NonInteractive` |
| Clean outputs | `.\scripts\run.ps1 -Task Clean -Configuration Release -NonInteractive` |
| Installed startup check | `.\scripts\run.ps1 -Task ValidateInstalledStartup -NonInteractive` |
| Landing downloads | `.\scripts\run.ps1 -Task GenerateLandingSetup -Configuration Release -NoRestore -NonInteractive` |

## Optional Validations

`Clean` removes generated repository outputs and requires an explicit cleanup request in managed agent sessions. `-All` also removes repository `.vs`/`packages` directories and clears NuGet caches; it always preserves `%LOCALAPPDATA%/OnlyWinget`, including the database, legacy workspace, settings, source preferences and logs. Preview removal with `scripts/clean.ps1 -All -DryRun -NonInteractive`.

The isolated `scripts/test-clean-preserves-data.ps1` regression uses fixture application data and a fixture-only dotnet stub, so it does not clear the machine's NuGet caches. It runs in the full check gate.

Live smoke tests of `winget` and Windows Update discovery:

```powershell
.\scripts\run.ps1 -Task Test -Configuration Release -RunWingetSmoke -NonInteractive
```

Installer lifecycle validation on a clean Windows host (the default `AllUsers` scope requires elevation):

```powershell
.\scripts\run.ps1 -Task ValidateInstallerLifecycle -Configuration Release -NoRestore -NonInteractive
```

For an unprivileged per-user lifecycle run, invoke the script directly with `-Scope CurrentUser`; `run.ps1` does not expose that parameter:

```powershell
.\scripts\validate-installer-lifecycle.ps1 -Scope CurrentUser -Configuration Release -NoRestore -NonInteractive
```

### UI checks

`ui-test.ps1` needs the `winapp` command and the PID of a running app. The checks change the language, a source preference and a preset selection, and they cannot see which data folder the app uses. Always start the app with isolated data:

```powershell
. .\scripts\support\UiTestDataHelpers.ps1
. .\scripts\support\VerificationHelpers.ps1
$dataRoot = New-UiTestDataRoot -Path "artifacts\tmp\ui-$(Get-Date -Format yyyyMMddHHmmss)" -Language it
$exe = '.\artifacts\bin\OnlyWinget\Release\net10.0-windows10.0.17763.0\win-x64\OnlyWinget.exe'
$app = Start-Process $exe -Environment @{ ONLYWINGET_DATA_ROOT = $dataRoot } -PassThru
Assert-ResponsiveStartup -Process $app
.\scripts\ui-test.ps1 -AppPid $app.Id -NonInteractive
$app.CloseMainWindow()
```

`New-UiTestDataRoot` creates a new folder with the chosen language (`en` or `it`) and a preset with two rows; the row checkbox check fails without them. `Start-Process -Environment` requires PowerShell 7.4 or later.

The app comes to the foreground and receives keys: do not use the keyboard or the mouse during the run. Before sending keys, each check verifies that the focus is in the tested app. The optional `-CaptureAllRoutes` screenshots do not: they type in the search box without that verification.

The isolated folder covers only the app's own data. The app still runs the `winget` found on `PATH`, and at startup it updates the sources and reads package details.

Import-picker cancellation targets only newly opened windows whose owner chain reaches the tested main window, with its PID verified. It never terminates `PickerHost` or closes unrelated dialogs. If ownership cannot be established, that check fails without closing the window. The full gate includes `scripts/test-ui-dialog-ownership.ps1`, an isolated native-window ownership regression.

These checks do not install packages or Windows updates.

## WinGet input validation

Preset import and WinGet search, show, installed-status list and source management (`add`/`remove`) validate package IDs, queries, optional sources, source names and source arguments with the same `WingetInputValidator` used by package commands. Control characters, quotes, backticks, `; | & < >` and values starting with `-` (after leading whitespace) are rejected before cache lookup or CLI execution. Multiword/Unicode searches and source names remain supported; CLI arguments remain discrete `ArgumentList` entries. A null package in an imported preset is rejected before duplicate detection or workspace mutation.

Search results are cached for five minutes using a typed query/source key. Underscores in either value cannot merge different requests, and an omitted source remains distinct from an explicit source. Identical query/source pairs reuse their result; validation and cancellation checks precede cache access.

## Source preferences and privileges

Source refresh and startup preserve disabled sources, existing URLs and intentionally removed defaults. Initial configuration adds missing `winget`/`msstore` sources once; it never removes an existing source to replace its endpoint. Without elevation, missing defaults are reported in Activity and existing sources remain usable. A failed add or preference save leaves initialization incomplete so a later refresh can retry.

Add, remove and reset require restarting OnlyWinget as administrator. Their UI commands are disabled without confirmed elevation and expose an EN/IT privilege hint. Refresh, metadata update and local enable/disable preferences remain available without elevation. Enable/disable changes retain the initialization flag and take effect only after preferences are saved successfully.

See [Microsoft's source-command contract](https://learn.microsoft.com/en-us/windows/package-manager/winget/source).

The global tracker Cancel button and the caller token both cancel source update/add/remove/reset and preference saves. Reset saves its cleared preferences once within the guarded operation; idle notification and success activity occur after persistence. If persistence fails, the result explains that native sources changed but local preferences could not be saved, retaining the previous local enable/disable choices. Cancellation cannot undo a source change already completed by WinGet; refresh the source list before deciding whether to retry.

Capability and installed-status probes propagate cancellation instead of reporting unavailable/not installed. See [Microsoft's cancellation guidance](https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads).

## Workspace edits and saving

Preset package identity includes both ID and source, ignoring case. The same ID from another source is allowed. Editing keeps the original identity as its target, permits source-only changes and rejects an identity already used by another row.

Persistent preset edits and active-preset changes are rejected while another workflow is running. Wait for the operation to finish before editing; the rejected action leaves workspace state unchanged. Search/update rows and their available selections are published together, so snapshots remain coherent during background discovery.

A request refused because another workflow holds the gate leaves its progress, results and error unchanged and sets one busy notice on the global tracker until that workflow ends. Startup steps skip a running user workflow without a notice. Page Cancel buttons stop the running workflow, whichever page started it.

An already requested workspace save waits for the current operation rather than failing with a busy error. Its caller can cancel the wait without cancelling that operation. Once admitted, save uses the same caller/global cancellation as other workflows. Save errors remain visible.

Each operation error belongs to the page of the operation (`AppPage`) and stays until the next operation of that page. Errors without a page of their own (workspace loading and saving, capability checks, startup package metadata) belong to Home, appear on every page that has no error of its own and are cleared by the next operation. When a package operation ends, the global tracker shows how many packages succeeded, were skipped, failed, were interrupted or never started, with the names of the failed and interrupted ones. If the operation failed before reporting progress, for example while checking a package, its page also shows the error. Activity has the reason for each package. A failure reported from outside an operation, such as a file export, leaves the running operation untouched. Activity records every error.

Preset editors retain drafts after failed validation, rejected edits or saving failures. Apply must succeed and persist before navigating, switching preset/mode or closing the window. If the mutation succeeded but saving failed, fields remain visible and locked; Apply retries only saving. An unapplied draft can be discarded. Dirty drafts remain guarded after the flyout is dismissed; unchanged edits do not prompt.

Synchronization follows Microsoft's [lock guidance](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/statements/lock) and [cancellable semaphore wait](https://learn.microsoft.com/en-us/dotnet/api/system.threading.semaphoreslim.waitasync?view=net-10.0).

The preset selector restores the actual active preset after a rejected/cancelled switch. Accepted idle changes trigger workspace autosave. Rejected busy selections retain the active preset and do not save. A failed save keeps the accepted in-memory choice and the visible workspace-save error; retry Save Workspace to persist it. Selector navigation uses the pending-edit guard.

## Workspace schema and unsupported databases

The workspace database uses SQLite schema version 1 (`PRAGMA user_version`). A missing or empty database is created directly at version 1. There are no upgrade paths: a database with any other version, unknown tables, columns or constraints is rejected with an explicit error and is never converted, reset or deleted. Loading and saving stay blocked until a compatible database is in place.

To recover, close OnlyWinget, preserve `onlywinget.db` and its `-wal`/`-shm` sidecars in a separate directory, then move the database aside to start from a new workspace. SQLite documents [why the WAL belongs to the database's persistent state](https://www.sqlite.org/wal.html#the_wal_file).

## Diagnostic logs

For isolated UI persistence fixtures, set `ONLYWINGET_DATA_ROOT` only in the launched process's environment to a fully qualified fixture directory. The app reads the value once per process and uses that exact directory for SQLite, settings, source preferences and logs. Relative or blank explicit values fail rather than falling back to personal data. Without the variable, the normal `%LOCALAPPDATA%/OnlyWinget` location is preserved. No existing profile is moved or copied automatically. This redirects app data only; it does not isolate WinGet sources, installed packages or Windows Update. Use a controlled CLI fixture or a separate Windows environment for those operations.

The path rules follow [.NET special-folder lookup](https://learn.microsoft.com/en-us/dotnet/api/system.environment.getfolderpath?view=net-10.0) and [fully qualified path validation](https://learn.microsoft.com/en-us/dotnet/api/system.io.path.ispathfullyqualified?view=net-10.0).

Diagnostic enable/level settings apply to both files and the in-memory viewer, including startup events and Verbose logging. Serilog and direct UI diagnostics share one writer. Daily UTF-8 files use `onlywinget-yyyyMMdd.log` with UTC dates under `%LOCALAPPDATA%/OnlyWinget/logs`; memory retains the latest 1000 accepted events.

Diagnostic disk logs roll at 10 MiB and retain at most 14 recognized files (140 MiB aggregate) after successful writes. Daily files remain supported; full files continue as `onlywinget-yyyyMMdd-NNNNNN.log`. Retention removes oldest owned logs, preserves the active file/unrelated filenames/reparse points, and also brings oversized legacy logs under the aggregate budget. Oversized entries stay in the memory buffer and report disk-write failure. Retention failures are visible and may temporarily leave disk usage above policy until a successful retry.

Clear in the log viewer deletes recognized daily and rolled app logs and clears memory only after successful file cleanup. A write or clear failure is shown with its error; original memory entries remain available for copy/export. Activity clear and Undo affect only Activity. Export reports successful writing, picker cancellation or failure separately.

The viewer labels, level badges, filters and action outcomes are localized in English/Italian. Clear opens an inline confirmation inside the existing dialog; cancel leaves logs unchanged. Badges use theme resources and explicit level text; dialogs use the host's actual theme. A native modal picker disables its owner; cancelling the picker restores the viewer. `CancellationToken` governs file I/O, not the native picker operation.

## Windows Update metadata

**Install all** uses available results from the current scan and excludes hidden updates. It always asks for confirmation. Use **Hidden updates** and scan to manage hidden entries with **Hide** and **Show**. In **History**, results have a category and eligible entries expose **Uninstall**. **Restart** always asks for confirmation and schedules a restart that can be cancelled from this page.

Native COM and PowerShell fallback use asynchronous search/download/install jobs. The app runs COM in a separate worker. Cancellation and operation deadlines signal a dedicated event so the worker can request native abort and run cleanup before exiting. The parent gives read and visibility operations up to 10 minutes and installation and uninstallation up to 30 minutes, followed by a 30-second cancellation grace. If native abort/cleanup fails, or the worker does not exit within the 30-second cancellation grace, the application reports uncertain operation state; inspect Windows Update before retrying. Cancellation is a request, not proof that an update was rolled back. Both installation paths verify the full ID/revision selection before accepting any EULA, and an unsuccessful search cannot start download/installation. See Microsoft's [asynchronous WUA guidelines](https://learn.microsoft.com/en-us/windows/win32/wua_sdk/guidelines-for-asynchronous-wua-operations) and [RequestAbort contract](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iinstallationjob-requestabort). Controlled worker regressions cover these paths; real download and installation are not qualified because no Windows test environment is available.

Windows Update rows show the update's MSRC severity when available and the actual current `RebootRequired` state. Potential reboot behavior during a future installation is not reported as an already required restart. KB article IDs are displayed with one KB prefix for both native COM and PowerShell results. See Microsoft's [severity](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdate-get_msrcseverity) and [reboot-state](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdate2-get_rebootrequired) contracts.

### Update services

A scan searches the default service (or Microsoft Update when that option is on) and then every other update service registered on the PC, except the Microsoft Store service. Windows Settings uses the same services: on Windows Insider builds the flighting service (`8b24b027-1dee-babb-9a95-3517dfb9c552`) delivers cumulative updates and drivers that a default-only search never returns. Results are merged by update ID and revision; installation, download and hide/show use the service that offered each update, one service at a time. If an additional service fails, its updates are left out and the other results are kept; a failure of the default service still fails the scan. Each additional service gets up to 2 minutes for its search, in the scan, before an installation and for hide/show. If it fails or does not respond in time, a warning in **Activity** and in the app log names the service. The default service has no separate limit, and the 10-minute scan limit still covers all services together. The scan remembers which service offered each update; if several services offer the same one, the first in the search order is used. Installation, download and hide/show search the services that offered the selected updates first, in the same order, then the remaining ones, and stop as soon as all selected updates are found. A blocked service that did not offer them is therefore not reached, unless the offering service is unknown or no longer offers the update. If all updates are found but Windows Update does not confirm that a failed or timed-out search has stopped, the installation does not start. The PowerShell fallback follows the same rules and the same 2-minute limit; however, it cannot leave a Windows Update call that itself blocks while starting or aborting a search, so in that case only the 10-minute or 30-minute limit applies. **Download only** stops after the download in both paths and never starts the installer. If a later service fails, or you cancel, during an installation or a download, the app reports the error or the cancellation and still records the updates that earlier services already processed, in the **Status** column and in **Activity**, with a restart notice when one is needed; check **History** before retrying. The updates of the service interrupted by the cancellation have no result, even if Windows installed some of them. If Windows Update does not confirm the stop, the app keeps the recorded updates and reports an uncertain state instead of a cancellation. If the PowerShell fallback cannot read all the results of an installation that has already ended, the error says so and the results it did read are kept. Drivers, firmware included, stay excluded until **Drivers** is selected. Verified on 2026-12-11 with read-only scans on a Windows Insider build 26300; retail Windows 10 and Windows 11 were not qualified. The search order, the PowerShell 2-minute limit and the results kept after a cancellation are covered by controlled tests only; a service that is really blocked and a real cancelled installation were not reproduced.

## Source-preference recovery

Malformed or unsupported `source-preferences-v1.json` blocks loading and saving with an actionable file diagnostic. The unreadable file is preserved, including when a fresh store attempts to save without loading. Restore or repair it before retrying. A missing file still permits first-run initialization; the default-sources flag and disabled-source choices are round-tripped.

## WinGet batch results and cancellation

**Install all** runs the currently discovered WinGet updates. It always asks for confirmation. For an installer-type mismatch, select the package and choose **Uninstall and reinstall**. This workflow waits until the old package ID is absent, then up to 60 seconds for the installed product name to leave the list, and runs the new install even if that name is still listed. **WinGet retries** configures zero to three extra attempts per package for transient failures, with one extra attempt by default. To include pinned packages or unknown installed versions, opt in through Settings and scan again.

Installed-package preflight reports absence only for WinGet's native no-match result. Source, permission, process, I/O and timeout failures propagate as failed validation with diagnostics and zero package attempts. A successful but unreadable/ambiguous table is also rejected; it cannot trigger an installation based on assumed absence. The existing result contract uses `IsInstalled=false` for confirmed absence and exceptions for failed probes. See [Microsoft list](https://learn.microsoft.com/en-us/windows/package-manager/winget/list).

Only a successful apply triggers an automatic rescan. Failed or cancelled batches retain results, diagnostics and pending rows. Manual successful/failed rescans also retain the batch results; a failed scan preserves the previous update rows, and changing their selection does not clear its diagnostic.

The WinGet upgrade scan distinguishes an empty result from a missing or unreadable upgrade table. When another source returns updates, OnlyWinget refreshes those results while retaining the previous rows and selection for the source with unreadable output. Activity identifies the affected source.

Cancellation keeps completed successes/failures, records the active package as unconfirmed and marks packages that never started with zero attempts. During preflight validation, already installed packages and validation failures are recorded immediately. For Install, when the exact ID is not installed, `winget list --name <manifest name> --exact` (all sources) also counts as installed, so a product installed under another ID (Google Chrome as an ARP or `.EXE` entry while the list asks for `Google.Chrome`) is skipped instead of failing to reinstall; a failed name probe keeps the ID-based answer. Upgrade uses only the exact ID. Cancelled rows have EN/IT status labels. Cancellation during retry waiting preserves the last command's output and error without starting another attempt. Cancellation does not undo a package change already completed; check installed status before explicitly retrying an unconfirmed package.

The executor continues to throw a cancellation exception: `OperationExecutionCanceledException` inherits `OperationCanceledException`, preserves its token, and exposes `Summary.Results`. Consumers should retain the summary before handling cancellation. Users can explicitly select pending failed/cancelled packages and apply the existing update or preset operation; diagnostic results survive rescans. See [Microsoft cooperative cancellation](https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads) and [Task cancellation](https://learn.microsoft.com/en-us/dotnet/standard/parallel-programming/task-cancellation).

## WinGet certificate failures

Native HRESULTs take precedence over message text. Invalid CLI arguments and hash mismatches have distinct classifications. A lack of configured sources is a source failure. Package execution reports a missing installed target as a failure, while upgrade discovery treats the native no-match result as an empty scan. Invalid arguments, missing source data/configuration, ambiguity, hash/certificate failures and custom installer errors do not retry automatically. Existing transient retry limits still apply to other retryable failures. Mappings use the [Microsoft return-code table](https://github.com/microsoft/winget-cli/blob/master/doc/windows/package-manager/winget/returnCodes.md).

Preset uninstall goes directly to WinGet's installed-package matching with the original exact ID and optional source. It does not require an enabled OnlyWinget source or a successful remote `show`/manifest lookup. WinGet's native unavailable-source, missing-installed-package and ambiguous-match failures remain visible in batch results; source identity is never silently dropped. Install/upgrade continue to resolve remote metadata and check installed status before execution. See the [Microsoft uninstall contract](https://learn.microsoft.com/en-us/windows/package-manager/winget/uninstall).

Certificate failures return the original exit code/output and an actionable diagnostic. Search, discovery and package execution do not automatically reset sources or retry the failed command. Inspect `winget source list` and the affected endpoint/certificate before retrying. An explicit global reset removes custom sources and requires administrative privileges; use it only after reviewing the configuration. See [Microsoft's source-command contract](https://learn.microsoft.com/en-us/windows/package-manager/winget/source).

## Requirements

- Windows 10 or Windows 11.
- `winget --version` succeeds for app use and live smoke tests.
- PowerShell 7+.
- The scripts install missing build prerequisites where practical: .NET SDK from `global.json`, PSScriptAnalyzer, and NSIS 3.x for setup creation.
- Set `ONLYWINGET_SKIP_AUTO_INSTALL=1` to disable automatic installation.
- Run only one packaging task per worktree. A concurrent invocation fails immediately with the path of `artifacts/.package.lock`; an interrupted process releases the operating-system lock automatically.
- Packaging stages and validates both artifacts before replacing final filenames. On promotion failure it restores the previous pair; after interruption, the next invocation recovers it before building. Preserve `.package-recovery` if recovery fails: the error identifies invalid/missing data rather than deleting evidence. Only consume the pair after packaging succeeds; see [release details](release.md).
