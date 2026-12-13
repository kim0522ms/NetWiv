using System.Text;

namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost
{
    private readonly MacBinaryAdmission binaryAdmission = new();
    private readonly Dictionary<ulong, BinaryOperation> binaryOperations = [];
    private string? binaryEpoch;
    private ulong binarySequence;
    internal int PendingBinaryCount => binaryOperations.Count;

    public ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk) => DeliverBinaryAsync(chunk, this);
    internal async ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk, IWebViewHost target)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        chunk.ValidateTarget(target);
        var guard = UiExecutionContext.Capture();
        using var admission = await binaryAdmission.EnterAsync(chunk.RequestCancellation).ConfigureAwait(false);
        chunk.RequestCancellation.ThrowIfCancellationRequested(); guard.Validate();
        var operation = new BinaryOperation(chunk.RequestCancellation);
        void Cancel()
        {
            if (Interlocked.Exchange(ref operation.CancellationQueued, 1) != 0) return;
            _backend.PostBinaryCleanup(() =>
            {
                if (operation.Identifier != 0 && _native != 0) AppleNative.BinaryCancel(_native, operation.Identifier);
            });
        }
        using var requestCancellation = chunk.RequestCancellation.Register(Cancel);
        using var lifetimeCancellation = guard.RegisterCancellation(Cancel);
        await _backend.Dispatcher.InvokeAsync(() =>
        {
            guard.Validate(); chunk.RequestCancellation.ThrowIfCancellationRequested();
            EnsureOpen(); chunk.ValidateTarget(target);
            if (operation.CancellationQueued != 0 || _nonce != chunk.DocumentNonce || binaryEpoch != chunk.DocumentEpoch)
                throw new OperationCanceledException("The binary document is no longer active.", chunk.RequestCancellation);
            operation.Identifier = ++binarySequence;
            binaryOperations.Add(operation.Identifier, operation);
            try
            {
                var result = OfferBinaryOnUi(chunk, operation.Identifier);
                if (result == -1) throw new OperationCanceledException("The native binary document is no longer active.", chunk.RequestCancellation);
                if (result != 1) throw new InvalidOperationException("WKWebView refused the native binary frame.");
            }
            catch
            {
                AppleNative.BinaryCancel(_native, operation.Identifier);
                binaryOperations.Remove(operation.Identifier);
                throw;
            }
            return true;
        }).ConfigureAwait(false);
        // The native block is released when served. This independent completion
        // waits for the captured receiver or authoritative cancellation, without a timeout.
        await operation.Completion.Task.ConfigureAwait(false);
    }

    private unsafe int OfferBinaryOnUi(GuardedBinaryDocumentChunk chunk, ulong operation)
    {
        // Request IDs are capped at 256 UTF-16 code units. Preserve embedded NULs via the byte count.
        Span<byte> identifier = stackalloc byte[3 * 256];
        var length = Encoding.UTF8.GetBytes(chunk.RequestId, identifier);
        fixed (byte* id = identifier)
        fixed (byte* bytes = chunk.Bytes.Span)
            return AppleNative.BinaryOffer(_native, operation, chunk.DocumentNonce, chunk.DocumentEpoch,
                id, (nuint)length, chunk.Sequence, bytes, (nuint)chunk.Bytes.Length);
    }
    private void ActivateBinaryOnUi(DocumentActivation activation, string nonce)
    {
        binaryEpoch = activation.Epoch;
        var capability = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        if (AppleNative.BinaryActivate(_native, nonce, activation.Epoch, capability, binaryBootstrapChallenge, _committed!.AbsoluteUri) != 1)
            throw new InvalidOperationException("WKWebView binary transport activation failed.");
    }
    private void ClearBinaryOnUi()
    {
        binaryEpoch = null;
        if (_native != 0) AppleNative.BinaryClear(_native);
        foreach (var operation in binaryOperations.Values) operation.Completion.TrySetCanceled(operation.Cancellation);
        binaryOperations.Clear();
    }
    private void CompleteBinaryOnUi(ulong identifier, int status)
    {
        if (identifier == 0)
        {
            if (!_backend.IsStopping) _backend.CallbackFailed(new InvalidOperationException("The native binary bootstrap failed."));
            return;
        }
        if (!binaryOperations.Remove(identifier, out var operation)) return;
        if (status == 0) operation.Completion.TrySetResult();
        else if (status == 1) operation.Completion.TrySetCanceled(operation.Cancellation);
        else operation.Completion.TrySetException(new InvalidOperationException("The WKWebView binary reply failed."));
    }
    private sealed class BinaryOperation(CancellationToken cancellation)
    {
        internal CancellationToken Cancellation { get; } = cancellation;
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ulong Identifier;
        internal int CancellationQueued;
    }
}
