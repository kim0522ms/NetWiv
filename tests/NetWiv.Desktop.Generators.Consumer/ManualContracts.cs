using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

// These contracts deliberately use explicit STJ metadata and explicit frontend
// descriptors. They are not attributed generated endpoints or inference passes.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ManualText), "text")]
internal abstract record ManualMessage;
internal sealed record ManualText(string Text) : ManualMessage;

[JsonConverter(typeof(ManualEncodedConverter))]
internal readonly record struct ManualEncoded(int Value);
internal sealed class ManualConstructorProperty { public int Constructor {get;set;}=3; }

internal sealed class ManualEncodedConverter : JsonConverter<ManualEncoded>
{
    public override ManualEncoded Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        if (value is null || !value.StartsWith("encoded:", StringComparison.Ordinal) ||
            !int.TryParse(value.AsSpan(8), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            throw new JsonException("Expected the explicitly declared encoded integer string.");
        return new(number);
    }
    public override void Write(Utf8JsonWriter writer, ManualEncoded value, JsonSerializerOptions options) =>
        writer.WriteStringValue("encoded:" + value.Value.ToString(CultureInfo.InvariantCulture));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ManualMessage))]
[JsonSerializable(typeof(ManualText))]
[JsonSerializable(typeof(ManualEncoded))]
[JsonSerializable(typeof(ManualConstructorProperty))]
internal partial class ManualJsonContext : JsonSerializerContext;

internal static class ManualContracts
{
    internal static void Register(EndpointRegistry endpoints)
    {
        endpoints.Add("manual-polymorphic", ManualJsonContext.Default.ManualMessage, ManualJsonContext.Default.ManualMessage,
            static (ManualMessage request, EndpointContext _, CancellationToken _) => ValueTask.FromResult(request));
        endpoints.Add("manual-converter", ManualJsonContext.Default.ManualEncoded, ManualJsonContext.Default.ManualEncoded,
            static (ManualEncoded request, EndpointContext _, CancellationToken _) => ValueTask.FromResult(request));
        endpoints.Add("manual-constructor", ManualJsonContext.Default.ManualConstructorProperty, ManualJsonContext.Default.ManualConstructorProperty,
            static (ManualConstructorProperty request, EndpointContext _, CancellationToken _) => ValueTask.FromResult(request));
    }
}
