# User guide

[Italian reference](user-guide.it.md)

OnlyWinget combines reusable application lists, WinGet search, application upgrades and Windows Update. This guide uses the English UI labels. Choose your language in **Settings**.

## Start safely

WinGet and PowerShell 7 must be in trusted directories listed by absolute path in `PATH`. OnlyWinget ignores relative entries and uses the Windows system directory for Windows PowerShell.

Start OnlyWinget.exe after installation or extracting the entire portable ZIP. Check the [requirements](../README.md#requirements). The app loads the local workspace and detects capabilities. Resolve loading errors before saving new data; preserve the current files when investigating a load error or an unsupported workspace schema.

Navigation contains Home, Packages, Updates, Sources, Activity and Settings. Search is a Packages mode. The navigation also offers **Open logs**. Home shows CPU, memory, disk, uptime, Windows version and connectivity. These values refresh every 5 seconds while Home is open and the window is not minimized.

To change the width of a table column, drag the right edge of its header. From the keyboard, press Tab until a column header has the focus, move between columns with the Left and Right arrows and change the width with Ctrl+Left and Ctrl+Right. A column cannot be narrower than its minimum width.

~~~mermaid
flowchart LR
    Start[Start and load workspace] --> State{Loaded?}
    State -->|No| Recover[Preserve files and inspect recovery error]
    State -->|Yes| Home[Home]
    Home --> Packages[Packages presets or search]
    Home --> Updates[WinGet or Windows Update]
    Home --> Sources[Sources]
    Home --> Activity[Activity and logs]
    Home --> Settings[Settings]
~~~

## 1. Presets

In **Packages → Presets**, create a named list or select an existing one. Add packages by ID/source or from Search. The package ID and source together identify an entry. Identical IDs from different sources can be separate entries.

![The OnlyWinget Preset tab shows Demo PC and three package IDs selected for a batch action.](assets/presets-demo-pc.jpg)

The example was captured in OnlyWinget 1.0.2 with sample preset data. WinGet was unavailable to this session, so package metadata is shown as Unknown and install actions are disabled.

Import/export uses onlywinget.preset.v1. Import validates the document and resolves packages against enabled sources; duplicate preset names are refused. Generic JSON and native WinGet export are not equivalent formats. Each JSON field must appear only once in its object. For example, a package with both `id` and `ID` is rejected.

~~~mermaid
flowchart TD
    Open["Packages → Presets"] --> Choose{"Create, import or select"}
    Choose -->|"Create"| New["Enter a name"]
    Choose -->|"Import"| Validate["Validate document and packages"]
    Choose -->|"Select"| List["Show the active preset"]
    New --> List
    Validate -->|"Valid"| List
    Validate -->|"Error"| Fix["Fix file, name or sources and retry"]
    List --> Edit["Add, edit or remove entries; export the list"]
    List --> Select["Select entries to install or uninstall"]
    Select --> Run["Start the action and review outcomes"]
~~~

Add/edit/remove entries, export the list, then select packages for the intended install/uninstall action. Only the selected packages, those included in the preset operation, are installed or uninstalled. Opening a preset selects all its packages. Editing it keeps your selection: a new package is selected, an edited one keeps the choice made for the previous entry. Persistent editing and preset changes are blocked during an operation. Apply or discard a draft before changing page, mode or preset. If an accepted edit fails to save, fields remain locked and Apply retries that save; do not add the edit again. Install skips a package that is already installed, also when WinGet lists the same product name under another ID (for example Google Chrome installed with the vendor setup); the outcome names that ID.

The active preset change is automatically saved once accepted. If another instance has saved changes, export any unsaved preset you want to keep, then reopen OnlyWinget to reload the workspace. For other save errors, inspect the error and use Save workspace to retry.

## 2. Search and install

Open **Packages → Search**, enter a name or ID and search using at least one enabled source. Results show name, ID, source, version and publisher when available. Select rows to install directly or add them to the active preset. You can install directly without a preset.

~~~mermaid
flowchart TD
    Query["Enter a name or ID and press Search or Enter"] --> Search["Query the enabled sources"]
    Search --> Results{"Results available?"}
    Results -->|"No"| Check["Check query, sources and diagnostics"]
    Check --> Query
    Results -->|"Yes"| Select["Select one or more rows"]
    Select --> Install["Install directly"]
    Select --> Preset["Add to the active preset"]
    Install --> Outcome["Read outcomes and Activity"]
    Preset --> Saved["Entries validated and added to the preset"]
~~~

Read source warnings even when other sources return usable results. Identical searches may use a five-minute in-memory cache. Inspect per-package outcomes and Activity after a change.

## 3. WinGet upgrades

Under **Updates → WinGet**, scan and compare the installed and available versions. Apply selected rows or use **Install all** for all discovered rows. **Install all** always asks for confirmation; reinstalling asks when **Confirm destructive actions** is on. To recover from an installer-type mismatch, select the affected package and choose **Uninstall and reinstall**. OnlyWinget waits for the old copy to be removed, then up to 60 seconds for its name to leave the installed list, installs the new one even if that name is still listed, and preserves the outcome of every phase. If a source fails during a scan, its previous rows and selection are kept while the other sources refresh.

~~~mermaid
flowchart LR
    Scan["Scan enabled sources"] --> Review["Review discovered upgrades"]
    Review --> Selected["Apply selected rows"]
    Review --> All["Install all discovered rows"]
    Selected --> Execute["Run the batch"]
    All --> Confirm["Confirm"]
    Confirm --> Execute
    Execute --> Outcome{"Batch outcome"}
    Outcome -->|Success| Rescan[Automatic rescan]
    Outcome -->|Failed or cancelled| Retain[Retain outcomes diagnostics and pending rows]
    Retain --> Inspect[Inspect installed state before retry]
~~~

A page shows only the errors of its own operations, until the next operation of that page. Errors that concern the whole app, such as loading or saving the workspace, are shown on Home and on the page you are using, until the next operation. **Activity** records them all.

Cancel requests interruption; it cannot guarantee an active native installer finishes or rolls back. Outcomes distinguish completed packages, an unconfirmed active package and packages never started. Failure/cancellation does not trigger an automatic rescan; a manual scan keeps the outcome in the **Status** column of the rows still listed.

When an installation, upgrade or uninstallation ends, the bar at the top sums up the packages: succeeded, skipped because already installed, failed, interrupted and not started. It names the failed and interrupted ones; **View Activity Log** opens the reason for each. If every package succeeded, the bar closes by itself. Otherwise it stays until you choose **Dismiss** or start another operation.

While an operation runs, commands that would start another one are disabled on every page. A request that still arrives, for example Enter in the search box, pasting into a preset or a source switch, is not started: the progress bar at the top says that another operation is in progress. A page's **Cancel** stops the running operation, whichever page started it.

## 4. Windows Update

Under **Updates → Windows Update**, choose software, drivers, Microsoft Update and optional-update settings separately. Software is selected by default. Select software, drivers or both, then scan and inspect the KB, title and metadata before choosing updates. Like Windows Settings, the scan also searches the other update services registered on the PC, for example the Windows Insider service that delivers cumulative updates on Insider builds; see [update services](operations.md#update-services). If one of these additional services fails or does not respond within 2 minutes, the app keeps the other results and shows a warning with the service name in **Activity**; the list can then be incomplete.

**Install all** excludes hidden results and installs the available updates from the current scan; it always asks for confirmation. To manage hidden updates, enable **Hidden updates** and scan again. Select rows and use **Hide** or **Show** to change their visibility. Open **History** to review results by category and uninstall eligible entries. If Windows requires a restart, use **Restart** and confirm: the app always asks. You can cancel a scheduled restart from this page.

~~~mermaid
flowchart TD
    Options["Choose update types and scan"] --> Review["Review KB, title and metadata"]
    Review --> Selected["Select rows to download or install"]
    Review --> All["Install all available non-hidden rows"]
    Selected --> Validate["Validate update IDs and revisions"]
    All --> Validate
    Validate --> Work["Accept EULAs and run the requested action"]
    Work --> Results["Review results and restart state"]
    Work --> Cancel["If cancelled, await native cleanup"]
    Cancel --> Results
~~~

Installation validates IDs/revisions for the complete selection before accepting selected EULAs, downloading and installing. Required elevation and restart warnings remain meaningful. MSRC severity is displayed when available; a detected restart field is not a prediction for every future installation.

The PowerShell fallback is for unavailable COM activation; it does not automatically retry a failed COM installation. Windows Update runs in a separate process. Cancel requests native abort and allows up to 30 seconds for cleanup. Cancellation cannot roll back changes. Updates already processed before the cancellation keep their result in **Status** and **Activity**, with a restart notice when one is needed; those of the interrupted service have no result, so check **History**. If interruption/cleanup is unconfirmed, the app reports uncertainty. Inspect Windows Update's actual state before retrying. See [metadata limits](operations.md#windows-update-metadata).

## 5. Sources

Reload the source list to inspect WinGet configuration. If WinGet returns an unreadable source list, OnlyWinget keeps the previous list and shows an error. Local enable/disable preferences affect searches without removing the native source. The default sources `winget`, `msstore` and `winget-font` are labelled as such and cannot be removed from this page.

| Action | Effect |
|---|---|
| Reload | Reads without elevation, preserving URLs and local preferences |
| Update metadata | Runs the WinGet source-update operation |
| Enable/disable | Saves a local preference without administrator rights |
| Add/remove/reset | Requires the app running elevated and changes native WinGet configuration |

~~~mermaid
flowchart TD
    Sources["Open Sources"] --> Action{"Choose an action"}
    Action -->|"Enable or disable"| Save["Save the local preference"]
    Action -->|"Reload or update"| Refresh["Run the command and review the outcome"]
    Action -->|"Add, remove or reset"| Admin{"App elevated?"}
    Admin -->|"No"| Restart["Restart as administrator to continue"]
    Admin -->|"Yes"| Native["Validate input and run WinGet"]
    Native --> Result["Check the outcome and saved preferences"]
~~~

Input validation does not replace WinGet's registration/access result. If a native change succeeds but local save fails, reload before retrying. Cancellation does not undo a completed change.

## 6. Activity and logs

Activity groups entries by local day and supports text, severity and category filters, detail copying and history export. Its clear/cancel actions concern activity history.

Open logs instead shows diagnostic messages with filter/copy/export/clear. Clearing requires confirmation inside the viewer; cancelling leaves logs intact. Read any write/export/delete error before retrying. Exported text can contain filesystem paths and source addresses, so review it before sharing.

## 7. Settings

Choose system/English/Italian language and system/light/dark theme, confirmations, diagnostics and log level. Texts, numbers and dates follow the chosen language; technical logs and the output of WinGet and Windows keep their own, and activity entries stay in the language in use when they were recorded. **Confirm destructive actions** covers uninstalling packages or Windows updates, reinstalling packages, hiding Windows updates, removing presets or sources, resetting sources or preferences and clearing the activity history. Restarting Windows and **Install all** ask even when it is off. Preferences include continuing after an error and installer-hash bypass. **WinGet retries** allows zero to three extra attempts per package for transient failures and defaults to one. Packages with unknown installed versions and pinned packages are excluded by default. Enable their respective settings and scan again to include them where supported by WinGet. Changes save automatically. If a save or reset fails, the page shows an error and returns to the settings in use. Hash bypass changes WinGet verification and is off by default. **Reset preferences** asks for confirmation when **Confirm destructive actions** is on and saves the initial values again.

Hash bypass works only after an administrator runs `winget settings --enable InstallerHashOverride`; until then WinGet rejects the switch and OnlyWinget continues with hash validation. Per-user packages cannot be installed or upgraded while OnlyWinget runs as administrator: start it normally.

~~~mermaid
flowchart LR
    Settings["Open Settings"] --> Change["Change a preference"]
    Change --> Save["Automatic save"]
    Settings --> Reset["Reset preferences"]
    Reset --> Confirm["Confirm if prompted"]
    Confirm --> Save
~~~

## Local data and help

By default both installed and portable distributions store data in LocalAppData/OnlyWinget: onlywinget.db, settings.json, source-preferences-v1.json and logs. Logs rotate at 10 MiB with at most 14 recognized files/140 MiB after successful writes. If `settings.json` is locked at startup and still cannot be read after a short retry, the app starts with the default settings and copies the file to `settings.json.unread-<date-time>` before the first save; if the copy fails, nothing is saved. A `settings.json` that is not valid JSON is renamed to `settings.json.corrupt-<date-time>`.

Preserve files on a load failure or unsupported schema and follow [workspace recovery](operations.md#workspace-schema-and-unsupported-databases). For support provide the version, operation and sanitized error as described in the [README](../README.md#support). Offline unit tests do not qualify real application installation, WinGet privileges or Windows Update execution.
