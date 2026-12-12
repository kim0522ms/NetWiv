using System.Text.Json;
using NetWiv;

internal static class BaselineProfile
{
    internal static JsonElement MainWindowConfig(string profile)
        => JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["dataDirectory"] = profile }, BaselineJson.Default.DictionaryStringString);
    internal static WebviewWindowBuilder Configure(WebviewWindowBuilder builder, string profile) => builder.DataDirectory(profile);
    internal static void VerifyMainProfile(string profile) { }
}
