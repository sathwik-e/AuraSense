; AuraSense for Windows installer (NSIS 3, builds on Windows, Linux or macOS with makensis).
;
; Installs to Program Files\AuraSense:
;   AuraSense.exe                      tray app (runs as the user)
;   AuraSense.Service.exe              Windows service "AuraSenseService" (LocalSystem)
;   AuraSenseCredentialProvider.dll    lock-screen component loaded by LogonUI
; and registers the service, the credential provider, a Start menu shortcut, an inbound firewall
; rule for the phone-unlock port (private networks only) and an Apps & features entry.

Unicode true
ManifestDPIAware true
RequestExecutionLevel admin
SetCompressor /SOLID lzma

!ifndef VERSION
  !define VERSION "1.4.0"
!endif
!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\build\publish"
!endif
!ifndef CP_DLL
  !define CP_DLL "..\build\cp\AuraSenseCredentialProvider.dll"
!endif
!ifndef OUT_FILE
  !define OUT_FILE "..\build\AuraSense-Setup.exe"
!endif

!define APP_NAME "AuraSense"
!define SERVICE "AuraSenseService"
!define CP_CLSID "{5C2B6E3A-7A41-4D8E-9F1B-AE5A3C0D1E77}"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\AuraSense"
!define FIREWALL_RULE "AuraSense Phone Unlock"

Name "${APP_NAME}"
OutFile "${OUT_FILE}"
InstallDir "$PROGRAMFILES64\AuraSense"
BrandingText "AuraSense ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "AuraSense"
VIAddVersionKey "FileDescription" "AuraSense Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "AuraSense Project"
VIAddVersionKey "LegalCopyright" "MIT License"

!include "MUI2.nsh"
!include "x64.nsh"
!include "LogicLib.nsh"
!include "WinVer.nsh"

!define MUI_ICON "..\assets\AuraSense.ico"
!define MUI_UNICON "..\assets\AuraSense.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "..\assets\installer-side.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "..\assets\installer-side.bmp"
!define MUI_ABORTWARNING

!define MUI_WELCOMEPAGE_TITLE "Install AuraSense"
!define MUI_WELCOMEPAGE_TEXT "AuraSense locks your PC when your phone walks away and unlocks it when you come back.$\r$\n$\r$\nSetup installs the AuraSense app, a background service that keeps your password safe, and a small lock-screen component (like Windows Hello) that signs you in.$\r$\n$\r$\nYour PIN, password and Windows Hello keep working as before."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE.txt"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "AuraSense is installed"
!define MUI_FINISHPAGE_TEXT "Open AuraSense to pick your phone, run the 10-second desk scan and save your Windows password."
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Open AuraSense"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchAsUser
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "AuraSense needs 64-bit Windows 10 (version 2004) or Windows 11."
    Abort
  ${EndIf}
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_ICONSTOP "AuraSense needs Windows 10 (version 2004) or Windows 11."
    Abort
  ${EndIf}
  SetRegView 64
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

; The finish page runs elevated; go through Explorer so AuraSense starts as the signed-in user.
Function LaunchAsUser
  Exec '"$WINDIR\explorer.exe" "$INSTDIR\AuraSense.exe"'
FunctionEnd

!macro StopEverything
  DetailPrint "Stopping AuraSense…"
  nsExec::Exec '"$SYSDIR\sc.exe" stop ${SERVICE}'
  Sleep 1500
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM AuraSense.exe'
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM AuraSense.Service.exe'
  Sleep 500
!macroend

Section "AuraSense" SecMain
  SectionIn RO
  !insertmacro StopEverything

  SetOutPath "$INSTDIR"
  File /r /x "*.pdb" /x "createdump.exe" "${PUBLISH_DIR}\*.*"

  ; LogonUI may still hold the previous lock-screen component; replace it at the next restart if so.
  ClearErrors
  SetOverwrite try
  File "${CP_DLL}"
  ${If} ${Errors}
    File "/oname=AuraSenseCredentialProvider.dll.new" "${CP_DLL}"
    Rename /REBOOTOK "$INSTDIR\AuraSenseCredentialProvider.dll.new" "$INSTDIR\AuraSenseCredentialProvider.dll"
    DetailPrint "The lock-screen component will be updated when Windows restarts."
  ${EndIf}
  SetOverwrite on
  File "/oname=LICENSE.txt" "..\LICENSE.txt"

  ; Lock-screen credential provider (64-bit registry view).
  WriteRegStr HKCR "CLSID\${CP_CLSID}" "" "AuraSense Credential Provider"
  WriteRegStr HKCR "CLSID\${CP_CLSID}\InprocServer32" "" "$INSTDIR\AuraSenseCredentialProvider.dll"
  WriteRegStr HKCR "CLSID\${CP_CLSID}\InprocServer32" "ThreadingModel" "Apartment"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\${CP_CLSID}" "" "AuraSense"

  ; Service: create or repoint, restart on failure, start now.
  nsExec::ExecToLog '"$SYSDIR\sc.exe" query ${SERVICE}'
  Pop $0
  ${If} $0 == 0
    nsExec::ExecToLog '"$SYSDIR\sc.exe" config ${SERVICE} binPath= "\"$INSTDIR\AuraSense.Service.exe\"" start= auto'
  ${Else}
    nsExec::ExecToLog '"$SYSDIR\sc.exe" create ${SERVICE} binPath= "\"$INSTDIR\AuraSense.Service.exe\"" start= auto obj= LocalSystem DisplayName= "AuraSense Service"'
  ${EndIf}
  nsExec::ExecToLog '"$SYSDIR\sc.exe" description ${SERVICE} "Keeps the AuraSense unlock password as an LSA secret, verifies it with Windows and brokers proximity unlocks to the lock screen."'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" failure ${SERVICE} reset= 86400 actions= restart/5000/restart/5000/restart/30000'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" start ${SERVICE}'

  ; Phone unlock listener: private networks only.
  nsExec::Exec '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="${FIREWALL_RULE}"'
  nsExec::ExecToLog '"$SYSDIR\netsh.exe" advfirewall firewall add rule name="${FIREWALL_RULE}" dir=in action=allow program="$INSTDIR\AuraSense.exe" protocol=TCP localport=8765 profile=private enable=yes'

  CreateShortcut "$SMPROGRAMS\AuraSense.lnk" "$INSTDIR\AuraSense.exe" "" "$INSTDIR\AuraSense.exe" 0

  WriteUninstaller "$INSTDIR\Uninstall AuraSense.exe"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayName" "AuraSense"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINST_KEY}" "Publisher" "AuraSense Project"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\AuraSense.exe"
  WriteRegStr HKLM "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "URLInfoAbout" "https://github.com/sathwik-e/AuraSense"
  WriteRegStr HKLM "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall AuraSense.exe"'
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "EstimatedSize" 130000
SectionEnd

Section "Uninstall"
  !insertmacro StopEverything

  ; Remove the lock-screen component first so LogonUI stops loading it.
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\${CP_CLSID}"
  DeleteRegKey HKCR "CLSID\${CP_CLSID}"

  ; Delete every stored password (LSA secrets), undo the lock-screen policy if AuraSense set it,
  ; and remove %ProgramData%\AuraSense.
  ExecWait '"$INSTDIR\AuraSense.Service.exe" --uninstall-cleanup'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete ${SERVICE}'
  nsExec::Exec '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="${FIREWALL_RULE}"'
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "AuraSense"

  Delete "$SMPROGRAMS\AuraSense.lnk"
  Delete /REBOOTOK "$INSTDIR\AuraSenseCredentialProvider.dll"
  RMDir /r /REBOOTOK "$INSTDIR"
  DeleteRegKey HKLM "${UNINST_KEY}"
SectionEnd
