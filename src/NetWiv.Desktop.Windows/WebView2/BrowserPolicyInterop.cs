using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

// Slots and interface IDs from the pinned WebView2 SDK. Autofill is profile-shared.
[GeneratedComInterface, Guid("fdb5ab74-af33-4854-84f0-0a631deb5eba")]
internal partial interface ISettings3 : ISettings2
{
    [PreserveSig] int GetBrowserAcceleratorKeysEnabled(out int value);
    [PreserveSig] int SetBrowserAcceleratorKeysEnabled(int value);
}

[GeneratedComInterface, Guid("cb56846c-4168-4d53-b04f-03b6d6796ff2")]
internal partial interface ISettings4 : ISettings3
{
    [PreserveSig] int GetPasswordAutosaveEnabled(out int value);
    [PreserveSig] int SetPasswordAutosaveEnabled(int value);
    [PreserveSig] int GetGeneralAutofillEnabled(out int value);
    [PreserveSig] int SetGeneralAutofillEnabled(int value);
}
