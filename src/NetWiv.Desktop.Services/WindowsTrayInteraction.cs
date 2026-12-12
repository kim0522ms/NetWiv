namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    internal void SetTrayMenuPolicy(WindowsTrayIcon tray, TrayMenuPolicy policy)
    {
        VerifyTray(tray);
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        tray.MenuPolicy = policy;
    }

    private TrayRectangle? CaptureTrayRectangle(WindowsTrayIcon tray)
    {
        if (!tray.Registered) return null;
        var identifier = new NotifyIconIdentifier { Size = (uint)sizeof(NotifyIconIdentifier), Window = window, Id = tray.NativeId };
        if (Shell_NotifyIconGetRect(ref identifier, out var rect) < 0) return null;
        return new(new(rect.Left, rect.Top), new(rect.Right - rect.Left, rect.Bottom - rect.Top));
    }

    internal static (uint Id, uint Code, PhysicalPoint Position) DecodeTrayMessage(nuint wParam, nint lParam) =>
        ((uint)(((nuint)lParam >> 16) & 0xFFFF), (uint)((nuint)lParam & 0xFFFF),
            new PhysicalPoint((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF)));

    private void HandleTrayMessage(nuint wParam, nint lParam)
    {
        var (id, code, position) = DecodeTrayMessage(wParam, lParam);
        if (!trays.TryGetValue(id, out var tray) || tray.Disposed || !tray.DesiredVisible || !tray.Registered) return;
        var rectangle = CaptureTrayRectangle(tray);
        var registrationGeneration = tray.RegistrationGeneration;
        if (code == 0x7B) // WM_CONTEXTMENU does not define a Version 4 packed anchor.
        {
            if (GetCursorPos(out var cursor) && rectangle is { } bounds && Contains(bounds, new(cursor.X, cursor.Y)))
                position = new(cursor.X, cursor.Y);
            else if (rectangle is { } bounds2) position = bounds2.Position;
            else
            {
                Queue(() => { if (!tray.Disposed) tray.ReportShellError(new InvalidOperationException("The shell did not provide a safe tray context-menu anchor.")); });
                return;
            }
        }
        TrayPointerEvent? pointer = code switch
        {
            0x200 => new(TrayPointerEventKind.Move, position, rectangle),
            0x201 or 0x202 or 0x204 or 0x205 or 0x207 or 0x208 => new(TrayPointerEventKind.Click, position, rectangle,
                code is 0x201 or 0x202 ? TrayPointerButton.Left : code is 0x204 or 0x205 ? TrayPointerButton.Right : TrayPointerButton.Middle,
                code is 0x201 or 0x204 or 0x207 ? TrayPointerButtonState.Pressed : TrayPointerButtonState.Released),
            0x203 or 0x206 or 0x209 => new(TrayPointerEventKind.DoubleClick, position, rectangle,
                code == 0x203 ? TrayPointerButton.Left : code == 0x206 ? TrayPointerButton.Right : TrayPointerButton.Middle),
            0x401 => new(TrayPointerEventKind.KeyboardActivate, position, rectangle), // NIN_KEYSELECT
            0x7B => new(TrayPointerEventKind.ContextMenu, position, rectangle),
            _ => null
        };
        var point = position;
        Queue(() =>
        {
            if (tray.Disposed || !tray.DesiredVisible || !tray.Registered || registrationGeneration != tray.RegistrationGeneration) return;
            if (pointer is not null)
            {
                if (code == 0x200) tray.TrackPointer(pointer);
                else tray.RaisePointer(pointer);
            }
            if (tray.Disposed || !tray.DesiredVisible || !tray.Registered || registrationGeneration != tray.RegistrationGeneration) return;
            if (code is 0x400 or 0x401) // NIN_SELECT / NIN_KEYSELECT; raw button-up does not duplicate activation.
            {
                tray.RaiseActivated(TrayActivation.LeftClick);
                if (!tray.Disposed && tray.MenuPolicy == TrayMenuPolicy.PrimaryAndContext) ShowTrayMenu(tray, point);
            }
            else if (code == 0x7B)
            {
                tray.RaiseActivated(TrayActivation.RightClick);
                if (!tray.Disposed && tray.MenuPolicy != TrayMenuPolicy.None) ShowTrayMenu(tray, point);
            }
            else if (code == 0x203) tray.RaiseActivated(TrayActivation.DoubleClick);
        });
    }

    internal void PollTrayPointer(WindowsTrayIcon tray, long generation)
    {
        if (tray.Disposed || !tray.DesiredVisible || !tray.Registered || !tray.IsTracking(generation)) return;
        var rectangle = CaptureTrayRectangle(tray);
        if (!GetCursorPos(out var point)) throw WindowsMenuDriver.LastError("GetCursorPos");
        var position = new PhysicalPoint(point.X, point.Y);
        UpdateTrayPointer(tray, generation, position, rectangle);
    }

    internal void UpdateTrayPointer(WindowsTrayIcon tray, long generation, PhysicalPoint position, TrayRectangle? rectangle)
    {
        if (!tray.IsTracking(generation)) return;
        if (rectangle is null || !Contains(rectangle, position))
        {
            tray.StopPointerTracking();
            tray.RaisePointer(new(TrayPointerEventKind.Leave, position, rectangle));
        }
    }

    private static bool Contains(TrayRectangle rectangle, PhysicalPoint point) =>
        point.X >= rectangle.Position.X && point.Y >= rectangle.Position.Y
        && (long)point.X < (long)rectangle.Position.X + rectangle.Size.Width
        && (long)point.Y < (long)rectangle.Position.Y + rectangle.Size.Height;

    internal void QueueTrayPointerPoll(WindowsTrayIcon tray, long generation) => Queue(() =>
    {
        try { PollTrayPointer(tray, generation); }
        catch (Exception error) { tray.StopPointerTracking(); tray.ReportShellError(error); }
        finally { tray.PointerPollCompleted(); }
    });
}

public sealed partial class WindowsTrayIcon
{
    private Timer? pointerTimer;
    private long trackingGeneration;
    private int pointerPollQueued;
    private bool pointerInside;
    internal long RegistrationGeneration { get; private set; }
    internal long TrackingGeneration => trackingGeneration;
    public TrayInteractionCapabilities InteractionCapabilities { get; } = new(true, true, true, true, true);
    public event Action<TrayPointerEvent>? PointerEvent;
    public void SetMenuPolicy(TrayMenuPolicy policy) => owner.SetTrayMenuPolicy(this, policy);
    internal void RaisePointer(TrayPointerEvent value) => PointerEvent?.Invoke(value);
    internal bool IsTracking(long generation) => pointerInside && generation == trackingGeneration;
    internal void PointerPollCompleted() => Volatile.Write(ref pointerPollQueued, 0);
    internal void TrackPointer(TrayPointerEvent value)
    {
        if (!pointerInside)
        {
            pointerInside = true;
            var generation = Interlocked.Increment(ref trackingGeneration);
            pointerTimer = new Timer(_ =>
            {
                if (Interlocked.CompareExchange(ref pointerPollQueued, 1, 0) != 0) return;
                try { owner.QueueTrayPointerPoll(this, generation); }
                catch { Volatile.Write(ref pointerPollQueued, 0); } // Admission can close before service teardown stops the timer.
            }, null, 100, 100);
            RaisePointer(value with { Kind = TrayPointerEventKind.Enter });
        }
        if (!Disposed && pointerInside) RaisePointer(value);
    }
    internal void StopPointerTracking()
    {
        pointerInside = false;
        Interlocked.Increment(ref trackingGeneration);
        pointerTimer?.Dispose();
        pointerTimer = null;
    }
    internal void InvalidateInteraction() { RegistrationGeneration++; StopPointerTracking(); }
}

internal sealed class WindowsTrayVisibility
{
    internal bool Desired { get; set; }
    internal bool Registered { get; set; }
    internal void SetVisible(bool visible, Action add, Action remove)
    {
        if (visible)
        {
            if (!Registered) add();
            Registered = true;
            Desired = true;
        }
        else
        {
            if (Registered) remove();
            Registered = false;
            Desired = false;
        }
    }
}
