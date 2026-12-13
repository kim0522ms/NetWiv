using System.Text;

namespace NetWiv.Toolchain;

public static partial class DesktopBundler
{
    // Installers advertise candidates. Windows and the user retain default-handler selection.
    private sealed record IntegrationValue(string Key, string Name, string Value, bool Executable = false);
    private sealed record NsisIntegration(string Preflight, string Install, string Uninstall, int MaximumSuffixLength);

    private static List<IntegrationValue> WindowsIntegrationValues(DesktopConfiguration config)
    {
        var declaration = config.Application.Integration;
        var identity = config.Application.Identifier;
        var capabilities = @"Software\" + identity + @"\Capabilities";
        var result = new List<IntegrationValue>();
        if (declaration.FileAssociations.Length > 0)
        {
            var progId = identity + ".Open";
            var key = @"Software\Classes\" + progId;
            result.Add(new(key, "", Product(config)));
            result.Add(new(key + @"\shell\open\command", "", " \"%1\"", true));
            foreach (var association in declaration.FileAssociations)
            {
                result.Add(new(@"Software\Classes\" + association.Extension + @"\OpenWithProgids", progId, ""));
                result.Add(new(capabilities + @"\FileAssociations", association.Extension, progId));
            }
        }
        foreach (var protocol in declaration.Protocols)
        {
            var progId = identity + ".Protocol." + protocol;
            var key = @"Software\Classes\" + progId;
            result.Add(new(key, "", "URL:" + Product(config)));
            result.Add(new(key, "URL Protocol", ""));
            result.Add(new(key + @"\shell\open\command", "", " \"%1\"", true));
            result.Add(new(capabilities + @"\URLAssociations", protocol, progId));
        }
        if (declaration.FileAssociations.Length > 0 || declaration.Protocols.Length > 0)
        {
            result.Add(new(capabilities, "ApplicationName", Product(config)));
            result.Add(new(capabilities, "ApplicationDescription", config.Application.Description ?? Product(config)));
            result.Add(new(@"Software\RegisteredApplications", identity, capabilities));
        }
        if (declaration.Autostart is not null)
            result.Add(new(@"Software\Microsoft\Windows\CurrentVersion\Run", identity,
                string.Concat(declaration.Autostart.Arguments.Select(argument => " " + WindowsDeployment.QuoteArgument(argument))), true));
        return result;
    }

    private static NsisIntegration RenderNsisIntegration(DesktopConfiguration config, string binary)
    {
        var values = WindowsIntegrationValues(config);
        if (values.Count == 0) return new("", "", "", 0);
        var hive = config.Deployment.Windows.RegistryHive;
        var receipt = @"Software\" + config.Application.Identifier + @"\InstallerIntegration";
        var owner = new IntegrationValue(receipt, "OwnerExecutable", "", true);
        var all = new[] { owner }.Concat(values).ToArray();
        var preflight = new StringBuilder();
        var install = new StringBuilder();
        var removal = new StringBuilder();
        // An equal value without our receipt is still another owner's registration.
        for (var index = 0; index < all.Length; index++)
        {
            var value = all[index];
            preflight.AppendLine($"  StrCpy $1 0\nintegration_probe_{index}:\n  ClearErrors\n  EnumRegValue $0 {hive} \"{EscapeNsis(value.Key)}\" $1\n  IfErrors integration_available_{index}\n  StrCmp $0 \"{EscapeNsis(value.Name)}\" integration_conflict\n  IntOp $1 $1 + 1\n  Goto integration_probe_{index}\nintegration_available_{index}:");
            install.AppendLine($"  ClearErrors\n  WriteRegStr {hive} \"{EscapeNsis(value.Key)}\" \"{EscapeNsis(value.Name)}\" \"{Value(value)}\"\n  IfErrors integration_write_failed");
        }
        preflight.AppendLine("  Goto integration_preflight_done\nintegration_conflict:\n  SetErrorLevel 2\n  Abort \"An application integration registry value is already owned.\"\nintegration_preflight_done:");
        removal.AppendLine($"  ClearErrors\n  ReadRegStr $0 {hive} \"{EscapeNsis(owner.Key)}\" \"{owner.Name}\"\n  IfErrors integration_remove_done\n  StrCmpS $0 \"{Value(owner)}\" 0 integration_remove_done");
        // Delete individual values only while they still equal what this package wrote.
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            removal.AppendLine($"  ClearErrors\n  ReadRegStr $0 {hive} \"{EscapeNsis(value.Key)}\" \"{EscapeNsis(value.Name)}\"\n  IfErrors integration_preserve_{index}\n  StrCmpS $0 \"{Value(value)}\" 0 integration_preserve_{index}\n  DeleteRegValue {hive} \"{EscapeNsis(value.Key)}\" \"{EscapeNsis(value.Name)}\"\nintegration_preserve_{index}:");
        }
        removal.AppendLine($"  DeleteRegValue {hive} \"{EscapeNsis(owner.Key)}\" \"{owner.Name}\"");
        // /ifempty preserves foreign values and subkeys, including shared association keys.
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedRoots = new[] { receipt, @"Software\" + config.Application.Identifier + @"\Capabilities", @"Software\Classes\" + config.Application.Identifier + ".Open" }
            .Concat(config.Application.Integration.Protocols.Select(protocol => @"Software\Classes\" + config.Application.Identifier + ".Protocol." + protocol)).ToArray();
        foreach (var value in all)
        {
            var root = ownedRoots.FirstOrDefault(root => value.Key.Equals(root, StringComparison.OrdinalIgnoreCase) || value.Key.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));
            if (root is null) continue;
            var key = value.Key;
            while (true)
            {
                keys.Add(key);
                if (key.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
                key = key[..key.LastIndexOf('\\')];
            }
        }
        foreach (var key in keys.OrderByDescending(key => key.Length))
            removal.AppendLine($"  DeleteRegKey /ifempty {hive} \"{EscapeNsis(key)}\"");
        removal.AppendLine("integration_remove_done:");
        install.AppendLine("  Goto integration_install_done\nintegration_write_failed:");
        install.Append(removal);
        install.AppendLine("  SetErrorLevel 2\n  Abort \"Could not write application integration registry values.\"\nintegration_install_done:");
        return new(preflight.ToString(), install.ToString(), removal.ToString(),
            binary.Length + values.Where(value => value.Executable).Select(value => value.Value.Length).DefaultIfEmpty().Max() + 3);

        string Value(IntegrationValue value) => value.Executable
            ? "$\\\"$INSTDIR\\" + EscapeNsis(binary) + "$\\\"" + EscapeNsis(value.Value)
            : EscapeNsis(value.Value);
    }

    private static string RenderMsiIntegration(DesktopConfiguration config, string upgradeCode, StringBuilder refs, string targetProperty)
    {
        var values = WindowsIntegrationValues(config);
        var result = new StringBuilder();
        // Native MSI components own individual values. Repair/removal uses Windows Installer
        // ownership, not a compare-before-delete receipt; it can replace later value edits.
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            var component = "Integration" + index;
            refs.AppendLine($"<ComponentRef Id=\"{component}\" />");
            var renderedValue = value.Executable ? $"\"[{targetProperty}]\"" + MsiLiteral(value.Value) : MsiLiteral(value.Value);
            result.AppendLine($"<Component Id=\"{component}\" Guid=\"{Uuid5(upgradeCode + ":integration:" + value.Key + ":" + value.Name)}\" Win64=\"yes\"><RegistryValue Root=\"{config.Deployment.Windows.RegistryHive}\" Key=\"{WixXml(value.Key)}\"{(value.Name.Length == 0 ? "" : " Name=\"" + WixXml(value.Name) + "\"")} Type=\"string\" Value=\"{WixXml(renderedValue)}\" KeyPath=\"yes\" /></Component>");
        }
        return result.ToString();
    }
}
