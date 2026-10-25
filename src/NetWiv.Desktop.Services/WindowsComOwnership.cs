using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Services;

internal static class WindowsComOwnership
{
    // All callers own UniqueComInterfaceMarshaller wrappers. .NET 8 FinalRelease
    // does not suppress ComObject's later finalizer, which would release twice.
    internal static void Release(object? value)
    {
        if (value is not ComObject wrapper) return;
        GC.SuppressFinalize(wrapper);
        wrapper.FinalRelease();
    }
}
