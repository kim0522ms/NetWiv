using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop;

/// <summary>A document or authorized backend request presented to the host after its grant is checked.</summary>
public sealed record EndpointRequest(string Endpoint, JsonElement Arguments, EndpointContext Context);

/// <summary>Return the arguments to dispatch, or null to deny. The policy runs in the .NET host,
/// outside the document. Returning arguments never creates an endpoint or origin grant.</summary>
public delegate ValueTask<JsonElement?> EndpointRequestPolicy(EndpointRequest request, CancellationToken cancellation);

public sealed partial class EndpointPermissions
{
    private EndpointRequestPolicy? requestPolicy;

    /// <summary>Require a trusted host decision for every admitted invoke, response stream and upload.
    /// The policy may validate or replace arguments. Faults deny the request without exposing their details.</summary>
    public void RequireRequestPolicy(EndpointRequestPolicy policy)
    {
        if (frozen) throw new InvalidOperationException("Permission registration is closed.");
        ArgumentNullException.ThrowIfNull(policy);
        if (requestPolicy is not null) throw new InvalidOperationException("A request policy is already registered.");
        requestPolicy = policy;
    }

    internal async ValueTask<JsonElement> ApplyRequestPolicyAsync(string endpoint, JsonElement arguments,
        EndpointContext context, CancellationToken cancellation, int requestBytes = EndpointRegistry.DefaultRequestBytes)
    {
        cancellation.ThrowIfCancellationRequested();
        if (requestPolicy is null) return arguments;
        try
        {
            // Give retained requests an independent lifetime, including when the caller's JSON is disposed.
            var request = new EndpointRequest(endpoint, arguments.Clone(), context);
            var approved = await requestPolicy(request, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (approved is null || approved.Value.ValueKind == JsonValueKind.Undefined)
                throw new EndpointRequestDeniedException();
            // Re-serialize the approved value with a bounded writer and depth-limited parser.
            // This owns the output and prevents a policy from expanding a small guest request without bound.
            return BoundedJson.Serialize(approved.Value, EndpointPolicyJsonContext.Default.JsonElement, requestBytes);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception) { throw new EndpointRequestDeniedException(); }
    }
}

internal sealed class EndpointRequestDeniedException : Exception;

[JsonSerializable(typeof(JsonElement))]
internal partial class EndpointPolicyJsonContext : JsonSerializerContext;
