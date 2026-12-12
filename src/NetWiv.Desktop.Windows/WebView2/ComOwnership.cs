using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

internal static class ComOwnership
{
    internal static void Release(object? value)
    {
        if (value is not ComObject wrapper) return;
        // All imported owners use UniqueComInterfaceMarshaller. .NET 8 FinalRelease
        // releases the native instance but does not suppress its finalizer, which
        // would release the same pointer again on the finalizer thread.
        // https://github.com/dotnet/runtime/blob/v8.0.22/src/libraries/System.Runtime.InteropServices/src/System/Runtime/InteropServices/Marshalling/ComObject.cs
        GC.SuppressFinalize(wrapper);
        wrapper.FinalRelease();
    }
}
