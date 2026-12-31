; PSVIETHOA FPKG Builder — bộ cài Windows x64 (NSIS 3, biên dịch được trên macOS/Linux bằng makensis).
; Cài ứng dụng + fpkg-cli vào Program Files, tạo lối tắt, đăng ký gỡ cài đặt và cài luôn driver Dokan kèm theo
; (msiexec im lặng) để ảnh .exfat/.ffpfsc được gắn trực tiếp — người dùng không phải cài gì thêm.
;
; Tham số biên dịch (scripts/publish-windows.sh truyền vào):
;   -DVERSION=2.1.6  -DDIST=<thư mục dist/win-x64>  -DOUTFILE=<đường dẫn Setup.exe>  -DICON=<app.ico>
;
; Chế độ cập nhật:  Setup.exe /S /UPDATE /D=<thư mục đang cài>   (/D= đứng cuối, không ngoặc kép)
; Ứng dụng tự gọi khi người dùng bấm "Cập nhật ngay" (AppUpdater.StartSetupAsync), rồi thoát. Không hỏi gì: chờ ứng dụng thoát, cho bản mới
; chạy thử, cài đè, mở lại ứng dụng. Bản mới không chạy được hoặc chờ quá lâu thì dừng TRƯỚC khi ghi đè; lần mở sau ứng dụng thấy phiên bản
; chưa đổi và báo cho người dùng. Bản đã phát hành vẫn gọi với đúng các đối số này — đừng đổi tên.

Unicode true
!include "MUI2.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"

!define APPNAME "PSVIETHOA FPKG Builder"
!define PUBLISHER "PSVIETHOA"
!define HOMEPAGE "https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder"
!define REGKEY "Software\PSVIETHOA\FPKG Builder"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PSVIETHOA FPKG Builder"

!ifndef VERSION
  !define VERSION "0.0.0"
!endif
!ifndef DIST
  !define DIST "../../dist/win-x64"
!endif
!ifndef OUTFILE
  !define OUTFILE "${DIST}/${APPNAME}-${VERSION}-win-x64-Setup.exe"
!endif
!ifndef ICON
  !define ICON "../../src/PsViethoa.FpkgBuilder.App/Assets/app.ico"
!endif

Name "${APPNAME} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "${REGKEY}" "InstallDir"
RequestExecutionLevel admin
SetCompressor /SOLID lzma
SetCompressorDictSize 64
BrandingText "PSVIETHOA — Nguyễn Thanh Sơn & Ngô Phi Phương · Main project: Drakmor"

; Phiên bản dạng số cho VIProductVersion (bản test có hậu tố như 2.2.0-test2 thì bỏ hậu tố).
!ifndef VERSION_NUMERIC
  !define VERSION_NUMERIC "${VERSION}"
!endif
VIProductVersion "${VERSION_NUMERIC}.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "LegalCopyright" "© 2026 PSVIETHOA — Nguyễn Thanh Sơn & Ngô Phi Phương · Main project: Drakmor (LibProsperoPkg)"
VIAddVersionKey "FileDescription" "${APPNAME} Setup"

; ---------- Giao diện ----------
!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_ABORTWARNING
!define MUI_LANGDLL_ALLLANGUAGES
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchApp
!define MUI_FINISHPAGE_RUN_TEXT "$(RunApp)"
!define MUI_UNCONFIRMPAGE_TEXT_TOP "$(UninstallNote)"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

; Ngôn ngữ đầu tiên là mặc định khi Windows không dùng ngôn ngữ nào trong hai.
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Vietnamese"
!insertmacro MUI_RESERVEFILE_LANGDLL

LangString RunApp ${LANG_VIETNAMESE} "Mở ${APPNAME}"
LangString RunApp ${LANG_ENGLISH} "Launch ${APPNAME}"
LangString Need64 ${LANG_VIETNAMESE} "${APPNAME} cần Windows 64-bit."
LangString Need64 ${LANG_ENGLISH} "${APPNAME} requires 64-bit Windows."
LangString DokanPresent ${LANG_VIETNAMESE} "Driver Dokan đã có sẵn — bỏ qua bước cài driver."
LangString DokanPresent ${LANG_ENGLISH} "Dokan driver already present — skipping the driver step."
LangString DokanInstalling ${LANG_VIETNAMESE} "Đang bật gắn ảnh trực tiếp (cài driver Dokan kèm theo)…"
LangString DokanInstalling ${LANG_ENGLISH} "Enabling direct image mounting (installing the bundled Dokan driver)…"
LangString DokanFailed ${LANG_VIETNAMESE} "Không cài được driver Dokan (mã lỗi msiexec bên dưới). Ứng dụng vẫn chạy bình thường: ảnh sẽ được giải nén thay vì gắn; bạn có thể bật lại trong Tuỳ chọn nâng cao."
LangString DokanFailed ${LANG_ENGLISH} "The Dokan driver could not be installed (msiexec code below). The app still works: images will be extracted instead of mounted; you can enable it again in the advanced options."
LangString VcPresent ${LANG_VIETNAMESE} "Visual C++ 2015-2022 x64 đã có sẵn — bỏ qua."
LangString VcPresent ${LANG_ENGLISH} "Visual C++ 2015-2022 x64 already present — skipping."
LangString VcInstalling ${LANG_VIETNAMESE} "Đang cài Visual C++ 2015-2022 x64 cho SDK Sony…"
LangString VcInstalling ${LANG_ENGLISH} "Installing Visual C++ 2015-2022 x64 for the Sony SDK…"
LangString UninstallNote ${LANG_VIETNAMESE} "Sẽ gỡ ${APPNAME} khỏi máy. Driver Dokan (dùng chung cho nhiều ứng dụng) được giữ lại; gỡ riêng trong Ứng dụng & tính năng nếu không cần nữa."
LangString UninstallNote ${LANG_ENGLISH} "${APPNAME} will be removed. The Dokan driver (shared by other apps) is kept; remove it separately from Apps & features if you no longer need it."

; ---------- Khởi tạo ----------
; 1 = đang chạy ở chế độ cập nhật (/S /UPDATE).
Var UpdateMode

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "$(Need64)"
    Abort
  ${EndIf}
  StrCpy $UpdateMode 0
  ${If} ${Silent}
    ${GetParameters} $R0
    ClearErrors
    ${GetOptions} $R0 "/UPDATE" $R1
    ${IfNot} ${Errors}
      StrCpy $UpdateMode 1
    ${EndIf}
  ${EndIf}
  ${If} $UpdateMode = 1
    Call WaitForApp
  ${Else}
    !insertmacro MUI_LANGDLL_DISPLAY
  ${EndIf}
FunctionEnd

Function un.onInit
  !insertmacro MUI_UNGETLANGUAGE
FunctionEnd

; Mở ứng dụng KHÔNG với quyền quản trị (qua explorer.exe) — app chạy elevated thì không kéo-thả được từ Explorer.
Function LaunchApp
  Exec '"$WINDIR\explorer.exe" "$INSTDIR\${APPNAME}.exe"'
FunctionEnd

; ---------- Chế độ cập nhật ----------
; Windows không cho mở để ghi tệp của chương trình đang chạy: còn mở được nghĩa là nó đã thoát. $R4 = 1 khi tệp còn bị giữ.
!macro CheckLocked PATH
  ${If} ${FileExists} "${PATH}"
    ClearErrors
    FileOpen $R3 "${PATH}" a
    ${If} ${Errors}
      StrCpy $R4 1
    ${Else}
      FileClose $R3
    ${EndIf}
  ${EndIf}
!macroend

; Chờ ứng dụng và fpkg-cli thoát, tối đa 60 giây; quá hạn thì dừng, chưa đụng tới gì.
Function WaitForApp
  StrCpy $R2 0
  ${Do}
    StrCpy $R4 0
    !insertmacro CheckLocked "$INSTDIR\${APPNAME}.exe"
    !insertmacro CheckLocked "$INSTDIR\fpkg-cli\fpkg-cli.exe"
    ${If} $R4 = 0
      Return
    ${EndIf}
    IntOp $R2 $R2 + 1
    ${If} $R2 > 120
      ${ExitDo}
    ${EndIf}
    Sleep 500
  ${Loop}
  ; Chỉ fpkg-cli còn chạy: cửa sổ của người dùng đã đóng nên phải mở lại. Chính ứng dụng còn chạy thì nó vẫn đang mở.
  StrCpy $R4 0
  !insertmacro CheckLocked "$INSTDIR\${APPNAME}.exe"
  ${If} $R4 = 0
    Call LaunchApp
  ${EndIf}
  SetErrorLevel 3
  Quit
FunctionEnd

Function .onInstSuccess
  ${If} $UpdateMode = 1
    Call LaunchApp
  ${EndIf}
FunctionEnd

Function .onInstFailed
  ${If} $UpdateMode = 1
  ${AndIf} ${FileExists} "$INSTDIR\${APPNAME}.exe"
    Call LaunchApp
  ${EndIf}
FunctionEnd

; Bản mới phải khởi động được trên chính máy này rồi mới được ghi đè bản cũ — cùng phép thử với bản .zip (--update-self-test). Tệp chạy chỉ
; nằm một lần trong bộ cài: NSIS gộp dữ liệu trùng nhau.
Section "-SelfTest"
  ${If} $UpdateMode = 1
    InitPluginsDir
    SetOutPath "$PLUGINSDIR\selftest"
    File "${DIST}/app/${APPNAME}.exe"
    nsExec::Exec /TIMEOUT=120000 '"$PLUGINSDIR\selftest\${APPNAME}.exe" --update-self-test'
    Pop $0
    SetOutPath "$INSTDIR"
    RMDir /r "$PLUGINSDIR\selftest"
    ${If} $0 != "0"
      SetErrorLevel 4
      Abort
    ${EndIf}
  ${EndIf}
SectionEnd

; ---------- Cài đặt ----------
Section "-App"
  SetOutPath "$INSTDIR"
  File /r "${DIST}/app/"
  SetOutPath "$INSTDIR\fpkg-cli"
  File /r "${DIST}/fpkg-cli/"
  SetOutPath "$INSTDIR"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "${REGKEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "${REGKEY}" "Version" "${VERSION}"
  WriteRegStr HKCU "Software\Classes\psviethoa" "" "URL:PSVIETHOA"
  WriteRegStr HKCU "Software\Classes\psviethoa" "URL Protocol" ""
  WriteRegStr HKCU "Software\Classes\psviethoa\shell\open\command" "" '"$INSTDIR\${APPNAME}.exe" --protocol "%1"'

  WriteRegStr HKLM "${UNINST_KEY}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINST_KEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${UNINST_KEY}" "URLInfoAbout" "${HOMEPAGE}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APPNAME}.exe"
  WriteRegStr HKLM "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINST_KEY}" "EstimatedSize" "$0"

  ; Cập nhật: đường dẫn không đổi nên lối tắt đang có vẫn dùng được; đừng tạo lại cái người dùng đã xoá.
  ${If} $UpdateMode = 0
    CreateDirectory "$SMPROGRAMS\${APPNAME}"
    CreateShortcut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\${APPNAME}.exe"
    CreateShortcut "$SMPROGRAMS\${APPNAME}\Gỡ cài đặt ${APPNAME}.lnk" "$INSTDIR\Uninstall.exe"
    CreateShortcut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\${APPNAME}.exe"
  ${EndIf}
SectionEnd

; Driver Dokan: cài im lặng nếu máy chưa có (dokan2.dll trong System32 thật, không qua chuyển hướng WOW64). Khi cập nhật thì bỏ qua: máy chưa
; có nghĩa là người dùng đã gỡ hoặc cài không được — đừng lặng lẽ cài lại driver; bật lại được trong Tuỳ chọn nâng cao.
Section "-Dokan"
  ${If} $UpdateMode = 1
    Return
  ${EndIf}
  ${DisableX64FSRedirection}
  ${If} ${FileExists} "$SYSDIR\dokan2.dll"
    DetailPrint "$(DokanPresent)"
  ${Else}
    DetailPrint "$(DokanInstalling)"
    ClearErrors
    ExecWait '"$SYSDIR\msiexec.exe" /i "$INSTDIR\redist\Dokan_x64.msi" /qn /norestart' $0
    ${If} $0 = 3010
    ${OrIf} $0 = 1641
      DetailPrint "Dokan: cần khởi động lại (msiexec $0)"
      SetRebootFlag true
    ${ElseIf} $0 != 0
      DetailPrint "Dokan: msiexec exit $0"
      MessageBox MB_ICONEXCLAMATION|MB_OK "$(DokanFailed)$\r$\n$\r$\nmsiexec: $0"
    ${Else}
      DetailPrint "Dokan: OK"
    ${EndIf}
  ${EndIf}
  ${EnableX64FSRedirection}
SectionEnd

; Visual C++ 2015-2022 x64 cho SDK Sony (prospero-pub-cmd.exe): cài im lặng nếu System32 thật chưa có msvcp140.dll / vcruntime140_1.dll.
Section "-VcRedist"
  ${DisableX64FSRedirection}
  ${If} ${FileExists} "$SYSDIR\msvcp140.dll"
  ${AndIf} ${FileExists} "$SYSDIR\vcruntime140_1.dll"
    DetailPrint "$(VcPresent)"
  ${ElseIf} ${FileExists} "$INSTDIR\redist\vc_redist.x64.exe"
    DetailPrint "$(VcInstalling)"
    ExecWait '"$INSTDIR\redist\vc_redist.x64.exe" /install /quiet /norestart' $0
    DetailPrint "vc_redist: exit $0"
    ${If} $0 = 3010
      SetRebootFlag true
    ${EndIf}
  ${EndIf}
  ${EnableX64FSRedirection}
SectionEnd

; Visual C++ x86 cho PS4 Fake PKG Tools (orbis-pub-cmd.exe 32-bit cần VC++ 2008 SP1 x86; zlib1.dll cần VC++ 2015-2022 x86).
Section "-VcRedistX86"
  ${DisableX64FSRedirection}
  FindFirst $1 $2 "$WINDIR\WinSxS\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.*"
  FindClose $1
  ${If} $2 == ""
  ${AndIf} ${FileExists} "$INSTDIR\redist\vcredist_x86_2008.exe"
    DetailPrint "$(VcInstalling) (2008 x86)"
    ExecWait '"$INSTDIR\redist\vcredist_x86_2008.exe" /q' $0
    DetailPrint "vcredist 2008 x86: exit $0"
  ${EndIf}
  ${If} ${FileExists} "$WINDIR\SysWOW64\vcruntime140.dll"
  ${AndIf} ${FileExists} "$WINDIR\SysWOW64\msvcp140.dll"
    DetailPrint "$(VcPresent) (x86)"
  ${ElseIf} ${FileExists} "$INSTDIR\redist\vc_redist.x86.exe"
    DetailPrint "$(VcInstalling) (x86)"
    ExecWait '"$INSTDIR\redist\vc_redist.x86.exe" /install /quiet /norestart' $0
    DetailPrint "vc_redist x86: exit $0"
    ${If} $0 = 3010
      SetRebootFlag true
    ${EndIf}
  ${EndIf}
  ${EnableX64FSRedirection}
SectionEnd

; ---------- Gỡ cài đặt ----------
Section "Uninstall"
  ReadRegStr $0 HKCU "Software\Classes\psviethoa\shell\open\command" ""
  ${If} $0 == '"$INSTDIR\${APPNAME}.exe" --protocol "%1"'
    DeleteRegKey HKCU "Software\Classes\psviethoa"
  ${EndIf}
  Delete "$DESKTOP\${APPNAME}.lnk"
  RMDir /r "$SMPROGRAMS\${APPNAME}"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKLM "${UNINST_KEY}"
  DeleteRegKey HKLM "${REGKEY}"
SectionEnd
