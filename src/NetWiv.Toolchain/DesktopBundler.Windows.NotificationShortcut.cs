namespace NetWiv.Toolchain;

public static partial class DesktopBundler
{
    private static string NotificationShortcutReceipt(DesktopConfiguration config) =>
        config.Deployment.WhiteLabel ? ".app-notification-shortcut.lnk" : ".netwiv-notification-shortcut.lnk";
    private sealed record NsisNotificationShortcut(string Header, string Preflight, string Install, string Uninstall);

    private static NsisNotificationShortcut RenderNsisNotificationShortcut(DesktopConfiguration config, string payload, string destination, string name)
    {
        config.Application.Integration.ValidateWindows(config.Deployment.Windows, config.Application.Identifier);
        if (!config.Application.Integration.WindowsNotificationShortcut) return new("", "", "", "");
        var receiptName = NotificationShortcutReceipt(config);
        if (File.Exists(Path.Combine(payload, receiptName)) || Directory.Exists(Path.Combine(payload, receiptName)))
            throw new InvalidDataException("The payload collides with the reserved notification shortcut ownership file.");
        var path = "$SMPROGRAMS\\" + destination + "\\" + name + ".lnk";
        var receipt = "$INSTDIR\\" + receiptName;
        return new("!include \"LogicLib.nsh\"\n!include \"Win\\COM.nsh\"\n!include \"Win\\Propkey.nsh\"", $$"""
  StrCpy $6 "{{path}}"
  System::Call 'kernel32::GetFileAttributesW(w r6)i.r9 ?e'
  Pop $5
  IntCmp $9 -1 0 notification_shortcut_conflict notification_shortcut_conflict
  StrCmp $5 2 notification_link_absent
  StrCmp $5 3 notification_link_absent notification_shortcut_conflict
notification_link_absent:
  System::Call 'kernel32::GetFileAttributesW(w "{{receipt}}")i.r9 ?e'
  Pop $5
  IntCmp $9 -1 0 notification_shortcut_conflict notification_shortcut_conflict
  StrCmp $5 2 notification_shortcut_available
  StrCmp $5 3 notification_shortcut_available notification_shortcut_conflict
notification_shortcut_conflict:
  SetErrorLevel 2
  Abort "The notification shortcut or ownership file is already occupied."
notification_shortcut_available:
""", $$"""
  ; Load only the shortcut just created by this installer; never resolve its target.
  StrCpy $0 0
  StrCpy $1 0
  StrCpy $2 0
  StrCpy $3 0
  StrCpy $4 0
  StrCpy $5 0
  StrCpy $8 0
  StrCpy $7 0
  StrCpy $6 "{{path}}"
  System::Call 'ole32::CoInitializeEx(p0,i2)i.r9'
  IntCmp $9 0 notification_com_ready notification_shortcut_cleanup notification_com_ready
notification_com_ready:
  StrCpy $8 1
  !insertmacro ComHlpr_CreateInProcInstance ${CLSID_ShellLink} ${IID_IShellLinkW} r0 .r9
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  ${IUnknown::QueryInterface} $0 '("${IID_IPersistFile}",.r1).r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  ${IPersistFile::Load} $1 '(r6,${STGM_READWRITE}).r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  ${IUnknown::QueryInterface} $0 '("${IID_IPropertyStore}",.r2).r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  System::Call '*${SYSSTRUCT_PROPERTYKEY}(${PKEY_AppUserModel_ID})p.r3'
  StrCmp $3 0 notification_shortcut_cleanup
  System::Call 'shlwapi::SHStrDupW(w "{{EscapeNsis(config.Application.Identifier)}}",*p.r5)i.r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  System::Call '*${SYSSTRUCT_PROPVARIANT}(${VT_LPWSTR},,&i8 r5)p.r4'
  StrCmp $4 0 notification_shortcut_cleanup
  ${IPropertyStore::SetValue} $2 '($3,$4).r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  ${IPropertyStore::Commit} $2 '.r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  ${IPersistFile::Save} $1 '(r6,1).r9'
  IntCmp $9 0 0 notification_shortcut_cleanup notification_shortcut_cleanup
  System::Call 'kernel32::CopyFileW(w r6,w "{{receipt}}",i1)i.r9'
  StrCmp $9 0 notification_shortcut_cleanup
  StrCpy $7 1
notification_shortcut_cleanup:
  ${If} $5 P<> 0
    System::Call 'ole32::CoTaskMemFree(p r5)'
  ${EndIf}
  ${If} $4 P<> 0
    System::Free $4
  ${EndIf}
  ${If} $3 P<> 0
    System::Free $3
  ${EndIf}
  !insertmacro ComHlpr_SafeRelease $2
  !insertmacro ComHlpr_SafeRelease $1
  !insertmacro ComHlpr_SafeRelease $0
  ${If} $8 = 1
    System::Call 'ole32::CoUninitialize()'
  ${EndIf}
  StrCmp $7 1 notification_shortcut_done
  SetErrorLevel 2
  Abort "Could not provision the notification shortcut application identity."
notification_shortcut_done:
""", $$"""
  ; Compare the complete saved artifact, so matching AUMIDs do not authorize foreign bytes.
  StrCpy $0 ""
  StrCpy $1 ""
  ClearErrors
  FileOpen $0 "{{path}}" r
  IfErrors notification_preserve_link
  FileOpen $1 "{{receipt}}" r
  IfErrors notification_preserve_link
  System::Call 'kernel32::GetFileSizeEx(p r0,*l.r2)i.r9'
  StrCmp $9 0 notification_preserve_link
  System::Call 'kernel32::GetFileSizeEx(p r1,*l.r3)i.r9'
  StrCmp $9 0 notification_preserve_link
  System::Int64Op $2 > 2097152
  Pop $9
  StrCmp $9 0 0 notification_preserve_link
  System::Int64Op $2 = $3
  Pop $9
  StrCmp $9 1 0 notification_preserve_link
  IntCmp $2 0 notification_preserve_link notification_preserve_link
  FileSeek $0 0 SET
  FileSeek $1 0 SET
notification_compare_link:
  IntCmp $2 0 notification_remove_link
  ClearErrors
  FileReadByte $0 $3
  IfErrors notification_preserve_link
  FileReadByte $1 $4
  IfErrors notification_preserve_link
  IntCmp $3 $4 0 notification_preserve_link notification_preserve_link
  IntOp $2 $2 - 1
  Goto notification_compare_link
notification_remove_link:
  FileClose $0
  FileClose $1
  StrCpy $0 ""
  StrCpy $1 ""
  Delete "{{path}}"
notification_preserve_link:
  StrCmp $0 "" +2
  FileClose $0
  StrCmp $1 "" +2
  FileClose $1
  Delete "{{receipt}}"
""");
    }

    private static string MsiNotificationShortcut(DesktopConfiguration config, bool startMenu) =>
        config.Application.Integration.WindowsNotificationShortcut && startMenu
            ? $"<ShortcutProperty Key=\"System.AppUserModel.ID\" Value=\"{WixXml(config.Application.Identifier)}\" />" : "";
}
