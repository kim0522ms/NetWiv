namespace NetWiv.Desktop.Services;

// AppKit has one application-menu slot (key zero), plus one menu owner per NSWindow.
// All operations run on the application UI thread, including close notifications.
internal sealed class MenuOwnerRegistry
{
    private readonly Dictionary<nint, object> owners = [];
    internal IReadOnlyList<object> CurrentOwners => owners.Values.Distinct().ToArray();

    internal nint[] Acquire(object owner, IReadOnlyList<nint> keys)
    {
        if (keys.Distinct().Count() != keys.Count) throw new InvalidOperationException("The same menu slot was requested twice.");
        foreach (var key in keys)
            if (owners.TryGetValue(key, out var current) && !ReferenceEquals(owner, current))
                throw new InvalidOperationException("This native menu slot already has a NetWiv owner.");
        var added = keys.Where(key => !owners.ContainsKey(key)).ToArray();
        foreach (var key in added) owners.Add(key, owner);
        return added;
    }

    internal void Release(object owner, IEnumerable<nint> keys)
    {
        foreach (var key in keys)
            if (owners.TryGetValue(key, out var current) && ReferenceEquals(owner, current)) owners.Remove(key);
    }
}
