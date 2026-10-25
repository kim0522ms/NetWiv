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
