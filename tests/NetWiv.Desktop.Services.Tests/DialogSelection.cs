using System.Runtime.InteropServices;

/// <summary>UI Automation confined to the fixture dialog's owned shell view.</summary>
internal static unsafe partial class DialogSelection
{
    internal static Task SelectFolders(nint view) => Task.Run(() =>
    {
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
        nint automation = 0, root = 0, condition = 0, elements = 0;
        try
        {
            var clsid = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
            var iid = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
            Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, 0, 1, in iid, out automation));
            // Prefix slots follow the installed SDK's UIAutomationClient.h.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Table(automation)[6])(automation, view, &root));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Table(automation)[21])(automation, &condition));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)Table(root)[6])(root, 4, condition, &elements));
            var length = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int*, int>)Table(elements)[3])(elements, &length));
            var selected = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < length; index++)
            {
                nint element = 0, name = 0, pattern = 0;
                try
                {
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Table(elements)[4])(elements, index, &element));
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Table(element)[23])(element, &name));
                    var text = name == 0 ? "" : Marshal.PtrToStringBSTR(name);
                    if (text is not ("first folder" or "second folder") || selected.Contains(text)) continue;
                    var patternId = new Guid("a8efa66a-0fda-421a-9194-38021f3578ea");
                    if (((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)Table(element)[14])(element, 10010, &patternId, &pattern) < 0 || pattern == 0) continue;
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int>)Table(pattern)[selected.Count == 0 ? 3 : 4])(pattern));
                    selected.Add(text);
                }
                finally
                {
                    if (name != 0) Marshal.FreeBSTR(name);
                    Release(pattern); Release(element);
                }
            }
            Check.That(selected.Count == 2, "The owned shell view must expose both synthetic folders through SelectionItem.");
        }
        finally { Release(elements); Release(condition); Release(root); Release(automation); CoUninitialize(); }
    });

    private static nint* Table(nint value) => *(nint**)value;
    private static void Release(nint value) { if (value != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Table(value)[2])(value); }
    [LibraryImport("ole32")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32")] private static partial void CoUninitialize();
    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);
}
