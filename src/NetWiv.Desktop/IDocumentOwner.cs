namespace NetWiv.Desktop;

internal interface IDocumentOwner
{
    string WindowId { get; }
    string WebViewId { get; }
    IUiDispatcher Dispatcher { get; }
    Uri LocalBase { get; }
    ValueTask DeliverAsync(string epoch, string documentNonce, string script);
    ValueTask DeliverJsonAsync(string epoch, string documentNonce, JsonDelivery delivery)
        => DeliverAsync(epoch, documentNonce, delivery.CreateString());
    ValueTask DeliverBinaryAsync(string epoch, string documentNonce, BinaryDeliveryBuffer delivery, long sequence, ReadOnlyMemory<byte> bytes)
        => DeliverAsync(epoch, documentNonce, delivery.CreateString(sequence, bytes));
    Task NotifyDocumentClosedAsync(string documentNonce, string script);
    void FailIfRunning(Exception error);
    void OnDocumentInvalidated(string epoch);
}
