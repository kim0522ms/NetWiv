namespace NetWiv;

/// <summary>Binds the binary request body to one ReadOnlyMemory&lt;byte&gt; parameter.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class BodyAttribute : Attribute;
