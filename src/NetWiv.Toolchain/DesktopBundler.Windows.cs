// Adapted from NetWiv.Cli's managed WiX/NSIS renderers. No runtime marker patching.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NetWiv.Toolchain;

public static partial class DesktopBundler
{
    public static string RenderNsis(DesktopConfiguration config, string payload, string binary, string output)
    {
        // Escape PowerShell variables for NSIS. Hash without loading modules from the caller's PSModulePath.
        const string hashInstaller = "$$ErrorActionPreference=[System.Management.Automation.ActionPreference]::Stop; " +
            "$$stream=[IO.File]::OpenRead($$env:UPDATE_INSTALL_SOURCE); " +
            "try { $$sha=[Security.Cryptography.SHA256]::Create(); try { $$hash=$$sha.ComputeHash($$stream) } " +
            "finally { $$sha.Dispose() } } finally { $$stream.Dispose() }; [Console]::Write(([BitConverter]::ToString($$hash) -replace [char]45))";
        ValidateInstallerName(Product(config));
        var identifier = WindowsInstallerIdentifier(config);
        var options = config.Deployment.Windows;
        ValidateWorkingDirectory(payload, options.WorkingDirectory);
        var product = EscapeNsis(Product(config));
        var defaultName = InstallerDestinationName(Product(config), identifier + ":" + options.RegistryHive, 200);
        var destination = EscapeNsis(defaultName);
        var name = EscapeNsis(options.ShortcutName ?? defaultName);
        var hive = options.RegistryHive;
        var key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + EscapeNsis(identifier);
        var context = options.PerMachine ? "all" : "current";
        var notification = RenderNsisNotificationShortcut(config, payload, destination, name);
        var shortcuts = new StringBuilder();
        // CreateShortcut captures $OUTDIR as the shortcut's working directory.
        shortcuts.AppendLine($"  SetOutPath \"$INSTDIR{(options.WorkingDirectory == "." ? "" : "\\" + EscapeNsis(options.WorkingDirectory))}\"");
        if (options.Desktop ?? true)
            shortcuts.AppendLine($"  CreateShortcut \"$DESKTOP\\{name}.lnk\" \"$INSTDIR\\{EscapeNsis(binary)}\" \"{EscapeNsis(options.CommandLine)}\"");
        if (options.StartMenu)
        {
            shortcuts.AppendLine($"  CreateDirectory \"$SMPROGRAMS\\{destination}\"");
            shortcuts.AppendLine($"  CreateShortcut \"$SMPROGRAMS\\{destination}\\{name}.lnk\" \"$INSTDIR\\{EscapeNsis(binary)}\" \"{EscapeNsis(options.CommandLine)}\"");
            shortcuts.AppendLine(notification.Install);
        }
        // Only remove package-owned files; a selected directory can contain unrelated user data.
        const string recovery = ".app-recovery.exe";
        if (File.Exists(Path.Combine(payload, recovery)) || Directory.Exists(Path.Combine(payload, recovery)))
            throw new InvalidDataException("A payload entry collides with the reserved recovery installer.");
        var longestSuffix = Math.Max(binary.Length, recovery.Length);
        if (config.Application.Integration.WindowsNotificationShortcut) longestSuffix = Math.Max(longestSuffix, NotificationShortcutReceipt(config).Length);
        longestSuffix = Math.Max(longestSuffix, options.WorkingDirectory == "." ? 0 : options.WorkingDirectory.Length);
        var removal = new StringBuilder();
        var integration = RenderNsisIntegration(config, binary);
        longestSuffix = Math.Max(longestSuffix, integration.MaximumSuffixLength);
        foreach (var file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
        {
            longestSuffix = Math.Max(longestSuffix, Path.GetRelativePath(payload, file).Length);
            removal.AppendLine("  ClearErrors");
            removal.AppendLine($"  Delete \"$INSTDIR\\{EscapeNsis(Path.GetRelativePath(payload, file).Replace(Path.DirectorySeparatorChar, '\\'))}\"");
            removal.AppendLine("  IfErrors uninstall_failed");
        }
        var directories = Directory.EnumerateDirectories(payload, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(payload, path).Replace(Path.DirectorySeparatorChar, '\\')).ToHashSet(StringComparer.Ordinal);
        for (var directory = options.WorkingDirectory; directory != "." && directory.Length > 0;)
        {
            directories.Add(directory);
            var separator = directory.LastIndexOf('\\');
            directory = separator < 0 ? "" : directory[..separator];
        }
        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            longestSuffix = Math.Max(longestSuffix, directory.Length);
            removal.AppendLine($"  RMDir \"$INSTDIR\\{EscapeNsis(directory)}\"");
        }
        return $"""
Unicode true
!include "FileFunc.nsh"
{notification.Header}
Name "{product}"
OutFile "{EscapeNsisFilePath(output)}"
InstallDir "{(options.PerMachine ? "$PROGRAMFILES64" : "$LOCALAPPDATA")}\{destination}"
RequestExecutionLevel {(options.PerMachine ? "admin" : "user")}
{(options.AllowDirectorySelection ? "Page directory" : "")}
Page instfiles
UninstPage instfiles
Function .onInit
  SetShellVarContext {context}
  ; NSIS hides /D from $CMDLINE and InstallDirRegKey cannot read a 64-bit registry view.
  ; Inspect the original command line only to detect the override; NSIS already parsed its path.
  System::Call 'kernel32::GetCommandLineW() w .r1'
  ClearErrors
  {"${GetOptions}"} $1 "/D=" $2
  IfErrors 0 install_path_ready
  SetRegView 64
  ReadRegStr $0 {hive} "{key}" "InstallLocation"
  StrCmp $0 "" install_path_ready
  StrCpy $INSTDIR $0
install_path_ready:
  SetRegView 32
{(options.PerMachine ? "" : $"""
  ReadRegStr $0 HKCU "Software\Microsoft\EdgeUpdate\Clients\{WebView2Client}" "pv"
  StrCmp $0 "" check_machine
  StrCmp $0 "0.0.0.0" check_machine runtime_found
check_machine:
""")}
  ReadRegStr $0 HKLM "Software\Microsoft\EdgeUpdate\Clients\{WebView2Client}" "pv"
  StrCmp $0 "" missing_runtime
  StrCmp $0 "0.0.0.0" missing_runtime runtime_found
missing_runtime:
  IfSilent runtime_abort
  MessageBox MB_YESNO|MB_ICONEXCLAMATION "Microsoft Edge WebView2 Runtime{(options.PerMachine ? " installed for all users" : "")} is required. Install it, then run this installer again. Open the Microsoft download page?" IDNO runtime_abort
  ExecShell "open" "https://developer.microsoft.com/microsoft-edge/webview2/"
runtime_abort:
  SetErrorLevel 2
  Abort
runtime_found:
  SetRegView 64
FunctionEnd
Section
  ; Check numeric lengths before expansion into an NSIS string can truncate the path.
  StrLen $0 $INSTDIR
  IntOp $0 $0 + {longestSuffix + 1}
  IntCmp $0 1000 path_length_ok path_length_ok
  SetErrorLevel 2
  Abort "Installation paths exceed 1000 characters."
path_length_ok:
  SetShellVarContext {context}
  SetRegView 64
  ; Hash the signed installer before changing an existing installation.
  System::Call 'kernel32::SetEnvironmentVariableW(w "UPDATE_INSTALL_SOURCE", w "$EXEPATH") i.r0'
  StrCmp $0 0 digest_failed
  nsExec::ExecToStack '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "{hashInstaller}"'
  Pop $0
  Pop $R9
  StrCmp $0 0 0 digest_failed
  StrLen $0 $R9
  IntCmp $0 64 digest_ready
digest_failed:
  SetErrorLevel 3
  Abort "Could not hash the recovery installer."
digest_ready:
  ; A file-scoped uninstaller knows the previous payload, including files removed in this release.
  ReadRegStr $0 {hive} "{key}" "InstallLocation"
  StrCmp $0 "" links_clean
  ReadRegDWORD $1 {hive} "{key}" "FileScopedUninstall"
  IntCmp $1 1 0 upgrade_failed upgrade_failed
  IfFileExists "$0\uninstall.exe" 0 upgrade_failed
  ClearErrors
  ExecWait '$\"$0\uninstall.exe$\" /S _?=$0' $1
  IfErrors upgrade_failed
  StrCmp $1 0 0 upgrade_failed
  ; The in-place uninstaller cannot delete itself; remove it after the process exits.
  ClearErrors
  Delete "$0\uninstall.exe"
  IfErrors upgrade_failed
  RMDir "$0"
  Goto links_clean
upgrade_failed:
  SetErrorLevel 2
  Abort "Could not remove the previous version's package files."
links_clean:
{integration.Preflight}
{notification.Preflight}
  IfFileExists "$INSTDIR\{recovery}" upgrade_failed
  ClearErrors
  SetOutPath "$INSTDIR"
  File /r "{EscapeNsisFilePath(payload)}\*"
  WriteUninstaller "$INSTDIR\uninstall.exe"
  IfErrors upgrade_failed
  System::Call 'kernel32::CopyFileW(w "$EXEPATH", w "$INSTDIR\{recovery}", i 1) i.r0'
  StrCmp $0 1 recovery_ready
  SetErrorLevel 4
  Abort "Could not save the recovery installer."
recovery_ready:
{shortcuts}
  WriteRegDWORD {hive} "{key}" "FileScopedUninstall" 1
  WriteRegStr {hive} "{key}" "RecoverySha256" "$R9"
  WriteRegStr {hive} "{key}" "ShortcutName" "{name}"
  WriteRegStr {hive} "{key}" "DisplayName" "{product}"
  WriteRegStr {hive} "{key}" "DisplayVersion" "{EscapeNsis(Version(config))}"
  WriteRegStr {hive} "{key}" "Publisher" "{EscapeNsis(Publisher(config))}"
  WriteRegStr {hive} "{key}" "InstallLocation" "$INSTDIR"
  WriteRegStr {hive} "{key}" "UninstallString" '$\"$INSTDIR\uninstall.exe$\"'
  WriteRegStr {hive} "{key}" "QuietUninstallString" '$\"$INSTDIR\uninstall.exe$\" /S'
  WriteRegDWORD {hive} "{key}" "NoModify" 1
  WriteRegDWORD {hive} "{key}" "NoRepair" 1
{integration.Install}
SectionEnd
Section "Uninstall"
  SetShellVarContext {context}
  SetRegView 64
  ; Keep registration, links and the ownership list if a payload file is locked.
{removal}
  ClearErrors
  Delete "$INSTDIR\{recovery}"
  IfErrors uninstall_failed
{integration.Uninstall}
  {(options.Desktop ?? true ? $"Delete \"$DESKTOP\\{name}.lnk\"" : "")}
  {(config.Application.Integration.WindowsNotificationShortcut ? notification.Uninstall : options.StartMenu ? $"Delete \"$SMPROGRAMS\\{destination}\\{name}.lnk\"" : "")}
  RMDir "$SMPROGRAMS\{destination}"
  DeleteRegKey {hive} "{key}"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
  SetErrorLevel 0
  Goto uninstall_done
uninstall_failed:
  SetErrorLevel 2
  Abort "Could not remove package files. Close the application and retry removal or upgrade."
uninstall_done:
SectionEnd
""";
    }

    public static string RenderMsi(DesktopConfiguration config, string payload, string binary)
    {
        ValidateInstallerName(Product(config));
        _ = WindowsInstallerIdentifier(config);
        var options = config.Deployment.Windows;
        config.Application.Integration.ValidateWindows(options, config.Application.Identifier);
        ValidateWorkingDirectory(payload, options.WorkingDirectory);
        var product = Product(config);
        var configuredUpgradeCode = Guid.Parse(UpgradeCode(config)).ToString("D").ToUpperInvariant();
        var upgradeCode = options.PerMachine ? Uuid5(configuredUpgradeCode + ":perMachine") : configuredUpgradeCode;
        var registryKey = (config.Deployment.WhiteLabel ? @"Software\AppWeb\" : @"Software\NetWiv\") + upgradeCode;
        var targetProperty = config.Deployment.WhiteLabel ? "APPWEBTARGET" : "NETWIVTARGET";
        var workProperty = config.Deployment.WhiteLabel ? "APPWEBWORKDIR" : "NETWIVWORKDIR";
        var argumentsProperty = config.Deployment.WhiteLabel ? "AppWebShortcutArguments" : "NetWivShortcutArguments";
        var destination = InstallerDestinationName(product, upgradeCode, 115);
        var shortcutName = options.ShortcutName ?? destination;
        var refs = new StringBuilder();
        var tree = new WixDirectoryNode(string.Empty);
        var machineExecutable = "";
        foreach (var file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(payload, file);
            var id = "F" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative)))[..16];
            var guid = Uuid5($"{upgradeCode}:file:{relative}");
            if (options.PerMachine && relative == binary)
                machineExecutable = $"""
<Component Id="C{id}" Guid="{guid}" Win64="yes"><File Id="{id}" Source="{WixXml(file)}" KeyPath="yes">
  {(options.StartMenu ? AdvertisedShortcut("AppShortcut", "ApplicationProgramsFolder") : "")}
  {(options.Desktop == true ? AdvertisedShortcut("DesktopAppShortcut", "DesktopFolder") : "")}
</File>{(options.StartMenu ? "<RemoveFolder Id=\"RemoveProgramsFolder\" Directory=\"ApplicationProgramsFolder\" On=\"uninstall\" />" : "")}</Component>
""";
            else tree.Add(relative, file, id, guid);
            refs.AppendLine($"<ComponentRef Id=\"C{id}\" />");
        }
        if (options.WorkingDirectory != ".") tree.AddDirectory(options.WorkingDirectory.Replace('\\', Path.DirectorySeparatorChar));
        var components = tree.Render(refs, registryKey, "INSTALLDIR", options.RegistryHive, options.PerMachine);
        components += RenderMsiIntegration(config, upgradeCode, refs, targetProperty);
        var shortcuts = new StringBuilder();
        if (options.StartMenu)
            shortcuts.Append($"<Directory Id=\"ProgramMenuFolder\"><Directory Id=\"ApplicationProgramsFolder\" Name=\"{WixXml(destination)}\">{(options.PerMachine ? "" : Shortcut("StartMenuShortcut", "AppShortcut", true))}</Directory></Directory>");
        if (options.Desktop ?? false)
            shortcuts.Append($"<Directory Id=\"DesktopFolder\">{(options.PerMachine ? "" : Shortcut("DesktopShortcut", "DesktopAppShortcut", false))}</Directory>");
        var workDir = options.WorkingDirectory == "." ? "" : MsiLiteral(options.WorkingDirectory);
        return $"""
<?xml version="1.0" encoding="UTF-8"?>
<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi">
  <Product Id="*" Name="{WixXml(product)}" Language="1033" Codepage="65001" Version="{Version(config)}" Manufacturer="{WixXml(Publisher(config))}" UpgradeCode="{upgradeCode}">
    <Package InstallerVersion="500" Compressed="yes" SummaryCodepage="1252" InstallScope="{(options.PerMachine ? "perMachine" : "perUser")}" />
    <MajorUpgrade Schedule="afterInstallInitialize" DowngradeErrorMessage="A newer version is already installed." />
    <MediaTemplate EmbedCab="yes" />
    <Condition Message="This package has a fixed {(options.PerMachine ? "per-machine" : "current-user")} installation scope.">Installed OR {(options.PerMachine ? "ALLUSERS = 1" : "NOT ALLUSERS")}</Condition>
    {(options.PerMachine ? "" : $"<Property Id=\"WEBVIEW2_USER\"><RegistrySearch Id=\"WebView2User\" Root=\"HKCU\" Key=\"Software\\Microsoft\\EdgeUpdate\\Clients\\{WebView2Client}\" Name=\"pv\" Type=\"raw\" Win64=\"no\" /></Property>")}
    <Property Id="WEBVIEW2_MACHINE"><RegistrySearch Id="WebView2Machine" Root="HKLM" Key="Software\Microsoft\EdgeUpdate\Clients\{WebView2Client}" Name="pv" Type="raw" Win64="no" /></Property>
    <Condition Message="Microsoft Edge WebView2 Runtime{(options.PerMachine ? " installed for all users" : "")} is required. Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and run this installer again.">Installed OR {(options.PerMachine ? "" : "(WEBVIEW2_USER AND WEBVIEW2_USER &lt;&gt; &quot;0.0.0.0&quot;) OR ")}(WEBVIEW2_MACHINE AND WEBVIEW2_MACHINE &lt;&gt; "0.0.0.0")</Condition>
    {(options.Arguments.Length == 0 ? "" : $"<Property Id=\"{argumentsProperty}\" Value=\"{WixXml(options.CommandLine)}\" />")}
    <Property Id="INSTALLDIR" Secure="yes" />
    <Property Id="EXISTINGINSTALLDIR" Secure="yes"><RegistrySearch Id="PreviousInstallPath" Root="{options.RegistryHive}" Key="{WixXml(registryKey)}" Name="InstallLocation" Type="raw" Win64="{(options.PerMachine ? "yes" : "no")}" /></Property>
    <Property Id="ALTERNATEINSTALLDIR" Secure="yes"><RegistrySearch Id="AlternateInstallPath" Root="{options.RegistryHive}" Key="{WixXml((config.Deployment.WhiteLabel ? @"Software\NetWiv\" : @"Software\AppWeb\") + upgradeCode)}" Name="InstallLocation" Type="raw" Win64="{(options.PerMachine ? "yes" : "no")}" /></Property>
    <SetProperty Id="INSTALLDIR" Value="[EXISTINGINSTALLDIR][ALTERNATEINSTALLDIR]" Before="CostInitialize" Sequence="both">NOT INSTALLDIR AND ((EXISTINGINSTALLDIR AND NOT ALTERNATEINSTALLDIR) OR (ALTERNATEINSTALLDIR AND NOT EXISTINGINSTALLDIR))</SetProperty>
    <Condition Message="Conflicting installation locations.">Installed OR NOT EXISTINGINSTALLDIR OR NOT ALTERNATEINSTALLDIR</Condition>
    <SetProperty Id="ARPINSTALLLOCATION" Value="[INSTALLDIR]" After="CostFinalize" Sequence="execute" />
    <SetProperty Id="{targetProperty}" Value="[INSTALLDIR]{WixXml(MsiLiteral(binary))}" After="CostFinalize" Sequence="both" />
    <SetProperty Id="{workProperty}" Value="[INSTALLDIR]{WixXml(workDir)}" After="CostFinalize" Sequence="both" />
    <Directory Id="TARGETDIR" Name="SourceDir">
      <Directory Id="{(options.PerMachine ? "ProgramFiles64Folder" : "LocalAppDataFolder")}"><Directory Id="INSTALLDIR" Name="{WixXml(destination)}">
        {components}{machineExecutable}
        <Component Id="InstallLocation" Guid="{Uuid5(upgradeCode + ":location")}" Win64="{(options.PerMachine ? "yes" : "no")}"><RegistryValue Root="{options.RegistryHive}" Key="{WixXml(registryKey)}" Name="InstallLocation" Type="string" Value="[INSTALLDIR]" KeyPath="yes" /></Component>
      </Directory></Directory>
      {shortcuts}
    </Directory>
    <Feature Id="MainFeature" Title="{WixXml(product)}" Level="1">{refs}<ComponentRef Id="InstallLocation" /></Feature>
    {(options.AllowDirectorySelection ? """
    <Property Id="WIXUI_INSTALLDIR" Value="INSTALLDIR" />
    <UIRef Id="WixUI_InstallDir" />
    <UI>
      <!-- No synthetic license agreement: go straight to directory selection. -->
      <Publish Dialog="WelcomeDlg" Control="Next" Event="NewDialog" Value="InstallDirDlg" Order="2">1</Publish>
      <Publish Dialog="InstallDirDlg" Control="Back" Event="NewDialog" Value="WelcomeDlg" Order="2">1</Publish>
    </UI>
""" : "")}
  </Product>
</Wix>
""";
        // Advertised machine shortcuts use the executable as their key path, avoiding
        // per-user repair keys and ICE38/43/57 violations in an all-users installation.
        string AdvertisedShortcut(string id, string directory) => $"""
<Shortcut Id="{id}" Directory="{directory}" Name="{WixXml(shortcutName)}" Advertise="yes" WorkingDirectory="{workProperty}" {(options.Arguments.Length == 0 ? "" : $"Arguments=\"[{argumentsProperty}]\"")}>{MsiNotificationShortcut(config, directory == "ApplicationProgramsFolder")}</Shortcut>
""";

        string Shortcut(string component, string id, bool startMenu)
        {
            refs.AppendLine($"<ComponentRef Id=\"{component}\" />");
            return $"""
<Component Id="{component}" Guid="{Uuid5(upgradeCode + (startMenu ? ":shortcut" : ":desktop-shortcut"))}" Win64="{(options.PerMachine ? "yes" : "no")}">
  <Shortcut Id="{id}" Name="{WixXml(shortcutName)}" Target="[{targetProperty}]" WorkingDirectory="{workProperty}" {(options.Arguments.Length == 0 ? "" : $"Arguments=\"[{argumentsProperty}]\"")}>{MsiNotificationShortcut(config, startMenu)}</Shortcut>
  {(startMenu ? "<RemoveFolder Id=\"RemoveProgramsFolder\" Directory=\"ApplicationProgramsFolder\" On=\"uninstall\" />" : "")}
  <RegistryValue Root="{options.RegistryHive}" Key="{WixXml(registryKey)}" Name="{component}" Type="integer" Value="1" KeyPath="yes" />
</Component>
""";
        }
    }

    // Display names are not identities: isolate default files and folders across packages.
    private static string InstallerDestinationName(string product, string identity, int limit)
    {
        var suffix = " (" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16] + ")";
        var length = Math.Min(product.Length, limit - suffix.Length);
        if (char.IsHighSurrogate(product[length - 1])) length--;
        return product[..length] + suffix;
    }

    private static void ValidateInstallerName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 115 || value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) || value.EndsWith('.') || value.EndsWith(' '))
            throw new InvalidDataException("Windows installer application names must be portable filenames of at most 115 characters.");
    }

    private static void ValidateWorkingDirectory(string payload, string relative)
    {
        var path = payload;
        foreach (var segment in relative.Split('\\'))
        {
            path = Path.Combine(path, segment);
            if (File.Exists(path))
                throw new InvalidDataException("shortcuts.workingDirectory conflicts with a payload file: " + relative);
        }
    }

    private static string EscapeNsisFilePath(string value) => value.Replace("$", "${U+24}", StringComparison.Ordinal).Replace("\"", "$\\\"", StringComparison.Ordinal);

    // MSI formatted fields interpret brackets; WiX has a separate preprocessing/linking language.
    private static string MsiLiteral(string value) => string.Concat(value.Select(c => c switch { '[' => @"[\[]", ']' => @"[\]]", _ => c.ToString() }));
    // Only escape expressions recognized by WiX v3's linker. Prefix-only matching would
    // add a visible bang to ordinary text such as !(loc.) or $(loc.x).
    [GeneratedRegex(@"[!$]\((?:loc|wix|bind|bindpath)\.[_A-Za-z][0-9A-Za-z_]+(?:\.[_A-Za-z][0-9A-Za-z_.]*)?(?:=.+?)?\)", RegexOptions.Singleline)]
    private static partial Regex WixLinkerExpression();

    private static string WixXml(string value) => Xml(WixLinkerExpression().Replace(value, match => "!" + match.Value)
        .Replace("$", "$$", StringComparison.Ordinal));
}
