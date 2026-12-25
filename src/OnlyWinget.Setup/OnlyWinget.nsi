!define PRODUCT_NAME "OnlyWinget"
!define PUBLISHER "OnlyWinget"
!define REGKEY "SOFTWARE\OnlyWinget"
!define UNINSTALL_REGKEY "SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OnlyWinget"

!ifndef PRODUCT_VERSION
  !define PRODUCT_VERSION "1.0.0"
!endif

!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\..\artifacts\installer\win-x64\publish"
!endif

!ifndef OUT_FILE
  !define OUT_FILE "..\..\artifacts\dist\OnlyWinget\Release\OnlyWinget-${PRODUCT_VERSION}-setup.exe"
!endif

!ifndef INSTALLER_FILE_INCLUDE
  !define INSTALLER_FILE_INCLUDE "${PUBLISH_DIR}\..\InstalledFiles.nsh"
!endif
!include "${INSTALLER_FILE_INCLUDE}"

!ifndef APP_ICON
  !define APP_ICON "..\OnlyWinget\Assets\OnlyWinget.ico"
!endif

!ifndef LICENSE_RTF
  !define LICENSE_RTF "License.rtf"
!endif

Unicode true
SetCompressor /SOLID lzma

; MultiUser Configuration
!define MULTIUSER_EXECUTIONLEVEL Highest
!define MULTIUSER_MUI
!define MULTIUSER_INSTALLMODE_COMMANDLINE
!define MULTIUSER_USE_PROGRAMFILES64
!define MULTIUSER_INSTALLMODE_DEFAULT_REGISTRY_KEY "${REGKEY}"
!define MULTIUSER_INSTALLMODE_DEFAULT_REGISTRY_VALUENAME "InstallDir"
!define MULTIUSER_INSTALLMODE_INSTDIR_REGISTRY_KEY "${REGKEY}"
!define MULTIUSER_INSTALLMODE_INSTDIR_REGISTRY_VALUENAME "InstallDir"
!define MULTIUSER_INSTALLMODE_INSTDIR "OnlyWinget"

!include "MultiUser.nsh"
!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "CloseOwnedApplication.nsh"

Name "${PRODUCT_NAME} ${PRODUCT_VERSION}"
OutFile "${OUT_FILE}"

!define MUI_ICON "${APP_ICON}"
!define MUI_UNICON "${APP_ICON}"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_BITMAP "Assets\HeaderBanner.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "Assets\HeaderBanner.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP "Assets\WelcomeDialog.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "Assets\WelcomeDialog.bmp"
!define MUI_ABORTWARNING

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${LICENSE_RTF}"
!insertmacro MULTIUSER_PAGE_INSTALLMODE
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
; The installer may be elevated and a direct launch would inherit it, which makes WinGet refuse per-user
; packages. Explorer starts the app with the desktop user's normal rights.
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchUnelevated
!define MUI_FINISHPAGE_RUN_TEXT "Avvia OnlyWinget / Launch OnlyWinget"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH

!insertmacro MUI_LANGUAGE "Italian"
!insertmacro MUI_LANGUAGE "English"

LangString UnsupportedOs ${LANG_ITALIAN} "OnlyWinget richiede Windows 10 versione 1809 (build 17763) o successiva a 64 bit."
LangString UnsupportedOs ${LANG_ENGLISH} "OnlyWinget requires 64-bit Windows 10 version 1809 (build 17763) or later."

Function LaunchUnelevated
  Exec '"$WINDIR\explorer.exe" "$INSTDIR\OnlyWinget.exe"'
FunctionEnd

Function .onInit
  ; Self-contained x64 build: refuse early instead of installing an app that cannot start.
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastBuild} 17763
    MessageBox MB_OK|MB_ICONSTOP "$(UnsupportedOs)" /SD IDOK
    Abort
  ${EndIf}
  SetRegView 64
  !insertmacro MULTIUSER_INIT
FunctionEnd

Function un.onInit
  ${If} ${RunningX64}
    SetRegView 64
  ${EndIf}
  !insertmacro MULTIUSER_UNINIT
FunctionEnd

Section "MainSection" SEC01
  ${If} ${RunningX64}
    SetRegView 64
  ${EndIf}
  !insertmacro OnlyWingetCloseInstallation
  SetOutPath "$INSTDIR"
  !insertmacro OnlyWingetInstallFiles
  ; RMDir cannot remove the current $OUTDIR.
  SetOutPath "$INSTDIR"
  !insertmacro OnlyWingetRemoveObsoleteFiles
  SetOutPath "$INSTDIR\ThirdPartyNotices\NSIS"
  File "ThirdParty\Installer\COPYING.txt"
  File "ThirdParty\Installer\README.txt"
  File "ThirdParty\Installer\nsis-3.13-src.tar.bz2"

  WriteRegStr SHCTX "${REGKEY}" "InstallDir" "$INSTDIR"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; The file macro leaves $OUTDIR on the last localized folder; NSIS uses $OUTDIR as the shortcut "Start in" folder.
  SetOutPath "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\OnlyWinget"
  CreateShortcut "$SMPROGRAMS\OnlyWinget\OnlyWinget.lnk" "$INSTDIR\OnlyWinget.exe" "" "$INSTDIR\OnlyWinget.exe" 0
  CreateShortcut "$SMPROGRAMS\OnlyWinget\Uninstall.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe" 0
  CreateShortcut "$DESKTOP\OnlyWinget.lnk" "$INSTDIR\OnlyWinget.exe" "" "$INSTDIR\OnlyWinget.exe" 0

  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "DisplayName" "${PRODUCT_NAME}"
  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "DisplayIcon" '"$INSTDIR\OnlyWinget.exe"'
  WriteRegStr SHCTX "${UNINSTALL_REGKEY}" "InstallLocation" '"$INSTDIR"'
  WriteRegDWORD SHCTX "${UNINSTALL_REGKEY}" "NoModify" 1
  WriteRegDWORD SHCTX "${UNINSTALL_REGKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  ${If} ${RunningX64}
    SetRegView 64
  ${EndIf}
  !insertmacro OnlyWingetCloseInstallation

  Delete "$DESKTOP\OnlyWinget.lnk"
  Delete "$SMPROGRAMS\OnlyWinget\OnlyWinget.lnk"
  Delete "$SMPROGRAMS\OnlyWinget\Uninstall.lnk"
  RMDir "$SMPROGRAMS\OnlyWinget"

  Delete "$INSTDIR\ThirdPartyNotices\NSIS\COPYING.txt"
  Delete "$INSTDIR\ThirdPartyNotices\NSIS\README.txt"
  Delete "$INSTDIR\ThirdPartyNotices\NSIS\nsis-3.13-src.tar.bz2"
  RMDir "$INSTDIR\ThirdPartyNotices\NSIS"
  !insertmacro OnlyWingetUninstallFiles
  !insertmacro OnlyWingetRemoveObsoleteFiles
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"

  DeleteRegKey SHCTX "${UNINSTALL_REGKEY}"
  DeleteRegKey SHCTX "${REGKEY}"
SectionEnd
