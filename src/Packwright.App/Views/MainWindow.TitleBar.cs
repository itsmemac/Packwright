using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Packwright.App.Services;
using Packwright.Core.Services;
using Packwright.Core.Tasks;

namespace Packwright.App.Views;

/// <summary>
/// Packwright's own title bar: the page name on the left, the library search in the middle, running tasks on the right,
/// and minimise, maximise and close drawn to match the app. Windows keeps its snap layouts on the maximise button.
/// macOS keeps its own window buttons over the sidebar, and the Docker image (whose desktop has no window controls)
/// and the "system title bar" setting keep the system's frame.
/// </summary>
public partial class MainWindow
{
    private const string MaximizeGeometry = "M0.5,0.5 H9.5 V9.5 H0.5 Z";
    private const string RestoreGeometry = "M2.5,2.5 V0.5 H9.5 V7.5 H7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z";

    private enum TitleMode { Full, NoSummary, Compact }

    private readonly Dictionary<string, TransferRateMeter> _taskMeters = [];
    private TitleMode _titleMode = TitleMode.Full;
    private bool _searchOpen;
    private bool _customChrome;
    private bool _snapHookAdded;
    private bool _syncingSearch;
    private bool _chipWanted;
    private double _sidebarTopInset;
    private Panel? _resizeLayer;

    private static bool InContainer => FileSharing.InContainer;

    private void InitializeTitleBar(AppServices services)
    {
        ApplyChrome(services.Settings.SystemTitleBar);
        services.SettingsChanged += () => Dispatcher.UIThread.Post(() => ApplyChrome(services.Settings.SystemTitleBar));

        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => ToggleMaximized();
        CloseButton.Click += (_, _) => Close();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty) UpdateMaximizedLook();
        };

        // Empty parts of the title bar and the top of the sidebar move the window; a double-click maximises it.
        TitleStrip.PointerPressed += OnDragAreaPressed;
        BrandRow.PointerPressed += OnDragAreaPressed;

        TaskChip.Click += (_, _) => NavTasks.IsChecked = true;
        SearchIconButton.Click += (_, _) => OpenSearch();
        TitleSearch.TextChanged += (_, _) =>
        {
            if (_syncingSearch) return;
            string text = TitleSearch.Text ?? string.Empty;
            if (text.Length > 0) NavLibrary.IsChecked = true;
            _syncingSearch = true;
            LibraryPane.SearchText = text;
            _syncingSearch = false;
        };
        LibraryPane.SearchTextChanged += text =>
        {
            if (_syncingSearch || TitleSearch.Text == text) return;
            _syncingSearch = true;
            TitleSearch.Text = text;
            _syncingSearch = false;
        };
        TitleSearch.GotFocus += (_, _) => SearchKey.IsVisible = false;
        TitleSearch.LostFocus += (_, _) =>
        {
            SearchKey.IsVisible = _titleMode != TitleMode.Compact;
            if (_searchOpen && string.IsNullOrEmpty(TitleSearch.Text)) CloseSearch();
        };
        TitleSearch.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            TitleSearch.Text = string.Empty;
            if (_searchOpen) CloseSearch();
            Focus();
            e.Handled = true;
        };
        if (OperatingSystem.IsMacOS()) SearchKeyText.Text = "⌘ K";
        // Ctrl+K (Cmd+K on a Mac) jumps to the search from anywhere in the window.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key != Key.K || e.KeyModifiers != command) return;
            OpenSearch();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        TitleStrip.SizeChanged += (_, e) => ApplyTitleMode(e.NewSize.Width);
        services.JobQueued += _ => Dispatcher.UIThread.Post(() =>
        {
            if (services.Settings.OpenTasksOnStart) NavTasks.IsChecked = true;
        });
    }

    /// <summary>Uses Packwright's title bar, or the system's when asked to (or in Docker, where the desktop has none).</summary>
    private void ApplyChrome(bool systemTitleBar)
    {
        bool custom = !systemTitleBar && !InContainer;
        bool mac = OperatingSystem.IsMacOS();
        _customChrome = custom;
        CaptionButtons.IsVisible = custom && !mac;
        _sidebarTopInset = 0;

        if (custom && OperatingSystem.IsWindows())
        {
            SystemDecorations = SystemDecorations.Full;
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = -1;
            ExtendClientAreaToDecorationsHint = true;
            if (!_snapHookAdded)
            {
                Win32Properties.AddWndProcHookCallback(this, SnapLayoutHook);
                _snapHookAdded = true;
            }
        }
        else if (custom && mac)
        {
            // The traffic lights stay, over the top of the sidebar; the sidebar moves down to make room for them.
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome |
                                          Avalonia.Platform.ExtendClientAreaChromeHints.OSXThickTitleBar;
            ExtendClientAreaTitleBarHeightHint = 44;
            ExtendClientAreaToDecorationsHint = true;
            _sidebarTopInset = 26;
        }
        else if (custom)
        {
            // Linux: the window manager draws nothing on top; Packwright's bar and thin edges move and resize it.
            ExtendClientAreaToDecorationsHint = false;
            SystemDecorations = SystemDecorations.None;
        }
        else
        {
            ExtendClientAreaToDecorationsHint = false;
            SystemDecorations = SystemDecorations.Full;
        }
        SetResizeEdges(custom && OperatingSystem.IsLinux());
        _compactSidebar = null;
        ApplySidebarMode(RootGrid.Bounds.Width);
        UpdateMaximizedLook();
    }

    private void ToggleMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaximizedLook()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = Geometry.Parse(maximized ? RestoreGeometry : MaximizeGeometry);
        ToolTip.SetTip(MaximizeButton, maximized ? "Restore" : "Maximise");
        // A maximised window reaches a little past the screen edges on Windows; keep the content on screen.
        RootGrid.Margin = _customChrome && maximized ? OffScreenMargin : default;
        if (_resizeLayer is not null) _resizeLayer.IsVisible = !maximized;
    }

    private void OnDragAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_customChrome || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && (source is Button or TextBox ||
                                          source.FindAncestorOfType<Button>() is not null ||
                                          source.FindAncestorOfType<TextBox>() is not null)) return;
        if (e.ClickCount == 2)
        {
            if (!OperatingSystem.IsMacOS()) ToggleMaximized();
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
        e.Handled = true;
    }

    private void OpenSearch()
    {
        if (_titleMode == TitleMode.Compact && !_searchOpen)
        {
            _searchOpen = true;
            ApplyTitleLayout();
        }
        TitleSearch.Focus();
        TitleSearch.SelectAll();
    }

    private void CloseSearch()
    {
        _searchOpen = false;
        ApplyTitleLayout();
    }

    /// <summary>
    /// Fits the bar to its width: everything when there is room, then without the page summary, then only the page name
    /// and a search button that opens the search across the whole bar.
    /// </summary>
    private void ApplyTitleMode(double width)
    {
        if (width <= 0) return;
        double captions = CaptionButtons.IsVisible ? 138 : 0;
        double room = width - captions - 32;
        double chip = _chipWanted ? Math.Max(TaskChip.DesiredSize.Width, 190) + 8 : 0;
        double title = Math.Max(PageTitle.DesiredSize.Width, 70);
        double summary = PageSummary.Text is { Length: > 0 } text ? text.Length * 7 + 10 : 0;
        // The search sits in the middle, so each side needs room for the wider of the two.
        double search = 240 + 32;
        TitleMode mode = search + 2 * Math.Max(title + summary, chip) <= room ? TitleMode.Full
            : search + 2 * Math.Max(title, chip) <= room ? TitleMode.NoSummary
            : TitleMode.Compact;
        if (mode == _titleMode && (_searchOpen || TitleSearch.Width == SearchWidth(room, title, chip))) return;
        _titleMode = mode;
        if (mode != TitleMode.Compact) _searchOpen = false;
        TitleSearch.Width = SearchWidth(room, title, chip);
        ApplyTitleLayout();
    }

    private static double SearchWidth(double room, double title, double chip) =>
        Math.Clamp(room - 2 * Math.Max(title, chip) - 32, 240, 420);

    private void ApplyTitleLayout()
    {
        bool compact = _titleMode == TitleMode.Compact;
        PageSummary.IsVisible = _titleMode == TitleMode.Full;
        if (compact && _searchOpen)
        {
            // The search takes the whole bar until it is closed (Escape, or leaving it empty).
            PageHeading.IsVisible = TitleRight.IsVisible = false;
            TitleSearch.IsVisible = true;
            Grid.SetColumn(TitleSearch, 0);
            Grid.SetColumnSpan(TitleSearch, 3);
            TitleSearch.Width = double.NaN;
            TitleSearch.Margin = new Thickness(0);
            TitleSearch.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            return;
        }
        PageHeading.IsVisible = TitleRight.IsVisible = true;
        Grid.SetColumn(TitleSearch, 1);
        Grid.SetColumnSpan(TitleSearch, 1);
        TitleSearch.Margin = new Thickness(16, 0);
        TitleSearch.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        TitleSearch.IsVisible = !compact;
        SearchIconButton.IsVisible = compact;
        SearchKey.IsVisible = !compact && !TitleSearch.IsFocused;
        UpdateTaskChip();
    }

    /// <summary>The page name and a short line about it.</summary>
    private void UpdatePageHeading()
    {
        int page = Array.FindIndex(_nav, button => button.IsChecked == true);
        PageTitle.Text = page switch
        {
            0 => "Library", 1 => "Tools", 2 => "Tasks", 3 => "Health", 4 => "Log", 5 => "Settings", _ => "About"
        };
        string summary = string.Empty;
        if (page == 0)
        {
            (int shown, int total) = LibraryPane.Counts;
            summary = total == 0 ? string.Empty
                : shown == total ? $"{total:N0} title{(total == 1 ? "" : "s")}"
                : $"{shown:N0} of {total:N0} titles";
        }
        else if (page == 2)
        {
            IReadOnlyList<QueuedPackageTask> tasks = AppServices.Instance.Queue.Tasks;
            int running = tasks.Count(task => task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling);
            int queued = tasks.Count(task => task.Status == PackageTaskStatus.Queued);
            summary = running + queued == 0 ? string.Empty : $"{running} running · {queued} queued";
        }
        if (PageSummary.Text != summary) PageSummary.Text = summary;
    }

    /// <summary>Running tasks in the title bar: how many, how fast and about how long, plus the line along the top.</summary>
    private void UpdateTaskChip()
    {
        IReadOnlyList<QueuedPackageTask> tasks = AppServices.Instance.Queue.Tasks;
        QueuedPackageTask[] running = tasks.Where(task => task.Status is PackageTaskStatus.Running or PackageTaskStatus.Cancelling).ToArray();
        int queued = tasks.Count(task => task.Status == PackageTaskStatus.Queued);
        int active = running.Length + queued;

        DateTime now = DateTime.UtcNow;
        foreach (string gone in _taskMeters.Keys.Where(id => running.All(task => task.Id != id)).ToList()) _taskMeters.Remove(gone);
        double rate = 0;
        TimeSpan? left = null;
        foreach (QueuedPackageTask task in running)
        {
            if (task.Progress.TotalBytes <= 0) continue;
            if (!_taskMeters.TryGetValue(task.Id, out TransferRateMeter? meter)) _taskMeters[task.Id] = meter = new TransferRateMeter();
            long done = Math.Clamp(task.Progress.CurrentBytes, 0, task.Progress.TotalBytes);
            meter.Update(task.Progress.Stage ?? string.Empty, done, task.Progress.TotalBytes, now);
            rate += meter.BytesPerSecond ?? 0;
            if (meter.Remaining(done, task.Progress.TotalBytes) is { } remaining && (left is null || remaining > left)) left = remaining;
        }

        string text = active == 1 ? "1 task" : $"{active} tasks";
        if (rate > 0) text += $" · {TransferRateMeter.FormatRate(rate)}";
        if (left is { } time) text += $" · {TransferRateMeter.FormatDuration(time)} left";
        TaskChipText.Text = text;
        _chipWanted = active > 0;
        TaskChip.IsVisible = active > 0 && _titleMode != TitleMode.Compact;
        ToolTip.SetTip(TaskChip, left is null ? "Open Tasks" : "Open Tasks. The time is for the step each task is on now.");

        TaskLine.IsVisible = running.Length > 0;
        if (running.Length > 0)
        {
            double percent = running.Average(task => task.Progress.TaskPercent);
            TaskLine.IsIndeterminate = percent <= 0;
            TaskLine.IsActive = true;
            TaskLine.Value = percent * 100;
        }
        else TaskLine.IsActive = TaskLine.IsIndeterminate = false;
    }

    // ---- Windows: snap layouts on our own maximise button ----

    private const uint WmNcHitTest = 0x0084, WmNcMouseMove = 0x00A0, WmNcLButtonDown = 0x00A1, WmNcLButtonUp = 0x00A2,
        WmNcLButtonDblClk = 0x00A3, WmNcMouseLeave = 0x02A2, WmMouseMove = 0x0200;
    private const int HtMaxButton = 9;

    /// <summary>
    /// Windows 11 shows its snap layouts only for a window's maximise button, which it finds by asking the window what
    /// is under the pointer. Answering "the maximise button" over ours brings them back; the clicks and hover that
    /// Windows then sends as non-client messages are handled here so the button still looks and works the same.
    /// </summary>
    private IntPtr SnapLayoutHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_customChrome || !CaptionButtons.IsVisible) return IntPtr.Zero;
        switch (msg)
        {
            case WmNcHitTest:
                if (OverMaximize(lParam))
                {
                    handled = true;
                    return HtMaxButton;
                }
                break;
            case WmNcMouseMove:
                // Left to Windows as well: it is what opens the snap layouts after a moment over the button.
                SetMaximizeHover(wParam == HtMaxButton);
                if (wParam == HtMaxButton) TrackNonClientLeave(hwnd);
                break;
            case WmNcMouseLeave:
            case WmMouseMove:
                SetMaximizeHover(false);
                break;
            case WmNcLButtonDown:
            case WmNcLButtonDblClk:
                if (wParam == HtMaxButton)
                {
                    // Windows does not reliably send the matching button-up for a non-client button that the window
                    // handles itself, so the press is the click, as with a title bar double-click.
                    MaximizeButton.Classes.Set("pressed", false);
                    Dispatcher.UIThread.Post(ToggleMaximized);
                    handled = true;
                }
                break;
            case WmNcLButtonUp:
                if (wParam == HtMaxButton) handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private bool OverMaximize(IntPtr lParam)
    {
        if (!MaximizeButton.IsEffectivelyVisible) return false;
        long value = lParam.ToInt64();
        var screen = new PixelPoint((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
        Point point = this.PointToClient(screen);
        if (MaximizeButton.TranslatePoint(default, this) is not { } origin) return false;
        return new Rect(origin, MaximizeButton.Bounds.Size).Contains(point);
    }

    private void SetMaximizeHover(bool hover)
    {
        if (MaximizeButton.Classes.Contains("hover") == hover) return;
        MaximizeButton.Classes.Set("hover", hover);
        if (!hover) MaximizeButton.Classes.Set("pressed", false);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct TrackMouseEventInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Window;
        public uint HoverTime;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventInfo info);

    /// <summary>Asks Windows to say when the pointer leaves the non-client maximise button, to clear its hover look.</summary>
    private static void TrackNonClientLeave(IntPtr hwnd)
    {
        const uint TmeLeave = 0x2, TmeNonClient = 0x10;
        var info = new TrackMouseEventInfo
        {
            Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<TrackMouseEventInfo>(),
            Flags = TmeLeave | TmeNonClient,
            Window = hwnd
        };
        TrackMouseEvent(ref info);
    }

    // ---- Linux: thin edges to resize a window that has no frame ----

    private void SetResizeEdges(bool on)
    {
        if (!on)
        {
            if (_resizeLayer is not null) _resizeLayer.IsVisible = false;
            return;
        }
        if (_resizeLayer is null)
        {
            _resizeLayer = new Panel();
            const double edge = 5;
            void Add(WindowEdge direction, StandardCursorType cursor, Avalonia.Layout.HorizontalAlignment h,
                Avalonia.Layout.VerticalAlignment v, double width, double height)
            {
                var grip = new Border
                {
                    Background = Brushes.Transparent, Cursor = new Cursor(cursor),
                    HorizontalAlignment = h, VerticalAlignment = v,
                    Width = width, Height = height
                };
                grip.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                    BeginResizeDrag(direction, e);
                    e.Handled = true;
                };
                _resizeLayer.Children.Add(grip);
            }
            var (left, right, center) = (Avalonia.Layout.HorizontalAlignment.Left, Avalonia.Layout.HorizontalAlignment.Right,
                Avalonia.Layout.HorizontalAlignment.Stretch);
            var (top, bottom, middle) = (Avalonia.Layout.VerticalAlignment.Top, Avalonia.Layout.VerticalAlignment.Bottom,
                Avalonia.Layout.VerticalAlignment.Stretch);
            Add(WindowEdge.West, StandardCursorType.LeftSide, left, middle, edge, double.NaN);
            Add(WindowEdge.East, StandardCursorType.RightSide, right, middle, edge, double.NaN);
            Add(WindowEdge.North, StandardCursorType.TopSide, center, top, double.NaN, edge);
            Add(WindowEdge.South, StandardCursorType.BottomSide, center, bottom, double.NaN, edge);
            Add(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, left, top, edge * 2, edge * 2);
            Add(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, right, top, edge * 2, edge * 2);
            Add(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, left, bottom, edge * 2, edge * 2);
            Add(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, right, bottom, edge * 2, edge * 2);
            // The window's content becomes a panel holding the page and, over it, the edges.
            Content = null;
            Content = new Panel { Children = { RootGrid, _resizeLayer } };
        }
        _resizeLayer.IsVisible = WindowState != WindowState.Maximized;
    }
}
