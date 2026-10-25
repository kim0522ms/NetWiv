using System.Buffers;
using System.Text.Json;
using NetWiv;

internal static class BaselineProfile
{
    internal static JsonElement MainWindowConfig(string profile)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject(); writer.WriteStartArray("dataStoreIdentifier");
            foreach (var value in MacBenchmarkProfile.Identifier(profile).ToByteArray(bigEndian: true)) writer.WriteNumberValue(value);
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
    internal static WebviewWindowBuilder Configure(WebviewWindowBuilder builder, string profile) =>
        builder.DataStoreIdentifier(new DataStoreIdentifier(MacBenchmarkProfile.Identifier(profile).ToByteArray(bigEndian: true)));
    internal static void VerifyMainProfile(string profile) => MacBenchmarkNative.VerifyProfile(0, MacBenchmarkProfile.Identifier(profile));
}
