using System.Text.Json;

namespace NetWiv.Desktop;

/// <summary>An expression failed in the WebView or could not be acknowledged by the engine.</summary>
public sealed class JavaScriptException(string name, string message, string? javaScriptStackTrace = null) : Exception(message)
{
    public string Name { get; } = name;
    public string? JavaScriptStackTrace { get; } = javaScriptStackTrace;
}

public sealed partial class DesktopWebView
{
    /// <summary>Evaluates a trusted expression in this document, awaits a returned promise and returns its JSON value.</summary>
    /// <remarks>Cancellation stops waiting and cannot undo effects already executed in the browser.</remarks>
    public Task<JsonElement> EvaluateScriptAsync(string script, CancellationToken cancellationToken = default) =>
        document.EvaluateScriptAsync(this, script, cancellationToken);
}

internal sealed partial class DocumentSession
{
    private readonly Dictionary<string, Evaluation> evaluations = new(StringComparer.Ordinal);

    internal async Task<JsonElement> EvaluateScriptAsync(DesktopWebView view, string script, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(script);
        UiExecutionContext.RequireHostContext();
        cancellation.ThrowIfCancellationRequested();
        var session = view.Parent.Session;
        if (view.IsClosed || session.State != DesktopSessionState.Running)
            throw new InvalidOperationException("The WebView is closed or stopping.");

        var id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var evaluation = new Evaluation();
        string target, nonce;
        CancellationToken lifetime;
        lock (gate)
        {
            if (epoch is null || documentNonce is null || documentLifetime is null)
                throw new InvalidOperationException("The WebView has no committed document.");
            if (evaluations.Count >= 64) throw new InvalidOperationException("Too many pending script evaluations.");
            target = epoch;
            nonce = documentNonce;
            lifetime = documentLifetime.Token;
            evaluations.Add(id, evaluation);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime, session.StoppingToken);
            var token = linked.Token;
            var code = ExpressionScript(id, target, script);
            using var scope = UiExecutionContext.Constrain(() => view.IsDocumentCurrent(target), token);
            // Windows and WKWebView can accept malformed source without reporting a parse error.
            // Bound only startup. A valid asynchronous expression can take arbitrarily long.
            var submission = await view.Dispatcher.InvokeAsync(() =>
                view.Host.EvaluateDocumentAsync(nonce, code), token).AsTask().WaitAsync(token).ConfigureAwait(false);
            try
            {
                await submission.AsTask().WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                await evaluation.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException)
            {
                throw new JavaScriptException("JavaScriptEvaluationError", "The WebView could not execute the JavaScript expression. Check its syntax.");
            }
            var reply = await evaluation.Reply.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!view.IsDocumentCurrent(target)) throw new OperationCanceledException(token);
            if (reply.TryGetProperty("json", out var json) && json.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var result = JsonDocument.Parse(json.GetString()!);
                    return result.RootElement.Clone();
                }
                catch (JsonException)
                {
                    throw new JavaScriptException("JavaScriptEvaluationError", "The result is invalid JSON or exceeds the maximum depth.");
                }
            }
            throw new JavaScriptException(reply.GetProperty("name").GetString()!, reply.GetProperty("message").GetString()!,
                reply.TryGetProperty("stack", out var stack) && stack.ValueKind == JsonValueKind.String ? stack.GetString() : null);
        }
        catch (Exception) when (cancellation.IsCancellationRequested || lifetime.IsCancellationRequested
            || session.StoppingToken.IsCancellationRequested || !view.IsDocumentCurrent(target))
        {
            throw new OperationCanceledException(cancellation.IsCancellationRequested ? cancellation : lifetime);
        }
        finally
        {
            lock (gate) evaluations.Remove(id);
        }
    }

    private sealed class Evaluation
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<JsonElement> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Receive(JsonElement message)
        {
            if (Reply.Task.IsCompleted) return;
            if (message.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True)
                Started.TrySetResult();
            else if ((message.TryGetProperty("json", out var json) && json.ValueKind == JsonValueKind.String)
                || (ReadString(message, "name"u8, out _) && ReadString(message, "message"u8, out _)))
            {
                Started.TrySetResult();
                Reply.TrySetResult(message.Clone());
            }
        }
    }

    // The backend checks the document-start nonce. Check the epoch too, including history restores.
    private static string ExpressionScript(string id, string target, string script) => $$"""
        ((bridge, run) => {
          if (!bridge?.active || bridge.epoch !== {{Quote(target)}}) return;
          const id = {{Quote(id)}};
          const send = payload => bridge.postMessage(JSON.stringify({version:1, type:'script-result', id, ...payload}));
          const text = (read, fallback) => { try { return String(read()); } catch { return fallback; } };
          const fail = error => {
            if (!bridge.active) return;
            try {
              send({name:text(() => error?.name ?? 'Error', 'Error'),
                    message:text(() => error?.message ?? error, 'JavaScript evaluation failed'),
                    stack:text(() => error?.stack ?? '', '')});
            } catch { send({name:'JavaScriptEvaluationError', message:'The JavaScript error exceeded the IPC limit.'}); }
          };
          send({started:true});
          try {
            Promise.resolve(run()).then(value => {
              if (!bridge.active) return;
              const json = JSON.stringify(value) ?? 'null';
              if (json.length >= {{MaximumMessageBytes}}) throw new RangeError('The result exceeded the IPC limit.');
              send({json});
            }).catch(fail);
          } catch (error) { fail(error); }
        })(this.__NETWIV_DESKTOP__, () => (
        {{script}}
        ));
        """;
}
