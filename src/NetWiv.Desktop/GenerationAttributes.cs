namespace NetWiv.Desktop;

/// <summary>Exports a static method through generated, AOT-safe endpoint registration.</summary>
/// <remarks>The method accepts one JSON request plus optional context and cancellation parameters.
/// Registration does not grant guest permission.</remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class DesktopEndpointAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    /// <summary>Selects the declared static JSON options for this endpoint's generated wire contract.</summary>
    public Type? JsonContext { get; init; }
}

/// <summary>Marks an accessible static void method taking a DesktopPluginRegistry for static plugin installation.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class DesktopPluginAttribute : Attribute;

/// <summary>Bind one upload to ReadOnlyMemory&lt;byte&gt; with a 1 MiB limit. Use Stream for larger bodies.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class BodyAttribute : Attribute;

/// <summary>Describe an event-only output DTO in the generated TypeScript and JSON schema.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class EventPayloadAttribute(string name, Type payload) : Attribute
{
    public string Name { get; } = name;
    public Type Payload { get; } = payload;
    public Type? JsonContext { get; init; }
}
