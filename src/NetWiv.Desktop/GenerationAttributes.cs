namespace NetWiv.Desktop;

/// <summary>Exports a static or scoped service method through generated, AOT-safe endpoint registration.</summary>
/// <remarks>Registration does not grant guest permission.</remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class DesktopEndpointAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    /// <summary>Selects the declared static JSON options for this endpoint's generated wire contract.</summary>
    public Type? JsonContext { get; init; }
    /// <summary>Wrap even a single argument in a JSON object keyed by its parameter name.</summary>
    public bool NamedArguments { get; init; }
}

/// <summary>Give this member a generated IPC-only wire key. Other serializers keep their own names.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class IpcFieldAttribute : Attribute
{
    public IpcFieldAttribute() { }
    /// <summary>Use a distinct contract identifier when the stored JSON name must stay public.</summary>
    public IpcFieldAttribute(string name) => Name = name;
    public string? Name { get; }
}

/// <summary>Keep the JSON name of this member when automatic IPC field selection is enabled.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class IpcFieldIgnoreAttribute : Attribute;

/// <summary>Include public endpoints and declared events from this type's assembly at compile time.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ImportDesktopEndpointsAttribute(Type marker) : Attribute
{
    public Type Marker { get; } = marker;
}

/// <summary>Resolve this parameter from the invocation's DI scope instead of the request.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromServicesAttribute : Attribute;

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
