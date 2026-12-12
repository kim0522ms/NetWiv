// Adapted from NetWiv.Cli's managed WiX directory renderer.
using System.Security.Cryptography;
using System.Text;
namespace NetWiv.Toolchain;
public static partial class DesktopBundler
{
    private sealed class WixDirectoryNode(string relativePath)
    {
        private readonly SortedDictionary<string, WixDirectoryNode> _children = new(StringComparer.Ordinal);
        private readonly List<(string Source, string Id, string Guid)> _files = [];

        public void Add(string relative, string source, string id, string guid)
        {
            var directory = Path.GetDirectoryName(relative);
            var owner = string.IsNullOrEmpty(directory) ? this : AddDirectory(directory);
            owner._files.Add((source, id, guid));
        }

        public WixDirectoryNode AddDirectory(string relative)
        {
            var owner = this;
            foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!owner._children.TryGetValue(part, out var child)) owner._children[part] = child = new WixDirectoryNode(Path.Combine(owner.RelativePath, part));
                owner = child;
            }
            return owner;
        }

        public string Render(StringBuilder refs, string registryKey, string directoryId, string hive, bool perMachine)
        {
            var result = new StringBuilder();
            foreach (var file in _files.OrderBy(file => file.Source, StringComparer.Ordinal))
            {
                result.Append($"<Component Id=\"C{file.Id}\" Guid=\"{file.Guid}\" Win64=\"{(perMachine ? "yes" : "no")}\"><File Id=\"{file.Id}\" Source=\"{WixXml(file.Source)}\" /><RegistryValue Root=\"{hive}\" Key=\"{Xml(registryKey)}\" Name=\"{file.Id}\" Type=\"integer\" Value=\"1\" KeyPath=\"yes\" /></Component>");
            }
            var cleanupId = "X" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RelativePath)))[..16];
            refs.AppendLine($"<ComponentRef Id=\"C{cleanupId}\" />");
            result.Append($"<Component Id=\"C{cleanupId}\" Guid=\"{Uuid5(registryKey + ":cleanup:" + RelativePath)}\" Win64=\"{(perMachine ? "yes" : "no")}\"><CreateFolder /><RemoveFolder Id=\"R{cleanupId}\" Directory=\"{directoryId}\" On=\"uninstall\" /><RegistryValue Root=\"{hive}\" Key=\"{Xml(registryKey)}\" Name=\"{cleanupId}\" Type=\"integer\" Value=\"1\" KeyPath=\"yes\" /></Component>");
            foreach (var child in _children)
            {
                var id = "D" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(child.Value.RelativePath)))[..16];
                result.Append($"<Directory Id=\"{id}\" Name=\"{WixXml(child.Key)}\">{child.Value.Render(refs, registryKey, id, hive, perMachine)}</Directory>");
            }
            return result.ToString();
        }

        private string RelativePath { get; } = relativePath;
    }
}
