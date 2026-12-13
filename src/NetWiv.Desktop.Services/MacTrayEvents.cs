namespace NetWiv.Desktop.Services;

internal sealed class MacTrayInteraction
{
    internal long Generation { get; private set; } = 1;
    internal bool Visible { get; private set; } = true;
    internal bool Disposed { get; private set; }
    internal bool CanDeliver(long generation) => !Disposed && Visible && Generation == generation;
    internal void Invalidate() => Generation = checked(Generation + 1);
    internal void SetVisible(bool visible) { if (Visible != visible) Invalidate(); Visible = visible; }
    internal void Retire() { Invalidate(); Disposed = true; }
}

internal static class MacTrayEvents
{
    internal static void ReleaseConsumedStatus(ref IDisposable? menuReference, Func<int> release)
    {
        var reference = menuReference;
        menuReference = null;
        try { MacMenuDriver.Check(release(), "AppKit status cleanup"); }
        finally { reference?.Dispose(); }
    }

    internal static TrayPointerEvent Copy(MacServiceNative.StatusPointerData native)
    {
        if (!Enum.IsDefined((TrayPointerEventKind)native.Kind) || !Enum.IsDefined((TrayPointerButton)native.Button) ||
            !Enum.IsDefined((TrayPointerButtonState)native.State) || native.HasRectangle != 1 ||
            !double.IsFinite(native.X) || !double.IsFinite(native.Y) || !double.IsFinite(native.RectangleX) ||
            !double.IsFinite(native.RectangleY) || !double.IsFinite(native.RectangleWidth) || !double.IsFinite(native.RectangleHeight) ||
            native.RectangleWidth <= 0 || native.RectangleHeight <= 0)
            throw new InvalidDataException("Invalid AppKit status pointer event.");
        return new TrayPointerEvent((TrayPointerEventKind)native.Kind, new PhysicalPoint(Round(native.X), Round(native.Y)),
            new TrayRectangle(new PhysicalPoint(Round(native.RectangleX), Round(native.RectangleY)),
                new PhysicalSize(Round(native.RectangleWidth), Round(native.RectangleHeight))),
            (TrayPointerButton)native.Button, (TrayPointerButtonState)native.State);
    }

    internal static bool OpensMenu(TrayMenuPolicy policy, TrayPointerEvent pointer) => policy switch
    {
        TrayMenuPolicy.None => false,
        TrayMenuPolicy.ContextOnly => pointer.Kind == TrayPointerEventKind.ContextMenu,
        TrayMenuPolicy.PrimaryAndContext => pointer.Kind is TrayPointerEventKind.ContextMenu or TrayPointerEventKind.KeyboardActivate ||
            pointer.Kind is TrayPointerEventKind.Click or TrayPointerEventKind.DoubleClick &&
            pointer.Button == TrayPointerButton.Left && pointer.State == TrayPointerButtonState.Released,
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    private static int Round(double value) => checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
}
