; Per-user installer for the Garam client.
;
; Build (NSIS 3, makensis on PATH) after publishing:
;   dotnet publish src\Garam.Client -c Release -o publish
;   makensis installer\garam.nsi
; -> dist\Garam_<version>_x64-setup.exe
;
; It installs where the earlier Tauri builds did (%LOCALAPPDATA%\Garam, same uninstall key),
; so updating from a Tauri build replaces it in place. The in-app updater runs it with
;   /P  passive: no questions, only a progress window
;   /R  start Garam when done
; /S (fully silent) works as usual.

Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!define VERSION "0.1.9"   ; keep in step with <Version> in src\Garam.Client\Garam.Client.csproj
!define PRODUCT "Garam"
!define EXE "Garam.exe"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT}"
!define PUBLISH "..\publish"

Name "${PRODUCT}"
OutFile "..\dist\${PRODUCT}_${VERSION}_x64-setup.exe"
InstallDir "$LOCALAPPDATA\${PRODUCT}"
RequestExecutionLevel user
SetCompressor /SOLID lzma
Icon "..\src\Garam.Client\Assets\icon.ico"
UninstallIcon "..\src\Garam.Client\Assets\icon.ico"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${PRODUCT}"
VIAddVersionKey "FileDescription" "Garam demo client installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "Garam"
VIAddVersionKey "LegalCopyright" "MIT"

Var Passive
Var Restart

!define MUI_ICON "..\src\Garam.Client\Assets\icon.ico"
!define MUI_UNICON "..\src\Garam.Client\Assets\icon.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPassive
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/P" $1
  ${IfNot} ${Errors}
    StrCpy $Passive 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $0 "/R" $1
  ${IfNot} ${Errors}
    StrCpy $Restart 1
  ${EndIf}
FunctionEnd

Function SkipIfPassive
  ${If} $Passive == 1
    Abort
  ${EndIf}
FunctionEnd

Section "Install"
  SetOutPath "$INSTDIR"
  ; The updater exits Garam before this runs; make sure it is gone before replacing files.
  nsExec::Exec 'taskkill /F /IM ${EXE}'
  Sleep 500


  ; Leftovers of the previous version's runtime and pages are replaced wholesale.
  RMDir /r "$INSTDIR\ui"
  File /r "${PUBLISH}\*.*"

  WriteUninstaller "$INSTDIR\uninstall.exe"
  CreateShortcut "$SMPROGRAMS\${PRODUCT}.lnk" "$INSTDIR\${EXE}"

  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Garam"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" $0

  ${If} $Restart == 1
    Exec '"$INSTDIR\${EXE}"'
  ${EndIf}
  ${If} $Passive == 1
    SetAutoClose true
  ${EndIf}
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /F /IM ${EXE}'
  Sleep 500
  ; Settings are in %APPDATA%\Garam and stay. The whole folder goes only when it is a Garam
  ; folder, so a hand-picked install folder that holds other things is never wiped.
  ${GetFileName} "$INSTDIR" $0
  ${If} $0 == "${PRODUCT}"
  ${AndIf} ${FileExists} "$INSTDIR\${EXE}"
    RMDir /r "$INSTDIR"
  ${Else}
    Delete "$INSTDIR\${EXE}"
    Delete "$INSTDIR\uninstall.exe"
    RMDir /r "$INSTDIR\ui"
    RMDir /r "$INSTDIR\cs2"
  ${EndIf}
  Delete "$SMPROGRAMS\${PRODUCT}.lnk"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
SectionEnd
