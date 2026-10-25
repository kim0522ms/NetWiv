using System.Xml.Linq;
using NetWiv.Desktop.Services;

internal static class NotificationTests
{
    internal static void Run()
    {
        var request = new NotificationOptions { ApplicationId = "org.netwiv.synthetic", Title = "Synthetic title", Body = "Synthetic body" };
        Check.That(XDocument.Parse(WindowsNotifications.BuildXml(request)).Descendants("audio").Count() == 0,
            "Default sound must leave the native Windows system policy in control.");
        var muted = XDocument.Parse(WindowsNotifications.BuildXml(request with { Sound = NotificationSound.Silent })).Descendants("audio").Single();
        Check.That((string?)muted.Attribute("silent") == "true" && muted.Attribute("src") is null, "Silent sound must request native toast suppression.");
        foreach (var token in new[] { "Default", "IM", "Mail", "Reminder", "SMS", "Alarm", "Alarm10", "Call", "Call10", "Notification.Mail", "Notification.Looping.Alarm2" })
        {
            var audio = XDocument.Parse(WindowsNotifications.BuildXml(request with { Sound = NotificationSound.Named, SoundName = token })).Descendants("audio").Single();
            Check.That(((string?)audio.Attribute("src"))?.StartsWith("ms-winsoundevent:Notification.", StringComparison.Ordinal) == true &&
                (string?)audio.Attribute("loop") == "false", "A supported named token must map to a native Windows event played once.");
        }
        var canonical = XDocument.Parse(WindowsNotifications.BuildXml(request with { Sound = NotificationSound.Named, SoundName = "Notification.Mail" }));
        Check.That((string?)canonical.Descendants("audio").Single().Attribute("src") == "ms-winsoundevent:Notification.Mail", "Canonical event tokens must preserve the requested sound.");
        Check.Throws<NotSupportedException>(() => WindowsNotifications.BuildXml(request with { Sound = NotificationSound.Named, SoundName = "unknown-event" }));
        Check.Throws<ArgumentException>(() => (request with { Sound = NotificationSound.Named }).Validate());
        Check.Throws<ArgumentException>(() => (request with { SoundName = "Mail" }).Validate());
        Check.Throws<ArgumentException>(() => (request with { Sound = NotificationSound.Named, SoundName = "file:///fixture.wav" }).Validate());
        Check.Throws<ArgumentException>(() => (request with { Sound = NotificationSound.Named, SoundName = new string('a', 129) }).Validate());
        Check.Throws<ArgumentOutOfRangeException>(() => (request with { Sound = (NotificationSound)99 }).Validate());
        Check.Throws<ArgumentOutOfRangeException>(() => (request with { ForegroundPresentation = (NotificationForegroundPresentation)99 }).Validate());
        var image = new PixelBuffer(1, 1, new byte[] { 1, 2, 3, 4 });
        Check.Throws<ArgumentException>(() => (request with { IconName = "fixture-icon", Icon = image }).Validate());
        Check.Throws<ArgumentException>(() => (request with { IconName = "../fixture.png" }).Validate());
        Check.Throws<ArgumentException>(() => (request with { Icon = new PixelBuffer(257, 1, new byte[257 * 4]) }).Validate());
        Check.Throws<PlatformNotSupportedException>(() => WindowsNotifications.BuildXml(request with { Icon = image }));
        Check.Throws<PlatformNotSupportedException>(() => WindowsNotifications.BuildXml(request with { ForegroundPresentation = NotificationForegroundPresentation.Silent }));
        Check.Throws<PlatformNotSupportedException>(() => LinuxNotificationPayload.Build(request with { ForegroundPresentation = NotificationForegroundPresentation.Silent }));
    }
}
