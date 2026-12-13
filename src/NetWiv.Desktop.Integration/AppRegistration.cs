using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop.Integration;

public sealed record RegistrationArtifact(string Address, byte[] Content);

public sealed class RegistrationPlan
{
    internal RegistrationPlan(DesktopAppIdentity identity, IReadOnlyList<RegistrationArtifact> artifacts,
        Action? refresh = null)
    { Identity = identity; Artifacts = artifacts; Refresh = refresh; }
    public DesktopAppIdentity Identity { get; }
    public IReadOnlyList<RegistrationArtifact> Artifacts { get; }
    internal Action? Refresh { get; }
    internal string ReceiptAddress => "state:" + Identity.Identifier + ".json";
}

/// <summary>Ownership-protected registration updates with rollback on a failed mutation/refresh.</summary>
public sealed class AppRegistration(IUserRegistrationStore store)
{
    public void Apply(RegistrationPlan plan)
    {
        using var registrationLock = store.AcquireLock();
        var previous = ReadReceipt(plan.ReceiptAddress);
        if (previous is not null && previous.Owner != plan.Identity.Owner)
            throw new IOException("This application registration belongs to a different installation.");
        var old = previous?.Artifacts.ToDictionary(x => x.Address, StringComparer.Ordinal) ?? new();
        var requested = plan.Artifacts.ToDictionary(x => x.Address, StringComparer.Ordinal);
        List<Mutation> mutations = [];
        foreach (var address in old.Keys.Union(requested.Keys, StringComparer.Ordinal))
        {
            var current = store.Read(address);
            old.TryGetValue(address, out var owned);
            if (current is not null && (owned is null || !current.AsSpan().SequenceEqual(owned.Content)))
                throw new IOException("An application registration artifact is occupied or has changed ownership.");
            requested.TryGetValue(address, out var target);
            mutations.Add(new(address, current, target?.Content));
        }
        var receipt = new RegistrationReceipt(plan.Identity.Identifier, plan.Identity.Owner,
            plan.Artifacts.Select(x => new OwnedArtifact(x.Address, x.Content)).ToArray());
        mutations.Add(new(plan.ReceiptAddress, store.Read(plan.ReceiptAddress), JsonSerializer.SerializeToUtf8Bytes(receipt, RegistrationJsonContext.Default.RegistrationReceipt)));
        Execute(mutations, plan.Refresh);
    }

    public bool IsApplied(RegistrationPlan plan)
    {
        using var registrationLock = store.AcquireLock();
        var receipt = ReadReceipt(plan.ReceiptAddress);
        return receipt?.Owner == plan.Identity.Owner && receipt.Artifacts.Length == plan.Artifacts.Count &&
            plan.Artifacts.All(artifact => receipt.Artifacts.Any(owned => owned.Address == artifact.Address && owned.Content.AsSpan().SequenceEqual(artifact.Content)) &&
                store.Read(artifact.Address) is { } current && current.AsSpan().SequenceEqual(artifact.Content));
    }

    public void Remove(RegistrationPlan plan)
    {
        using var registrationLock = store.AcquireLock();
        var receipt = ReadReceipt(plan.ReceiptAddress);
        if (receipt is null) return;
        if (receipt.Owner != plan.Identity.Owner) throw new IOException("Refusing to remove another installation's registration.");
        List<Mutation> mutations = [];
        foreach (var artifact in receipt.Artifacts)
        {
            var current = store.Read(artifact.Address);
            if (current is not null && !current.AsSpan().SequenceEqual(artifact.Content))
                throw new IOException("Refusing to remove a registration artifact that was modified externally.");
            mutations.Add(new(artifact.Address, current, null));
        }
        mutations.Add(new(plan.ReceiptAddress, store.Read(plan.ReceiptAddress), null));
        Execute(mutations, plan.Refresh);
    }

    private RegistrationReceipt? ReadReceipt(string address)
    {
        var bytes = store.Read(address);
        if (bytes is null) return null;
        var receipt = JsonSerializer.Deserialize(bytes, RegistrationJsonContext.Default.RegistrationReceipt)
            ?? throw new InvalidDataException("Invalid registration ownership state.");
        if (address != "state:" + receipt.Identifier + ".json" || receipt.Artifacts is null || receipt.Artifacts.Length > 512 || receipt.Artifacts.Select(x => x.Address).Distinct(StringComparer.Ordinal).Count() != receipt.Artifacts.Length)
            throw new InvalidDataException("Invalid registration ownership state.");
        return receipt;
    }

    private sealed record Mutation(string Address, byte[]? Before, byte[]? After);
    private void Execute(List<Mutation> mutations, Action? refresh)
    {
        List<Mutation> applied = [];
        try
        {
            foreach (var mutation in mutations)
            {
                // Include an operation before invoking a store that could fail after writing.
                applied.Add(mutation);
                if (mutation.After is null) store.Delete(mutation.Address); else store.Write(mutation.Address, mutation.After);
            }
            refresh?.Invoke();
        }
        catch (Exception failure)
        {
            List<Exception> errors = [failure];
            foreach (var mutation in applied.AsEnumerable().Reverse())
            {
                try
                {
                    var current = store.Read(mutation.Address);
                    if (Same(current, mutation.Before)) continue;
                    if (!Same(current, mutation.After)) throw new IOException("Registration changed during rollback; preserving the external value.");
                    if (mutation.Before is null) store.Delete(mutation.Address); else store.Write(mutation.Address, mutation.Before);
                }
                catch (Exception rollbackFailure) { errors.Add(rollbackFailure); }
            }
            try { refresh?.Invoke(); } catch (Exception refreshFailure) { errors.Add(refreshFailure); }
            if (errors.Count > 1) throw new AggregateException("Registration failed and rollback/refresh was incomplete.", errors);
            throw;
        }
    }

    private static bool Same(byte[]? left, byte[]? right) => left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}

internal sealed record OwnedArtifact(string Address, byte[] Content);
internal sealed record RegistrationReceipt(string Identifier, string Owner, OwnedArtifact[] Artifacts);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(RegistrationReceipt))]
internal partial class RegistrationJsonContext : JsonSerializerContext;
