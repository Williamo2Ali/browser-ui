; Browser UI - NSIS installer script (app only)
; Run from this folder (installer\):  makensis BrowserUI.nsi
; Output: ..\setup.exe  (project root)
; App payload: app\  (dotnet publish Release, framework-dependent,
;                     plus BrowserUI.pri/*.xbf copied from bin\x64\Release)
; Prerequisites are NOT embedded (extracting ~100 MB to $TEMP during
; setup caused failures on the target machine). Install them manually
; first from the ..\prerequisites\ folder (numbered files, in order):
;   1-WindowsAppRuntimeInstall-x64.exe
;   2-dotnet-runtime-8.0-win-x64.exe
;   3-MicrosoftEdgeWebView2RuntimeInstallerX64.exe (only if WebView2 missing)

Unicode true

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WinVer.nsh"

SetCompressor /SOLID lzma

Name "Browser UI"
OutFile "..\setup.exe"
InstallDir "$PROGRAMFILES64\Browser UI"
InstallDirRegKey HKLM "Software\BrowserUI" "InstallDir"
RequestExecutionLevel admin
Icon "..\Assets\browser.ico"
UninstallIcon "..\Assets\browser.ico"

VIProductVersion "1.0.0.0"
VIAddVersionKey "ProductName" "Browser UI"
VIAddVersionKey "FileDescription" "Browser UI Setup"
VIAddVersionKey "FileVersion" "1.0.0.0"
VIAddVersionKey "ProductVersion" "1.0.0.0"

!define MUI_ABORTWARNING
!define MUI_ICON "..\Assets\browser.ico"
!define MUI_UNICON "..\Assets\browser.ico"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Arabic"

Function .onInit
  ${Unless} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "يتطلب Browser UI نظام Windows 64-bit.$\r$\nThis installer requires 64-bit Windows."
    Abort
  ${EndUnless}
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "يتطلب Browser UI نظام Windows 10 أو أحدث.$\r$\nBrowser UI requires Windows 10 or later."
    Abort
  ${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------
Section "Browser UI" SecMain
  SetOutPath "$INSTDIR"
  File /r /x "*.pdb" "app\*.*"

  CreateDirectory "$SMPROGRAMS\Browser UI"
  CreateShortcut "$SMPROGRAMS\Browser UI\Browser UI.lnk" "$INSTDIR\BrowserUI.exe" "" "$INSTDIR\Assets\browser.ico"
  CreateShortcut "$DESKTOP\Browser UI.lnk" "$INSTDIR\BrowserUI.exe" "" "$INSTDIR\Assets\browser.ico"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKLM "Software\BrowserUI" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "DisplayName" "Browser UI"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "DisplayVersion" "1.0.0"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "DisplayIcon" "$INSTDIR\BrowserUI.exe"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "EstimatedSize" 56848
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "NoModify" 1
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI" "NoRepair" 1

  ; --- Default-browser registration -----------------------------------
  ; Without these keys Windows 11 never lists Browser UI under
  ; Settings > Apps > Default apps, so it cannot be chosen as the
  ; default browser. This installer is 32-bit: its HKLM writes land
  ; in WOW6432Node by default (see the Uninstall key above), but
  ; 64-bit Explorer/Settings read only the real 64-bit hive, so
  ; switch the registry view for this block and restore it after.
  ; The user's actual choice is still made in Settings afterwards -
  ; the UserChoice hash must never be written from here.
  SetRegView 64
  ; RegisteredApplications holds a VALUE named after the app (not a subkey) -
  ; Settings enumerates those values only. Also drop the legacy subkey that
  ; earlier builds wrote here by mistake so upgrades leave no orphan behind.
  DeleteRegKey HKLM "Software\RegisteredApplications\Browser UI"
  WriteRegStr HKLM "Software\RegisteredApplications" "Browser UI" "Software\Clients\StartMenuInternet\Browser UI\Capabilities"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI" "" "Browser UI"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities" "ApplicationName" "Browser UI"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities" "ApplicationDescription" "Browser UI is a web browser that runs webpages and applications with lightning speed, with a built-in apps workspace and password vault."
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities" "ApplicationIcon" "$INSTDIR\BrowserUI.exe,0"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\URLAssociations" "http" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\URLAssociations" "https" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\FileAssociations" ".htm" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\FileAssociations" ".html" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\FileAssociations" ".shtml" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\FileAssociations" ".xhtml" "BrowserUIHTML"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\Capabilities\Startmenu" "StartMenuInternet" "Browser UI"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\DefaultIcon" "" "$INSTDIR\BrowserUI.exe,0"
  WriteRegStr HKLM "Software\Clients\StartMenuInternet\Browser UI\shell\open\command" "" '"$INSTDIR\BrowserUI.exe" "%1"'
  ; ProgId: scheme handler for http/https and handler for web pages.
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML" "" "Browser UI HTML Document"
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML" "FriendlyTypeName" "Browser UI HTML Document"
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML" "URL Protocol" ""
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML\Application" "ApplicationName" "Browser UI"
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML\Application" "ApplicationDescription" "Browser UI is a web browser that runs webpages and applications with lightning speed."
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML\Application" "ApplicationIcon" "$INSTDIR\BrowserUI.exe,0"
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML\DefaultIcon" "" "$INSTDIR\BrowserUI.exe,0"
  WriteRegStr HKLM "Software\Classes\BrowserUIHTML\shell\open\command" "" '"$INSTDIR\BrowserUI.exe" "%1"'
  SetRegView lastused
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, i 0, i 0)'
SectionEnd

; ---------------------------------------------------------------------------
Section "Uninstall"
  Delete "$DESKTOP\Browser UI.lnk"
  Delete "$SMPROGRAMS\Browser UI\Browser UI.lnk"
  RMDir "$SMPROGRAMS\Browser UI"

  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\BrowserUI"
  DeleteRegKey HKLM "Software\BrowserUI"

  ; Default-browser registration (written in the 64-bit view).
  SetRegView 64
  DeleteRegValue HKLM "Software\RegisteredApplications" "Browser UI"
  DeleteRegKey HKLM "Software\RegisteredApplications\Browser UI"
  DeleteRegKey HKLM "Software\Clients\StartMenuInternet\Browser UI"
  DeleteRegKey HKLM "Software\Classes\BrowserUIHTML"
  SetRegView lastused
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, i 0, i 0)'

  ; NOTE: user data in %LOCALAPPDATA%\BrowserUI (accounts, vaults, sessions)
  ; is intentionally preserved. Shared runtimes are not removed either.
  ${If} ${FileExists} "$INSTDIR\BrowserUI.exe"
    RMDir /r "$INSTDIR"
  ${EndIf}
SectionEnd
