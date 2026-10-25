using NetWiv.Desktop.Integration;

internal static class WindowsNotificationShortcutTests
{
    internal static void Run(string root)
    {
        var declaration = new AppIntegrationDeclaration(["netwiv-notification-fixture"], autostartArguments: ["--startup"])
            { WindowsNotificationShortcut = true };
        var locations = new IntegrationLocations(Path.Combine(root, "data"), Path.Combine(root, "config"), root)
            { WindowsProgramsDirectory = Path.Combine(root, "owned programs") };
        if (!OperatingSystem.IsWindows())
        {
            var unavailable = new DesktopAppIdentity("org.netwiv.notificationfixture", "Notification fixture", Path.Combine(root, "fixture"));
            Throws<PlatformNotSupportedException>(() => RegistrationPlans.Create(unavailable, declaration, IntegrationPlatform.Linux, locations));
            return;
        }
        var executable = Path.Combine(root, "notification fixture.exe");
        File.WriteAllText(executable, "Synthetic shortcut target; never launched.");
        var identity = new DesktopAppIdentity("org.netwiv.notificationfixture", "Notification fixture", executable,
            ["--fixture", "quote\"inside", "trailing\\"]);
        var plan = RegistrationPlans.Create(identity, declaration, IntegrationPlatform.Windows, locations, () => { });
        Assert(!Directory.Exists(locations.WindowsProgramsDirectory), "Rendering must not write the shortcut or its directory.");
        var shortcut = plan.Artifacts.Single(artifact => artifact.Address.StartsWith("file:", StringComparison.Ordinal));
        Assert(shortcut.Address == "file:" + Path.Combine(locations.WindowsProgramsDirectory!, identity.Identifier + ".lnk"), "Stable owned shortcut name.");
        var properties = WindowsNotificationShortcut.Read(shortcut.Content);
        Assert(properties.Target == executable && properties.Description == identity.DisplayName && properties.ApplicationId == identity.Identifier,
            "Native ShellLink target, description and real AUMID readback.");
        Assert(properties.Arguments == string.Join(' ', identity.FixedArguments.Select(RegistrationPlans.QuoteWindows)), "Literal fixed-argument quoting.");
        var registryPrefix = @"Software\NetWiv.NotificationFixture." + Guid.NewGuid().ToString("N");
        var store = new UserRegistrationStore(Path.Combine(root, "notification-state"), registryPrefix);
        var registration = new AppRegistration(store);
        try
        {
            registration.Apply(plan);
            registration.Apply(plan);
            Assert(registration.IsApplied(plan), "Repeated prepared plan application.");
            Assert(WindowsNotificationShortcut.Read(store.Read(shortcut.Address)!).ApplicationId == identity.Identifier, "Installed owned artifact readback.");
            Assert(plan.Artifacts.Any(artifact => artifact.Address.Contains("CurrentVersion\\Run", StringComparison.Ordinal)), "Combined plan retains autostart.");
            var changedIdentity = new DesktopAppIdentity(identity.Identifier, "Renamed notification fixture", executable, identity.FixedArguments);
            var changed = RegistrationPlans.Create(changedIdentity, declaration, IntegrationPlatform.Windows, locations, () => { });
            registration.Apply(changed);
            Assert(registration.IsApplied(changed), "Owned update commits shortcut and existing registration artifacts together.");
            Assert(WindowsNotificationShortcut.Read(store.Read(shortcut.Address)!).Description == changedIdentity.DisplayName, "Owned description update.");
            var owned = store.Read(shortcut.Address)!;
            store.Write(shortcut.Address, "external-change"u8.ToArray());
            Throws<IOException>(() => registration.Remove(changed));
            Throws<IOException>(() => registration.Apply(plan));
            Assert(store.Read(shortcut.Address)!.AsSpan().SequenceEqual("external-change"u8), "External shortcut preserved.");
            store.Write(shortcut.Address, owned);
            registration.Remove(changed);
            Assert(store.Read(shortcut.Address) is null && !registration.IsApplied(changed), "Owned shortcut and combined registry artifacts removed.");
            store.Write(shortcut.Address, "preexisting-shortcut"u8.ToArray());
            Throws<IOException>(() => registration.Apply(plan));
            Assert(store.Read(shortcut.Address)!.AsSpan().SequenceEqual("preexisting-shortcut"u8), "Foreign collision preserved without a receipt.");
            store.Delete(shortcut.Address);
            var longIdentity = new DesktopAppIdentity("org." + new string('a', 125), "Long identity", executable);
            Throws<ArgumentException>(() => RegistrationPlans.Create(longIdentity, declaration, IntegrationPlatform.Windows, locations));
            Throws<ArgumentException>(() => RegistrationPlans.Create(identity, declaration, IntegrationPlatform.Windows,
                locations with { WindowsProgramsDirectory = "relative" }));
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        }
        finally
        {
            using var registry = Microsoft.Win32.Registry.CurrentUser;
            registry.DeleteSubKeyTree(registryPrefix, throwOnMissingSubKey: false);
        }
    }
    private static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
