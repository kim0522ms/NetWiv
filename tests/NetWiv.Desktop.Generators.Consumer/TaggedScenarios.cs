using System.Text.Json.Serialization;
using NetWiv.Desktop;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GeneratedText), "1")]
[JsonDerivedType(typeof(GeneratedCount), 1)]
internal abstract record GeneratedMessage(string? Note);
internal sealed record GeneratedText(string Text, GeneratedMessage? Next, string? Note) : GeneratedMessage(Note);
internal sealed record GeneratedCount(long Count, string? Note) : GeneratedMessage(Note);
internal sealed record UnregisteredMessage(string? Note) : GeneratedMessage(Note);
internal sealed record GeneratedEnvelope<T>(T Value, List<T> Items);

[JsonPolymorphic]
[JsonDerivedType(typeof(GeneratedEntry<long>), -1)]
internal interface IGeneratedEntry;
internal sealed record GeneratedEntry<T>(T Value) : IGeneratedEntry;

internal static class TaggedEndpoints
{
    [DesktopEndpoint("generic-tagged")]
    internal static GeneratedEnvelope<GeneratedMessage?> Echo(GeneratedEnvelope<GeneratedMessage?> request) => request;

    [DesktopEndpoint("tagged-interface")]
    internal static IGeneratedEntry EchoInterface(IGeneratedEntry request) => request;

    [DesktopEndpoint("tagged")]
    internal static GeneratedMessage EchoMessage(GeneratedMessage request) => request;

    [DesktopEndpoint("tagged-unregistered")]
    internal static GeneratedMessage Unregistered(bool request) => new UnregisteredMessage(null);

    [DesktopEndpoint("tagged-direct")]
    internal static GeneratedCount Direct(GeneratedCount request) => request;
}
