using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using NetWiv.Toolchain;

namespace NetWiv.Desktop.Sdk;

public sealed class QuoteUnixNativeLibraries : Microsoft.Build.Utilities.Task
{
    public ITaskItem[] Arguments { get; set; } = [];
    public ITaskItem[] NativeLibraries { get; set; } = [];
    [Output] public ITaskItem[] QuotedArguments { get; private set; } = [];

    public override bool Execute()
    {
        var rewritten = UnixNativeLinkerArguments.Rewrite(Arguments.Select(item => item.ItemSpec).ToArray(), NativeLibraries.Select(item => item.ItemSpec));
        QuotedArguments = Arguments.Select((item, index) =>
        {
            var copy = new TaskItem(item);
            if (!StringComparer.Ordinal.Equals(item.ItemSpec, rewritten[index]))
                copy.ItemSpec = UnixNativeLinkerArguments.EscapeMsBuild(rewritten[index]);
            return (ITaskItem)copy;
        }).ToArray();
        return true;
    }
}
