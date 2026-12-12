namespace NetWiv.Desktop.Extensions;

public enum WindowAnchor
{
    TopLeft, TopCenter, TopRight, Left, Center, Right, BottomLeft, BottomCenter, BottomRight,
    AboveTrayLeft, AboveTrayCenter, AboveTrayRight, BelowTrayLeft, BelowTrayCenter, BelowTrayRight
}

public readonly record struct PhysicalRectangle(PhysicalPoint Position, PhysicalSize Size);

/// <summary>Positions windows in native desktop coordinates using the selected monitor's work area.</summary>
public static class WindowPositioner
{
    public static PhysicalPoint Calculate(WindowSnapshot window, DesktopMonitor monitor, WindowAnchor anchor,
        PhysicalRectangle? tray = null, bool constrain = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(monitor);
        if (!Enum.IsDefined(anchor)) throw new ArgumentOutOfRangeException(nameof(anchor));
        if (window.Position is null) throw new NotSupportedException("The backend does not expose global window positioning.");
        if (monitor.WorkAreaSize.Width <= 0 || monitor.WorkAreaSize.Height <= 0)
            throw new ArgumentException("The monitor work area must have positive dimensions.", nameof(monitor));
        if (!double.IsFinite(window.OuterSize.Width) || !double.IsFinite(window.OuterSize.Height) || window.OuterSize.Width <= 0 || window.OuterSize.Height <= 0)
            throw new ArgumentException("The window must have a finite positive outer size.", nameof(window));
        var size = DpiCoordinates.ToPhysical(window.OuterSize, window.ScaleFactor);
        long left = monitor.WorkAreaPosition.X, top = monitor.WorkAreaPosition.Y;
        long width = monitor.WorkAreaSize.Width, height = monitor.WorkAreaSize.Height;
        long x, y;
        if (anchor <= WindowAnchor.BottomRight)
        {
            var column = (int)anchor % 3;
            var row = (int)anchor / 3;
            x = left + (column == 0 ? 0 : column == 1 ? (width - size.Width) / 2 : width - size.Width);
            y = top + (row == 0 ? 0 : row == 1 ? (height - size.Height) / 2 : height - size.Height);
        }
        else
        {
            var rectangle = tray ?? throw new ArgumentException("A tray rectangle is required for this anchor.", nameof(tray));
            if (rectangle.Size.Width < 0 || rectangle.Size.Height < 0) throw new ArgumentOutOfRangeException(nameof(tray));
            var offset = (int)anchor - (int)WindowAnchor.AboveTrayLeft;
            var column = offset % 3;
            x = (long)rectangle.Position.X + (column == 0 ? 0 : column == 1 ? ((long)rectangle.Size.Width - size.Width) / 2 : (long)rectangle.Size.Width - size.Width);
            y = offset < 3 ? (long)rectangle.Position.Y - size.Height : (long)rectangle.Position.Y + rectangle.Size.Height;
        }
        if (constrain)
        {
            x = Math.Clamp(x, left, Math.Max(left, left + width - size.Width));
            y = Math.Clamp(y, top, Math.Max(top, top + height - size.Height));
        }
        return new(checked((int)x), checked((int)y));
    }

    public static async ValueTask MoveAsync(DesktopWindow window, DesktopMonitor monitor, WindowAnchor anchor,
        PhysicalRectangle? tray = null, bool constrain = true, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        var snapshot = await window.GetSnapshotAsync(cancellation).ConfigureAwait(false);
        await window.SetPositionAsync(Calculate(snapshot, monitor, anchor, tray, constrain), cancellation).ConfigureAwait(false);
    }
}
