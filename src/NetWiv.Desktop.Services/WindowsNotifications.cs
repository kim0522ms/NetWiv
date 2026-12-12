using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Xml;

namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    /// <summary>Submits a toast using the caller's registered AUMID. Submission does not prove visible delivery.</summary>
    public ValueTask<NotificationReceipt> SendNotificationAsync(NotificationOptions notification, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return dispatcher.InvokeAsync(() => { VerifyAccess(); return WindowsNotifications.Send(notification); }, beforeAdmission);
    }
}

internal static partial class WindowsNotifications
{
    internal static NotificationReceipt Send(NotificationOptions notification)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.ApplicationId);
        ArgumentNullException.ThrowIfNull(notification.Title);
        ArgumentNullException.ThrowIfNull(notification.Body);
        if (notification.ApplicationId.Length > 128 || notification.ApplicationId.Any(char.IsWhiteSpace) || notification.ApplicationId.Contains('\0'))
            throw new ArgumentException("A Windows notification needs the caller's registered AUMID (at most 128 characters, no whitespace).");
        IToastManagerStatics? manager = null;
        IToastNotifier? notifier = null;
        using var toast = Prepare(notification);
        try
        {
            using var managerName = new HString("Windows.UI.Notifications.ToastNotificationManager");
            var managerId = new Guid("50AC103F-D235-4598-BBEF-98FE4D1A3AD4");
            Marshal.ThrowExceptionForHR(GetManager(managerName.Value, in managerId, out manager));
            using var identity = new HString(notification.ApplicationId);
            Marshal.ThrowExceptionForHR(manager.CreateToastNotifierWithId(identity.Value, out notifier));
            Marshal.ThrowExceptionForHR(notifier.GetSetting(out var setting));
            if (setting != 0) throw new UnauthorizedAccessException("Windows notification permission is disabled (setting " + setting + ").");
            Marshal.ThrowExceptionForHR(notifier.Show(toast.Value));
            return new NotificationReceipt(Guid.NewGuid().ToString("N"));
        }
        finally
        {
            Release(notifier); Release(manager);
        }
    }

    internal static PreparedToast Prepare(NotificationOptions notification)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var initialization = RoInitialize(1);
        var initialized = initialization >= 0;
        if (!initialized && initialization != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(initialization);
        IToastFactory? factory = null;
        IXmlDocument? document = null;
        nint toast = 0;
        var transferred = false;
        try
        {
            using var xmlClass = new HString("Windows.Data.Xml.Dom.XmlDocument");
            Marshal.ThrowExceptionForHR(RoActivateInstance(xmlClass.Value, out document));
            using var xml = new HString(BuildXml(notification));
            Marshal.ThrowExceptionForHR(((IXmlDocumentIo)document).LoadXml(xml.Value));
            using var toastClass = new HString("Windows.UI.Notifications.ToastNotification");
            var factoryId = new Guid("04124B20-82C6-4229-B109-FD9ED4662B53");
            Marshal.ThrowExceptionForHR(GetFactory(toastClass.Value, in factoryId, out factory));
            Marshal.ThrowExceptionForHR(factory.CreateToastNotification(document, out toast));
            var prepared = new PreparedToast(toast, initialized);
            transferred = true;
            return prepared;
        }
        catch { if (toast != 0) Marshal.Release(toast); throw; }
        finally
        {
            Release(document); Release(factory);
            if (!transferred && initialized) RoUninitialize();
        }
    }

    internal sealed class PreparedToast(nint value, bool initialized) : IDisposable
    {
        private nint owned = value;
        internal nint Value => owned;
        public void Dispose()
        {
            var pointer = Interlocked.Exchange(ref owned, 0);
            if (pointer == 0) return;
            Marshal.Release(pointer);
            if (initialized) RoUninitialize();
        }
    }

    internal static string BuildXml(NotificationOptions notification)
    {
        notification.Validate();
        if (notification.Icon is not null || notification.IconName is not null)
            throw new PlatformNotSupportedException("Custom notification icons are supported only by the Linux adapter.");
        if (notification.ForegroundPresentation != NotificationForegroundPresentation.Banner)
            throw new PlatformNotSupportedException("Foreground notification presentation policy is supported only on macOS.");
        var sound = notification.Sound == NotificationSound.Named ? SoundSource(notification.SoundName!) : null;
        var content = new StringBuilder();
        using var writer = XmlWriter.Create(content, new XmlWriterSettings { OmitXmlDeclaration = true });
        writer.WriteStartElement("toast"); writer.WriteStartElement("visual"); writer.WriteStartElement("binding");
        writer.WriteAttributeString("template", "ToastGeneric");
        writer.WriteElementString("text", notification.Title); writer.WriteElementString("text", notification.Body);
        writer.WriteEndElement(); writer.WriteEndElement();
        if (notification.Sound != NotificationSound.Default)
        {
            writer.WriteStartElement("audio");
            if (notification.Sound == NotificationSound.Silent) writer.WriteAttributeString("silent", "true");
            else { writer.WriteAttributeString("src", sound); writer.WriteAttributeString("loop", "false"); }
            writer.WriteEndElement();
        }
        writer.WriteEndElement(); writer.Flush();
        return content.ToString();
    }
    private static string SoundSource(string name)
    {
        // Pinned Windows sound tokens and their documented native-event forms.
        var token = name.StartsWith("Notification.", StringComparison.Ordinal) ? name[13..] : name;
        if (token is "Default" or "IM" or "Mail" or "Reminder" or "SMS") return "ms-winsoundevent:Notification." + token;
        var looping = token.StartsWith("Looping.", StringComparison.Ordinal) ? token[8..] : token;
        if (looping is "Alarm" or "Call" || Enumerable.Range(2, 9).Any(index => looping == "Alarm" + index || looping == "Call" + index))
            return "ms-winsoundevent:Notification.Looping." + looping;
        throw new NotSupportedException("The named Windows notification sound is not a supported system event.");
    }
    private static void Release(object? value) => WindowsComOwnership.Release(value);
    private sealed class HString : IDisposable
    {
        internal nint Value { get; }
        internal HString(string text) { Marshal.ThrowExceptionForHR(WindowsCreateString(text, (uint)text.Length, out var value)); Value = value; }
        public void Dispose() => WindowsDeleteString(Value);
    }
    [LibraryImport("combase")] private static partial int RoInitialize(uint type);
    [LibraryImport("combase")] private static partial void RoUninitialize();
    [LibraryImport("combase", EntryPoint = "RoGetActivationFactory")] private static partial int GetManager(nint name, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IToastManagerStatics>))] out IToastManagerStatics manager);
    [LibraryImport("combase", EntryPoint = "RoGetActivationFactory")] private static partial int GetFactory(nint name, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IToastFactory>))] out IToastFactory factory);
    [LibraryImport("combase")] private static partial int RoActivateInstance(nint name,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IXmlDocument>))] out IXmlDocument document);
    [LibraryImport("combase", StringMarshalling = StringMarshalling.Utf16)] private static partial int WindowsCreateString(string text, uint length, out nint value);
    [LibraryImport("combase")] private static partial int WindowsDeleteString(nint value);
}

[GeneratedComInterface, Guid("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90")]
internal partial interface IWinRtInspectable
{
    [PreserveSig] int GetIids(out uint count, out nint ids);
    [PreserveSig] int GetRuntimeClassName(out nint name);
    [PreserveSig] int GetTrustLevel(out int level);
}
[GeneratedComInterface, Guid("50AC103F-D235-4598-BBEF-98FE4D1A3AD4")]
internal partial interface IToastManagerStatics : IWinRtInspectable
{
    [PreserveSig] int CreateToastNotifier(out nint notifier);
    [PreserveSig] int CreateToastNotifierWithId(nint applicationId, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IToastNotifier>))] out IToastNotifier notifier);
    [PreserveSig] int GetTemplateContent(int template, out nint document);
}
[GeneratedComInterface, Guid("75927B93-03F3-41EC-91D3-6E5BAC1B38E7")]
internal partial interface IToastNotifier : IWinRtInspectable
{
    [PreserveSig] int Show(nint notification);
    [PreserveSig] int Hide(nint notification);
    [PreserveSig] int GetSetting(out int setting);
}
[GeneratedComInterface, Guid("04124B20-82C6-4229-B109-FD9ED4662B53")]
internal partial interface IToastFactory : IWinRtInspectable
{
    [PreserveSig] int CreateToastNotification(IXmlDocument document, out nint notification);
}
[GeneratedComInterface, Guid("F7F3A506-1E87-42D6-BCFB-B8C809FA5494")]
internal partial interface IXmlDocument : IWinRtInspectable { }
[GeneratedComInterface, Guid("6CD0E74E-EE65-4489-9EBF-CA43E87BA637")]
internal partial interface IXmlDocumentIo : IWinRtInspectable
{
    [PreserveSig] int LoadXml(nint xml);
    [PreserveSig] int LoadXmlWithSettings(nint xml, nint settings);
}
