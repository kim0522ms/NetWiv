using System.Text.Json;
using NetWiv.Toolchain;

internal static class PermissionCommandTests
{
    internal static int Run()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("permission authoring emits explicit validated grants and static application code", Authoring),
            ("permission documents reject malformed duplicate and unknown fields", Documents),
            ("permission origins reject wildcard credentials paths queries and fragments", Origins),
            ("permission check preserves exact IDs origins ports IDN and deny precedence", Decisions),
            ("permission inspection checks generated endpoint catalogs without granting access", Catalogs)
        };
        foreach (var test in tests) { test.Run(); Console.WriteLine("PASS " + test.Name); }
        return tests.Length;
    }

    private static void Authoring()
    {
        var policy = PermissionCommands.Author("settings.theme", "allow");
        using var json = JsonDocument.Parse(policy);
        var rule = json.RootElement.GetProperty("rules")[0];
        Check(json.RootElement.GetProperty("schemaVersion").GetInt32() == 1 && rule.GetProperty("endpoint").GetString() == "settings.theme"
            && rule.GetProperty("origin").GetString() == "local" && rule.GetProperty("effect").GetString() == "allow");
        var source = PermissionCommands.Compile(policy);
        Check(source.Contains("permissions.AllowLocal(\"settings.theme\");", StringComparison.Ordinal)
            && source.Contains("ApplicationPermissions.Apply(builder.Permissions)", StringComparison.Ordinal));
        Check(PermissionCommands.Inspect(policy).Contains("not loaded automatically", StringComparison.Ordinal));
        Check(PermissionCommands.Compile(PermissionCommands.Author("quoted\"endpoint\\name", "deny", "https://example.invalid:444/"))
            .Contains("permissions.DenyOrigin(", StringComparison.Ordinal));
        Reject(() => PermissionCommands.Author("*", "allow"));
        Reject(() => PermissionCommands.Author("settings.*", "deny"));
        Reject(() => PermissionCommands.Author("settings.?", "allow"));
        Reject(() => PermissionCommands.Author("", "allow"));
        Reject(() => PermissionCommands.Author("settings\nsecret", "allow"));
        Reject(() => PermissionCommands.Author(new string('x', 257), "allow"));
        Reject(() => PermissionCommands.Author("settings.theme", "ALLOW"));
    }

    private static void Documents()
    {
        foreach (var json in new[]
        {
            "{", "[]", "null", "{}", "{\"schemaVersion\":2,\"rules\":[]}",
            "{\"schemaVersion\":\"1\",\"rules\":[]}", "{\"schemaVersion\":1,\"rules\":null}",
            "{\"schemaVersion\":1,\"rules\":[],\"unknown\":true}",
            "{\"schemaVersion\":1,\"schemaVersion\":1,\"rules\":[]}",
            "{\"schemaVersion\":1,\"rules\":[null]}",
            "{\"schemaVersion\":1,\"rules\":[{\"endpoint\":\"x\",\"effect\":\"allow\"}]}",
            "{\"schemaVersion\":1,\"rules\":[{\"endpoint\":\"x\",\"endpoint\":\"y\",\"effect\":\"allow\",\"origin\":\"local\"}]}",
            "{\"schemaVersion\":1,\"rules\":[{\"endpoint\":\"x\",\"effect\":\"allow\",\"origin\":\"local\",\"windows\":[\"*\"]}]}"
        }) Reject(() => PermissionCommands.Inspect(json));
        Reject(() => PermissionCommands.Inspect(new string(' ', 1024 * 1024 + 1)));
        Check(!Allowed("{\"schemaVersion\":1,\"rules\":[]}", "x", "https://app.invalid/", "https://app.invalid/"));
    }

    private static void Origins()
    {
        foreach (var origin in new[]
        {
            "*", "https://*.invalid/", "https://user:password@example.invalid/", "https://example.invalid/path",
            "https://example.invalid/?query", "https://example.invalid/#fragment", "data:text/html,test", "relative/path", "", "https://example.invalid/\n"
        }) Reject(() => PermissionCommands.Author("x", "allow", origin));
        // The runtime permits exact custom hierarchical origins as well as HTTP(S).
        Check(Allowed(PermissionCommands.Author("x", "allow", "netwiv://app/"), "x", "netwiv://app/", "https://local.invalid/"));
    }

    private static void Decisions()
    {
        const string policy = """
            {"schemaVersion":1,"rules":[
              {"endpoint":"x","effect":"allow","origin":"local"},
              {"endpoint":"x","effect":"deny","origin":"https://APP.invalid:443/"},
              {"endpoint":"x","effect":"allow","origin":"https://app.invalid/"},
              {"endpoint":"remote","effect":"allow","origin":"https://xn--bcher-kva.example:444/"}
            ]}
            """;
        using var decision = JsonDocument.Parse(PermissionCommands.Check(policy, "x", "https://app.invalid/", "https://app.invalid/"));
        Check(!decision.RootElement.GetProperty("allowed").GetBoolean()
            && decision.RootElement.GetProperty("reason").GetString() == "explicit-deny"
            && decision.RootElement.GetProperty("matchingRules").GetArrayLength() == 3);
        Check(!Allowed(policy, "X", "https://app.invalid/", "https://app.invalid/"));
        Check(Allowed(policy, "x", "https://different.invalid/", "https://different.invalid/"));
        Check(!Allowed(policy, "x", "https://remote.invalid/", "https://different.invalid/"));
        Check(Allowed(policy, "remote", "https://bücher.example:444/", "https://different.invalid/"));
        Check(!Allowed(policy, "remote", "https://bücher.example/", "https://different.invalid/"));
        Check(!Allowed(policy, "remote", "http://bücher.example:444/", "https://different.invalid/"));
    }

    private static void Catalogs()
    {
        var policy = PermissionCommands.Author("x", "allow");
        const string catalog = """
            {"version":1,"integer64":"decimal-string","endpoints":[{"id":"x","kind":"upload","arguments":{"type":"object"},"result":{"type":"boolean"}}],"definitions":{}}
            """;
        Check(PermissionCommands.Inspect(policy, catalog).Contains("Endpoint catalog: checked.", StringComparison.Ordinal));
        Check(PermissionCommands.Compile(policy, catalog).Contains("AllowLocal", StringComparison.Ordinal));
        foreach (var kind in new[] { "uploadStream", "uploadBinary" })
            Check(PermissionCommands.Inspect(policy, catalog.Replace("upload", kind, StringComparison.Ordinal))
                .Contains("Endpoint catalog: checked.", StringComparison.Ordinal));
        Reject(() => PermissionCommands.Inspect(PermissionCommands.Author("unknown", "allow"), catalog));
        foreach (var invalid in new[]
        {
            "null", "{\"version\":1,\"endpoints\":null}", "{\"version\":2,\"endpoints\":[]}",
            "{\"version\":1,\"version\":1,\"endpoints\":[]}",
            "{\"version\":1,\"endpoints\":[{\"id\":\"x\",\"id\":\"y\",\"kind\":\"invoke\"}]}",
            "{\"version\":1,\"endpoints\":[{\"id\":\"x\",\"kind\":\"invoke\"},{\"id\":\"x\",\"kind\":\"stream\"}]}",
            "{\"version\":1,\"endpoints\":[{\"id\":\"x\",\"kind\":\"unknown\"}]}"
        }) Reject(() => PermissionCommands.Inspect(policy, invalid));
    }

    private static bool Allowed(string policy, string endpoint, string origin, string local)
    { using var decision = JsonDocument.Parse(PermissionCommands.Check(policy, endpoint, origin, local)); return decision.RootElement.GetProperty("allowed").GetBoolean(); }
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Permission command assertion failed."); }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or JsonException) { return; }
        throw new InvalidOperationException("Malformed permission input was accepted.");
    }
}
