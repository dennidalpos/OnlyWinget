$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not ('OnlyWingetUiTestSqlite' -as [type])) {
    # winsqlite3.dll is part of Windows, so preparing the data needs no download.
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OnlyWingetUiTestSqlite {
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private static extern int sqlite3_open16(string path, out IntPtr database);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_errmsg16(IntPtr database);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_close(IntPtr database);

    public static void Execute(string path, string sql) {
        IntPtr database;
        int result = sqlite3_open16(path, out database);
        try {
            if (result == 0) result = sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException("SQLite error " + result + ": " + Marshal.PtrToStringUni(sqlite3_errmsg16(database)));
        }
        finally { sqlite3_close(database); }
    }
}
'@
}

# Creates the isolated data folder used by the live UI checks: the app language and one preset with two rows.
# The app opens it when ONLYWINGET_DATA_ROOT holds the returned path. The packages do not exist: the app looks up their
# details with WinGet, but shows the rows without waiting for them.
function New-UiTestDataRoot {
    param(
        [Parameter(Mandatory)][string]$Path,
        [ValidateSet('en', 'it')][string]$Language = 'en'
    )

    $dataRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    if (Test-Path -LiteralPath $dataRoot) { throw "The UI test data folder already exists: $dataRoot" }
    New-Item -ItemType Directory -Path $dataRoot | Out-Null
    ConvertTo-Json -InputObject @{ Language = $Language } | Set-Content -LiteralPath (Join-Path $dataRoot 'settings.json') -Encoding utf8

    # Same schema and version as WorkspaceSchemaInitializer: the app refuses a database that differs.
    [OnlyWingetUiTestSqlite]::Execute((Join-Path $dataRoot 'onlywinget.db'), @'
BEGIN;
CREATE TABLE "Presets" ("Id" TEXT NOT NULL CONSTRAINT "PK_Presets" PRIMARY KEY, "Name" TEXT NOT NULL);
CREATE TABLE "WorkspaceMetadata" ("Key" TEXT NOT NULL CONSTRAINT "PK_WorkspaceMetadata" PRIMARY KEY, "Value" TEXT NOT NULL);
CREATE TABLE "PresetItems" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_PresetItems" PRIMARY KEY,
    "PresetId" TEXT NOT NULL,
    "PackageId" TEXT NOT NULL,
    "Source" TEXT NOT NULL,
    CONSTRAINT "FK_PresetItems_Presets_PresetId" FOREIGN KEY ("PresetId") REFERENCES "Presets" ("Id") ON DELETE CASCADE
);
CREATE INDEX "IX_PresetItems_PresetId" ON "PresetItems" ("PresetId");
CREATE UNIQUE INDEX "IX_Presets_Name" ON "Presets" ("Name");
INSERT INTO "Presets" VALUES ('ui-test', 'UI test');
INSERT INTO "PresetItems" VALUES
    ('ui-test-1', 'ui-test', 'OnlyWinget.UiTest.First', 'winget'),
    ('ui-test-2', 'ui-test', 'OnlyWinget.UiTest.Second', 'winget');
INSERT INTO "WorkspaceMetadata" VALUES ('ActivePresetName', 'UI test');
PRAGMA user_version=1;
COMMIT;
'@)
    return $dataRoot
}
