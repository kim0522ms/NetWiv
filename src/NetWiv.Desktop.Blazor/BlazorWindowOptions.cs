using Microsoft.AspNetCore.Components;
using NetWiv.Desktop.Assets;

namespace NetWiv.Desktop.Blazor;

/// <summary>Application assets are an immutable snapshot. The root services remain caller-owned.</summary>
public sealed class BlazorWindowOptions(AssetBundle assets)
{
    public AssetBundle Assets { get; } = assets ?? throw new ArgumentNullException(nameof(assets));
    public string HostPage { get; init; } = "index.html";
    public bool DevTools { get; init; }
    public List<BlazorRootComponent> RootComponents { get; } = [];

    public void AddRoot<TComponent>(string selector, IReadOnlyDictionary<string, object?>? parameters = null)
        where TComponent : IComponent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        if (RootComponents.Any(root => root.Selector == selector))
            throw new ArgumentException("A component already uses this selector.", nameof(selector));
        RootComponents.Add(new(typeof(TComponent), selector, parameters ?? new Dictionary<string, object?>()));
    }

    internal BlazorWindowOptions Snapshot()
    {
        if (string.IsNullOrWhiteSpace(HostPage) || HostPage.Contains('\\') || HostPage.Contains('%') ||
            HostPage.Split('/').Any(part => part is "" or "." or ".." || part.Contains(':') || part.Contains('?') || part.Contains('#')))
            throw new ArgumentException("The host page must be a relative asset path.", nameof(HostPage));
        if (RootComponents.Count == 0) throw new InvalidOperationException("Register at least one root component.");
        var result = new BlazorWindowOptions(Assets) { HostPage = HostPage, DevTools = DevTools };
        foreach (var root in RootComponents)
        {
            if (!typeof(IComponent).IsAssignableFrom(root.ComponentType) || string.IsNullOrWhiteSpace(root.Selector))
                throw new ArgumentException("Every root must be a component with a nonempty selector.");
            if (result.RootComponents.Any(value => value.Selector == root.Selector))
                throw new ArgumentException("Root selectors must be unique.");
            result.RootComponents.Add(root with { Parameters = new Dictionary<string, object?>(root.Parameters) });
        }
        return result;
    }
}

public sealed record BlazorRootComponent(Type ComponentType, string Selector, IReadOnlyDictionary<string, object?> Parameters);
