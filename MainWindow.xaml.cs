using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodeXUsageFloat.Interop;
using CodeXUsageFloat.Models;
using CodeXUsageFloat.Services;
using CodeXUsageFloat.ViewModels;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfPoint = System.Windows.Point;
using WpfCursor = System.Windows.Input.Cursor;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace CodeXUsageFloat;

public partial class MainWindow : Window
{
    [Flags]
    private enum ResizeDirection
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 4,
        Bottom = 8,
    }

    private readonly IUsageProvider _provider;
    private readonly SettingsService _settingsService;
    private readonly StartupService _startupService = new();
    private readonly MainViewModel _viewModel = new();
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _snapTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };

    private const double FullDesignWidth = 880;
    private const double FullDesignHeight = 310;
    private const double FullToWidgetWidth = 620;

    private AppSettings _settings;
    private HwndSource? _source;
    private Forms.NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _trayAppIcon;
    private Rect _freeformBounds;
    private DisplayMode _mode = DisplayMode.Full;
    private EdgeDock _edge = EdgeDock.None;
    private bool _settingsVisibleBeforeEdge;
    private bool _isLocked;
    private bool _allowShutdown;
    private bool _suppressWindowEvents;
    private bool _refreshing;
    private bool _isDragging;
    private bool _isResizing;
    private bool _isNormalizingWidgetSize;
    private double _dragStartLeft;
    private double _dragStartTop;
    private WpfPoint _dragStartScreen;
    private WpfPoint _resizeStartScreen;
    private Rect _resizeStartBounds;
    private ResizeDirection _resizeDirection;
    private bool _isWindowAnimating;
    private bool _isApplyingSettings;
    private bool _isRestoringWindowState;
    private bool _loginUiLoggedIn;
    private bool _loginUiBusy;
    private double _appliedWindowScale = 1.0;
    private int _windowAnimationVersion;
    private CancellationTokenSource? _refreshCancellation;
    private CancellationTokenSource? _loginCancellation;

    public MainWindow(IUsageProvider provider, SettingsService settingsService)
    {
        InitializeComponent();
        _provider = provider;
        _settingsService = settingsService;
        _settings = settingsService.Load();
        DataContext = _viewModel;

        _refreshTimer.Tick += RefreshTimer_Tick;
        _snapTimer.Tick += SnapTimer_Tick;
        _snapTimer.Stop();
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    public void AllowShutdown() => _allowShutdown = true;

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // The first size/location pass must not be interpreted as a user drag.
        // Without this guard, LocationChanged can arm the snap timer while the
        // window is still being created at (0, 0), which immediately converts
        // the fresh full card into an edge strip.
        _suppressWindowEvents = true;
        _settings.WindowScale = Math.Clamp(_settings.WindowScale, 0.8, 1.4);
        SynchronizeStartupRegistration();
        // Start from the design size and apply the persisted window scale to
        // the native window bounds. Content and border remain one layout.
        Width = 880 * _settings.WindowScale;
        Height = 310 * _settings.WindowScale;
        ApplySettingsToUi();
        CreateTrayIcon();
        Topmost = true;
        NativeMethods.SetTopMost(this, true);

        if (double.IsNaN(Left) || double.IsNaN(Top) || Left == 0 && Top == 0)
        {
            var area = NativeMethods.GetWorkingArea(this);
            var width = Math.Min(Width, area.Width - 24);
            var height = Math.Min(Height, area.Height - 24);
            Width = Math.Max(MinWidth, width);
            Height = Math.Max(MinHeight, height);
            Left = Math.Max(area.Left + 12, area.Right - Width - 48);
            Top = Math.Max(area.Top + 12, area.Top + 48);
        }

        _freeformBounds = new Rect(Left, Top, Width, Height);
        if (_settings.StartWidgetMode) SetMode(DisplayMode.Widget);

        // StaticResource bindings can be evaluated before the first dark-theme
        // layout pass. Reapply after WPF has loaded the visual tree so System
        // theme colors are correct on the very first frame.
        await Dispatcher.InvokeAsync(() =>
        {
            ApplyTheme();
            ApplyAppearanceValues();
            ApplySettingsTypography();
            UpdateCardClip();
        }, DispatcherPriority.Render);

        await RefreshAsync();
        ConfigureRefreshTimer();
        _snapTimer.Stop();
        _suppressWindowEvents = false;
        MaybeEnterWidgetForNarrowWindow();
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (_settings.Theme != "System") return;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ApplyTheme));
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _source = (HwndSource)PresentationSource.FromVisual(this)!;
        _source.AddHook(WindowProc);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (_isRestoringWindowState || WindowState == WindowState.Normal) return;

        // A borderless utility window must never enter the OS maximize/minimize
        // state. Windows 11 can still request it while a drag reaches the top
        // edge; restore the last application-owned bounds immediately so the
        // visual root cannot be left clipped inside a maximized client area.
        _isRestoringWindowState = true;
        try
        {
            WindowState = WindowState.Normal;
            _windowAnimationVersion++;
            ClearWindowBoundsAnimation();
            _isWindowAnimating = false;

            var fallback = new Rect(Left, Top, ActualWidth, ActualHeight);
            var bounds = _mode == DisplayMode.Edge
                ? GetEdgeBounds(_edge)
                : _freeformBounds.Width > 0 && _freeformBounds.Height > 0
                    ? _freeformBounds
                    : fallback;
            ApplyWindowBounds(bounds);
        }
        finally
        {
            _isRestoringWindowState = false;
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowShutdown)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _refreshCancellation?.Cancel();
        _loginCancellation?.Cancel();
        _refreshTimer.Stop();
        _snapTimer.Stop();
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        (_provider as IDisposable)?.Dispose();
        _trayIcon?.Dispose();
        _trayAppIcon?.Dispose();
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == NativeMethods.WmNcHitTest)
        {
            handled = true;
            if (_isLocked)
            {
                return new IntPtr(IsLockButtonHit(NativeMethods.GetCursorPosition())
                    ? NativeMethods.HtClient
                    : NativeMethods.HtTransparent);
            }

            // Keep the unlocked window in the normal client area. This stops
            // WindowChrome/Windows 11 from taking over a drag near the top
            // edge and opening Snap Layouts or changing the window size.
            return new IntPtr(NativeMethods.HtClient);
        }
        return IntPtr.Zero;
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs e) => await RefreshAsync();

    private void SnapTimer_Tick(object? sender, EventArgs e)
    {
        _snapTimer.Stop();
        if (_suppressWindowEvents || _isDragging || _isLocked || !_settings.SnapToEdge || _mode == DisplayMode.Edge || !IsVisible) return;

        var area = NativeMethods.GetWorkingArea(this);
        var bounds = new Rect(Left, Top, Width, Height);
        const double snapDistance = 24;

        // Test the window rectangle against the monitor edge, rather than
        // comparing only its top-left corner. During a fast drag the window
        // can cross the edge, making Left/Top negative (or placing Right/
        // Bottom beyond the work area). In that state the old Abs(...) test
        // incorrectly concluded that the window was far from the edge.
        var candidates = new List<(EdgeDock Edge, double Distance)>();
        if (bounds.Left <= area.Left + snapDistance && bounds.Right > area.Left - snapDistance)
        {
            candidates.Add((EdgeDock.Left, Math.Abs(bounds.Left - area.Left)));
        }
        if (bounds.Right >= area.Right - snapDistance && bounds.Left < area.Right + snapDistance)
        {
            candidates.Add((EdgeDock.Right, Math.Abs(bounds.Right - area.Right)));
        }
        if (bounds.Top <= area.Top + snapDistance && bounds.Bottom > area.Top - snapDistance)
        {
            candidates.Add((EdgeDock.Top, Math.Abs(bounds.Top - area.Top)));
        }
        if (bounds.Bottom >= area.Bottom - snapDistance && bounds.Top < area.Bottom + snapDistance)
        {
            candidates.Add((EdgeDock.Bottom, Math.Abs(bounds.Bottom - area.Bottom)));
        }

        var edge = candidates.OrderBy(candidate => candidate.Distance)
            .Select(candidate => candidate.Edge)
            .FirstOrDefault();
        if (edge == EdgeDock.None) return;

        _freeformBounds = bounds;
        SetMode(DisplayMode.Edge, edge);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_suppressWindowEvents && _mode == DisplayMode.Full && IsLoaded)
        {
            _freeformBounds = new Rect(Left, Top, Width, Height);
        }

        if (!_suppressWindowEvents && !_isNormalizingWidgetSize && !_isResizing && _mode == DisplayMode.Widget && IsLoaded)
        {
            var size = Math.Clamp(Math.Max(Width, Height), 180 * CurrentWindowScale, 620 * CurrentWindowScale);
            if (Math.Abs(Width - size) > 0.1 || Math.Abs(Height - size) > 0.1)
            {
                _isNormalizingWidgetSize = true;
                try
                {
                    Width = size;
                    Height = size;
                }
                finally
                {
                    _isNormalizingWidgetSize = false;
                }
            }
        }

        UpdateCardClip();
    }

    private void WindowSurface_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCardClip();

    private void UpdateCardClip()
    {
        if (CardBorder.ActualWidth <= 0 || CardBorder.ActualHeight <= 0) return;
        var radius = GetCurrentCardRadius();
        CardBorder.Clip = new RectangleGeometry(new Rect(0, 0, CardBorder.ActualWidth, CardBorder.ActualHeight), radius, radius);
    }

    private void MaybeEnterWidgetForNarrowWindow()
    {
        if (!IsLoaded || _mode != DisplayMode.Full || _isResizing || _isWindowAnimating || _suppressWindowEvents) return;
        if (Width > FullToWidgetWidth * CurrentWindowScale) return;

        _freeformBounds = new Rect(Left, Top, Width, Height);
        SetMode(DisplayMode.Widget);
    }

    private double GetCurrentCardRadius() => _mode == DisplayMode.Edge
        ? 8
        : Math.Clamp(_settings.CornerRadius, 16, 48);

    private double CurrentWindowScale => Math.Clamp(_settings.WindowScale, 0.8, 1.4);
    private void ApplyWindowConstraintsForMode()
    {
        var scale = CurrentWindowScale;
        switch (_mode)
        {
            case DisplayMode.Widget:
                MinWidth = 180 * scale;
                MinHeight = 180 * scale;
                MaxWidth = 620 * scale;
                MaxHeight = 620 * scale;
                break;
            case DisplayMode.Edge:
                MinWidth = 1;
                MinHeight = 1;
                MaxWidth = 1400 * scale;
                MaxHeight = 620 * scale;
                break;
            default:
                MinWidth = 520 * scale;
                MinHeight = 240 * scale;
                MaxWidth = 1400 * scale;
                MaxHeight = 620 * scale;
                break;
        }
    }

    private void ApplyWindowScale(double scale)
    {
        scale = Math.Clamp(scale, 0.8, 1.4);
        var previousScale = Math.Clamp(_appliedWindowScale, 0.8, 1.4);

        _settings.WindowScale = scale;
        ApplyWindowConstraintsForMode();

        if (!IsLoaded || Math.Abs(previousScale - scale) < 0.0001)
        {
            _appliedWindowScale = scale;
            return;
        }

        var centerX = Left + Width / 2;
        var centerY = Top + Height / 2;
        var requestedFactor = scale / previousScale;
        // Keep the current aspect ratio. Applying Min/Max independently to
        // width and height is what previously turned a wide card into a
        // nearly square window when the scale slider reached a boundary.
        var minFactor = Math.Max(MinWidth / Width, MinHeight / Height);
        var maxFactor = Math.Min(MaxWidth / Width, MaxHeight / Height);
        var factor = minFactor <= maxFactor
            ? Math.Clamp(requestedFactor, minFactor, maxFactor)
            : requestedFactor;
        var width = Width * factor;
        var height = Height * factor;

        _windowAnimationVersion++;
        ClearWindowBoundsAnimation();
        _isWindowAnimating = false;
        _suppressWindowEvents = true;
        try
        {
            ApplyWindowBounds(new Rect(centerX - width / 2, centerY - height / 2, width, height));
            if (_mode == DisplayMode.Full)
            {
                _freeformBounds = new Rect(Left, Top, Width, Height);
            }
        }
        finally
        {
            _suppressWindowEvents = false;
        }

        _appliedWindowScale = scale;
        MaybeEnterWidgetForNarrowWindow();
    }

    private void ApplyCardRadius()
    {
        var radius = GetCurrentCardRadius();
        CardBorder.CornerRadius = new CornerRadius(radius);
        SettingsView.CornerRadius = new CornerRadius(radius);
        UpdateCardClip();
    }

    private bool CanResizeWindow() =>
        !_isLocked &&
        !_isWindowAnimating &&
        (_mode == DisplayMode.Full || _mode == DisplayMode.Widget) &&
        ResizeMode == ResizeMode.CanResize &&
        IsLoaded;

    private bool IsLockButtonHit(WpfPoint screenPoint)
    {
        return IsButtonHit(LockButton, screenPoint) || IsButtonHit(WidgetLockButton, screenPoint);
    }

    private static bool IsButtonHit(System.Windows.Controls.Button button, WpfPoint screenPoint)
    {
        if (button.Visibility != Visibility.Visible || button.ActualWidth <= 0 || button.ActualHeight <= 0) return false;
        var topLeft = button.PointToScreen(new WpfPoint(0, 0));
        var bottomRight = button.PointToScreen(new WpfPoint(button.ActualWidth, button.ActualHeight));
        return new Rect(topLeft, bottomRight).Contains(screenPoint);
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isLocked || _isResizing || e.ChangedButton != MouseButton.Left || IsInteractiveSurface(e.OriginalSource as DependencyObject)) return;

        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragStartScreen = ScreenToLogical(NativeMethods.GetCursorPosition());
        _isDragging = true;
        try
        {
            // Do not enter WPF's native DragMove loop here. Windows 11 treats
            // that loop as a caption drag and opens Snap Layouts at the top
            // edge, which can maximize this borderless window and interrupt
            // the custom resize/snap state. A client-side move keeps control
            // inside the app and lets our own edge snap run on mouse-up.
            CaptureMouse();
        }
        catch (InvalidOperationException)
        {
            EndDrag();
        }

        e.Handled = true;
    }

    private void Window_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging || _isLocked || e.LeftButton != MouseButtonState.Pressed) return;

        var current = ScreenToLogical(NativeMethods.GetCursorPosition());
        ApplyWindowBounds(new Rect(
            _dragStartLeft + current.X - _dragStartScreen.X,
            _dragStartTop + current.Y - _dragStartScreen.Y,
            Width,
            Height));
        e.Handled = true;
    }

    private void Window_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging || e.ChangedButton != MouseButton.Left) return;
        EndDrag();
        e.Handled = true;
    }

    private void Window_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDragging) EndDrag();
    }

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb thumb ||
            !CanResizeWindow() ||
            !Enum.TryParse(thumb.Tag?.ToString(), true, out ResizeDirection direction) ||
            direction == ResizeDirection.None)
        {
            e.Handled = true;
            return;
        }

        BeginResize(direction);
        e.Handled = true;
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_isResizing) return;
        UpdateResize(ScreenToLogical(NativeMethods.GetCursorPosition()));
        e.Handled = true;
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        EndResize();
        e.Handled = true;
    }

    private void BeginResize(ResizeDirection direction)
    {
        _isResizing = true;
        _resizeDirection = direction;
        _resizeStartScreen = ScreenToLogical(NativeMethods.GetCursorPosition());
        _resizeStartBounds = new Rect(Left, Top, Width, Height);
        _isDragging = false;
        Cursor = GetResizeCursor(direction);
    }

    private void UpdateResize(WpfPoint currentScreen)
    {
        var deltaX = currentScreen.X - _resizeStartScreen.X;
        var deltaY = currentScreen.Y - _resizeStartScreen.Y;

        if (_mode == DisplayMode.Widget)
        {
            UpdateWidgetResize(deltaX, deltaY);
            return;
        }

        UpdateFullResize(deltaX, deltaY);
    }

    private void UpdateFullResize(double deltaX, double deltaY)
    {
        var start = _resizeStartBounds;
        var right = start.Right;
        var bottom = start.Bottom;
        var hasLeft = _resizeDirection.HasFlag(ResizeDirection.Left);
        var hasRight = _resizeDirection.HasFlag(ResizeDirection.Right);
        var hasTop = _resizeDirection.HasFlag(ResizeDirection.Top);
        var hasBottom = _resizeDirection.HasFlag(ResizeDirection.Bottom);
        var hasHorizontal = hasLeft || hasRight;
        var hasVertical = hasTop || hasBottom;
        var aspectRatio = FullDesignWidth / FullDesignHeight;

        var desiredWidth = start.Width;
        var desiredHeight = start.Height;
        if (hasLeft) desiredWidth = right - (start.Left + deltaX);
        else if (hasRight) desiredWidth = start.Width + deltaX;
        if (hasTop) desiredHeight = bottom - (start.Top + deltaY);
        else if (hasBottom) desiredHeight = start.Height + deltaY;

        // The full card is a wide, single-row composition. Keep that ratio
        // while the native constraints allow it; at the compact boundary the
        // existing Full -> Widget hand-off may temporarily use the full-mode
        // minimum height before switching to the square layout on mouse-up.
        var width = hasVertical && !hasHorizontal
            ? desiredHeight * aspectRatio
            : hasHorizontal
                ? (hasVertical ? Math.Max(desiredWidth, desiredHeight * aspectRatio) : desiredWidth)
                : start.Width;
        var minWidth = MinWidth;
        var maxWidth = Math.Min(MaxWidth, MaxHeight * aspectRatio);
        width = Math.Clamp(width, minWidth, maxWidth);
        var height = width / aspectRatio;
        if (height < MinHeight) height = MinHeight;
        if (height > MaxHeight) height = MaxHeight;

        var left = hasLeft ? right - width
            : hasRight ? start.Left
            : start.Left + (start.Width - width) / 2;
        var top = hasTop ? bottom - height
            : hasBottom ? start.Top
            : start.Top + (start.Height - height) / 2;

        ApplyWindowBounds(new Rect(left, top, width, height));
    }

    private void UpdateWidgetResize(double deltaX, double deltaY)
    {
        var start = _resizeStartBounds;
        var right = start.Right;
        var bottom = start.Bottom;
        var desiredWidth = start.Width;
        var desiredHeight = start.Height;

        if (_resizeDirection.HasFlag(ResizeDirection.Left)) desiredWidth = right - (start.Left + deltaX);
        else if (_resizeDirection.HasFlag(ResizeDirection.Right)) desiredWidth = start.Width + deltaX;
        if (_resizeDirection.HasFlag(ResizeDirection.Top)) desiredHeight = bottom - (start.Top + deltaY);
        else if (_resizeDirection.HasFlag(ResizeDirection.Bottom)) desiredHeight = start.Height + deltaY;

        var hasHorizontal = _resizeDirection.HasFlag(ResizeDirection.Left) || _resizeDirection.HasFlag(ResizeDirection.Right);
        var hasVertical = _resizeDirection.HasFlag(ResizeDirection.Top) || _resizeDirection.HasFlag(ResizeDirection.Bottom);
        var size = hasHorizontal ? desiredWidth : desiredHeight;
        if (hasHorizontal && hasVertical)
        {
            size = Math.Max(desiredWidth, desiredHeight);
        }

        size = Math.Clamp(size, MinWidth, MaxWidth);
        var left = _resizeDirection.HasFlag(ResizeDirection.Left) ? right - size : start.Left;
        var top = _resizeDirection.HasFlag(ResizeDirection.Top) ? bottom - size : start.Top;
        ApplyWindowBounds(new Rect(left, top, size, size));
    }

    private void EndResize()
    {
        if (!_isResizing) return;
        _isResizing = false;
        _resizeDirection = ResizeDirection.None;
        Cursor = WpfCursors.Arrow;
        if (_mode == DisplayMode.Full)
        {
            _freeformBounds = new Rect(Left, Top, Width, Height);
            MaybeEnterWidgetForNarrowWindow();
        }
    }

    private static WpfCursor GetResizeCursor(ResizeDirection direction) => direction switch
    {
        ResizeDirection.Left or ResizeDirection.Right => WpfCursors.SizeWE,
        ResizeDirection.Top or ResizeDirection.Bottom => WpfCursors.SizeNS,
        ResizeDirection.Left | ResizeDirection.Top or ResizeDirection.Right | ResizeDirection.Bottom => WpfCursors.SizeNWSE,
        ResizeDirection.Right | ResizeDirection.Top or ResizeDirection.Left | ResizeDirection.Bottom => WpfCursors.SizeNESW,
        _ => WpfCursors.Arrow,
    };

    private void EndDrag()
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (Mouse.Captured == this) Mouse.Capture(null);

        var moved = Math.Abs(Left - _dragStartLeft) > 3 || Math.Abs(Top - _dragStartTop) > 3;
        if (moved && _mode != DisplayMode.Edge && !_isLocked && _settings.SnapToEdge)
        {
            _snapTimer.Stop();
            _snapTimer.Start();
        }
        else if (moved && _mode == DisplayMode.Edge)
        {
            // Dragging a docked strip away from the edge is an explicit request
            // to return to the last freeform position.
            RestoreFreeform();
        }
        else if (!moved && _mode == DisplayMode.Widget)
        {
            SetMode(DisplayMode.Full);
        }
        else if (!moved && _mode == DisplayMode.Edge)
        {
            RestoreFreeform();
        }
    }

    private WpfPoint ScreenToLogical(WpfPoint screen)
    {
        var source = PresentationSource.FromVisual(this);
        var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return transform.Transform(screen);
    }

    private static bool IsInteractiveSurface(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase ||
                source is System.Windows.Controls.ComboBox ||
                source is System.Windows.Controls.ComboBoxItem ||
                source is System.Windows.Controls.Slider ||
                source is System.Windows.Controls.Primitives.TextBoxBase ||
                source is System.Windows.Controls.Primitives.ScrollBar ||
                source is Thumb)
            {
                return true;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private void Slider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || e.OriginalSource is not DependencyObject source) return;

        // Clicking the thumb must remain the normal WPF drag interaction.
        // Only clicking the track should jump directly to that position.
        if (FindVisualParent<Thumb>(source) is not null) return;

        if (slider.Template.FindName("PART_Track", slider) is not Track track ||
            track.ActualWidth <= 0 || track.ActualHeight <= 0)
        {
            return;
        }

        var point = e.GetPosition(track);
        var thumbWidth = track.Thumb?.ActualWidth > 0 ? track.Thumb.ActualWidth : 16;
        var thumbHeight = track.Thumb?.ActualHeight > 0 ? track.Thumb.ActualHeight : 16;
        double ratio;

        if (slider.Orientation == System.Windows.Controls.Orientation.Vertical)
        {
            var usable = Math.Max(1, track.ActualHeight - thumbHeight);
            ratio = Math.Clamp((track.ActualHeight - thumbHeight / 2 - point.Y) / usable, 0, 1);
        }
        else
        {
            var usable = Math.Max(1, track.ActualWidth - thumbWidth);
            ratio = Math.Clamp((point.X - thumbWidth / 2) / usable, 0, 1);
        }

        if (slider.IsDirectionReversed) ratio = 1 - ratio;
        slider.Value = slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
        slider.Focus();
        e.Handled = true;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        RefreshButton.IsEnabled = false;
        _refreshCancellation?.Cancel();
        _refreshCancellation = new CancellationTokenSource();
        try
        {
            _viewModel.StatusMessage = "正在同步 CodeX…";
            var snapshot = await _provider.GetSnapshotAsync(_refreshCancellation.Token);
            _viewModel.Apply(snapshot);
            UpdateSnapshotUi(snapshot);
        }
        catch (OperationCanceledException)
        {
            // A newer refresh superseded this one.
        }
        catch (Exception exception)
        {
            var snapshot = UsageSnapshot.Empty($"同步失败：{exception.Message}");
            _viewModel.Apply(snapshot);
            UpdateSnapshotUi(snapshot);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _refreshing = false;
        }
    }

    private void UpdateSnapshotUi(UsageSnapshot snapshot)
    {
        var fiveHour = snapshot.FiveHourWindow;
        var weekly = snapshot.WeeklyWindow;
        var percent = _settings.EdgeUsageWindow == EdgeUsageWindow.Weekly
            ? weekly?.RemainingPercent ?? snapshot.RemainingPercent
            : fiveHour?.RemainingPercent ?? snapshot.RemainingPercent;
        var fiveHourText = FormatPercent(fiveHour?.RemainingPercent);
        var weeklyText = FormatPercent(weekly?.RemainingPercent);
        var percentText = FormatPercent(percent);
        var ringBrush = GetRingBrush(percent);
        var weeklyBrush = GetRingBrush(weekly?.RemainingPercent);

        MainRing.Value = fiveHour?.RemainingPercent ?? percent ?? 0;
        MainWeeklyRing.Value = weekly?.RemainingPercent ?? 0;
        WidgetRing.Value = fiveHour?.RemainingPercent ?? percent ?? 0;
        WidgetWeeklyRing.Value = weekly?.RemainingPercent ?? 0;
        MainRing.ProgressBrush = ringBrush;
        MainWeeklyRing.ProgressBrush = weeklyBrush;
        WidgetRing.ProgressBrush = ringBrush;
        WidgetWeeklyRing.ProgressBrush = weeklyBrush;
        HorizontalEdgeProgress.Foreground = ringBrush;
        VerticalEdgeProgress.Foreground = ringBrush;

        MainPercentText.Text = fiveHourText;
        MainWeeklyPercentText.Text = weeklyText;
        WidgetPercentText.Text = fiveHourText;
        WidgetWeeklyPercentText.Text = weeklyText;
        var hasFiveHour = fiveHour is not null;
        var hasWeekly = weekly is not null;
        MainWeeklyRing.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        WidgetWeeklyRing.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        MainWeeklyPercentText.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        MainWeeklyLabel.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        WidgetWeeklyPercentText.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        WidgetWeeklyLabel.Visibility = hasWeekly && hasFiveHour ? Visibility.Visible : Visibility.Collapsed;
        MainFiveHourLabel.Text = hasFiveHour ? "五小时" : "周额度";
        WidgetFiveHourLabel.Text = hasFiveHour ? "五小时" : "周额度";
        if (!hasFiveHour && hasWeekly)
        {
            MainRing.Value = weekly!.RemainingPercent ?? 0;
            MainRing.ProgressBrush = weeklyBrush;
            WidgetRing.Value = weekly.RemainingPercent ?? 0;
            WidgetRing.ProgressBrush = weeklyBrush;
            MainPercentText.Text = weeklyText;
            WidgetPercentText.Text = weeklyText;
        }
        RemainingText.Text = $"剩余 {percentText}";
        HorizontalEdgePercent.Text = percentText;
        VerticalEdgePercent.Text = percentText;
        HorizontalEdgeProgress.Value = percent ?? 0;
        VerticalEdgeProgress.Value = percent ?? 0;

        var planText = PlanText(snapshot.Plan);
        HeaderTitle.Text = string.IsNullOrWhiteSpace(planText)
            ? "Codex"
            : $"Codex · {planText}";
        UpdateProfileUi(snapshot);
        ModelText.Text = string.IsNullOrWhiteSpace(snapshot.ModelName) ? "Codex CLI" : snapshot.ModelName;
        FooterText.Text = $"可用重置次数：{(snapshot.AvailableResetCount?.ToString() ?? "—")} · 更新于 {snapshot.UpdatedAt.LocalDateTime:yyyy/MM/dd HH:mm}";
        CreditsText.Text = snapshot.CreditsRemaining.HasValue ? $"credit {snapshot.CreditsRemaining.Value:0.##}" : string.Empty;
        var fiveHourResetText = FormatReset(fiveHour?.ResetAt);
        var weeklyResetText = FormatReset(weekly?.ResetAt);
        var resetParts = new List<string>();
        if (hasFiveHour) resetParts.Add($"五小时 {fiveHourText} · {fiveHourResetText}");
        if (hasWeekly) resetParts.Add($"周额度 {weeklyText} · {weeklyResetText}");
        ResetSummaryText.Text = string.Join("  |  ", resetParts);
        var cycleParts = new List<string>();
        if (hasFiveHour) cycleParts.Add($"五小时重置 {fiveHourResetText}");
        if (hasWeekly) cycleParts.Add($"周额度重置 {weeklyResetText}");
        CycleText.Text = string.Join(" · ", cycleParts);
        var widgetParts = new List<string>();
        if (hasFiveHour) widgetParts.Add($"五小时 · {fiveHourResetText}");
        if (hasWeekly) widgetParts.Add($"周额度 · {weeklyResetText}");
        WidgetResetText.Text = string.Join("   ", widgetParts);
        var useWeekly = _settings.EdgeUsageWindow == EdgeUsageWindow.Weekly && hasWeekly || !hasFiveHour;
        var selectedResetText = useWeekly ? weeklyResetText : fiveHourResetText;
        HorizontalEdgeReset.Text = $"{(useWeekly ? "周额度" : "五小时")} · {selectedResetText}";
        VerticalEdgeReset.Text = selectedResetText;
        // Authentication state belongs to Settings, beside the auth action.
        // Keep the main card focused on usage/sync state instead of duplicating
        // login errors in the overview.
        StatusText.Text = snapshot.Source != UsageSource.None
            ? "正在监听 Codex"
            : "等待同步";
        StatusText.Foreground = snapshot.Source != UsageSource.None
            ? GetResourceBrush("SuccessBrush")
            : GetResourceBrush("MutedBrush");
        UpdateLoginUi(snapshot);
    }

    private static string FormatPercent(int? percent) => percent.HasValue ? $"{percent}%" : "—";

    private static string FormatReset(DateTimeOffset? resetAt) => resetAt.HasValue ? FormatRelative(resetAt.Value) : "等待同步";

    private string EdgeUsageLabel() => _settings.EdgeUsageWindow == EdgeUsageWindow.Weekly ? "周额度" : "五小时";

    private static bool IsLoggedInSnapshot(UsageSnapshot snapshot)
    {
        if (snapshot.Source != UsageSource.None) return true;
        return snapshot.Warning?.StartsWith("已登录", StringComparison.Ordinal) == true;
    }

    private void UpdateLoginUi(UsageSnapshot snapshot)
    {
        var isLoggedIn = IsLoggedInSnapshot(snapshot);
        if (isLoggedIn)
        {
            var accountName = string.IsNullOrWhiteSpace(snapshot.AccountName) ? "已连接账户" : snapshot.AccountName;
            var hasError = snapshot.Warning is not null;
            SetLoginUi(
                loggedIn: true,
                busy: false,
                state: $"已连接 · {accountName}",
                hint: hasError ? snapshot.Warning! : "账户已连接，额度会按设定频率自动刷新。",
                isError: hasError);
            return;
        }

        var warning = snapshot.Warning;
        var state = warning?.Contains("未找到 codex", StringComparison.OrdinalIgnoreCase) == true
            ? "未检测到 Codex CLI"
            : "未登录 Codex";
        SetLoginUi(
            loggedIn: false,
            busy: false,
            state: state,
            hint: warning ?? "点击“登录”打开官方授权流程，完成后自动同步额度。",
            isError: warning is not null && !warning.Contains("尚未登录", StringComparison.Ordinal));
    }

    private void SetLoginUi(bool loggedIn, bool busy, string state, string hint, bool isError = false)
    {
        _loginUiLoggedIn = loggedIn;
        _loginUiBusy = busy;
        AuthActionButton.IsEnabled = !busy;
        AuthActionButton.Content = busy
            ? (loggedIn ? "退出中…" : "登录中…")
            : (loggedIn ? "退出登录" : "登录");
        AuthActionButton.ToolTip = loggedIn
            ? "退出当前 Codex 登录，不会删除外观设置"
            : "使用官方授权流程登录 Codex";
        AuthActionButton.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, loggedIn ? "退出 Codex 登录" : "登录 Codex");
        LoginStateText.Text = state;
        LoginStateHintText.Text = hint;
        LoginStateText.Foreground = isError ? GetResourceBrush("WarningBrush") : GetResourceBrush("InkBrush");
        LoginStateHintText.Foreground = isError ? GetResourceBrush("WarningBrush") : GetResourceBrush("MutedBrush");
    }

    private void UpdateProfileUi(UsageSnapshot snapshot)
    {
        var accountName = string.IsNullOrWhiteSpace(snapshot.AccountName) || snapshot.AccountName == "未登录"
            ? "Codex 账户"
            : snapshot.AccountName;
        var displayName = string.IsNullOrWhiteSpace(_settings.CustomAccountName)
            ? accountName
            : _settings.CustomAccountName.Trim();

        AccountNameText.Text = displayName;
        if (string.IsNullOrWhiteSpace(_settings.CustomAvatarPath) || !File.Exists(_settings.CustomAvatarPath))
        {
            AvatarImage.Source = null;
            AvatarImage.Visibility = Visibility.Collapsed;
            ProjectLogoImage.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(_settings.CustomAvatarPath, UriKind.Absolute);
            image.DecodePixelWidth = 120;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            AvatarImage.Source = image;
            AvatarImage.Visibility = Visibility.Visible;
            ProjectLogoImage.Visibility = Visibility.Collapsed;
        }
        catch
        {
            AvatarImage.Source = null;
            AvatarImage.Visibility = Visibility.Collapsed;
            ProjectLogoImage.Visibility = Visibility.Visible;
        }
    }

    private void ConfigureRefreshTimer()
    {
        _refreshTimer.Stop();
        if (_settings.RefreshMinutes <= 0) return;
        _refreshTimer.Interval = TimeSpan.FromMinutes(_settings.RefreshMinutes);
        _refreshTimer.Start();
    }

    private void ApplySettingsToUi()
    {
        _isApplyingSettings = true;
        try
        {
            _settings.Opacity = Math.Clamp(_settings.Opacity, 0.8, 1.0);
            Opacity = _settings.Opacity;
            CardBorder.CornerRadius = new CornerRadius(Math.Clamp(_settings.CornerRadius, 16, 48));
            _appliedWindowScale = CurrentWindowScale;
            ApplyWindowConstraintsForMode();

            LaunchOnStartToggle.IsChecked = _settings.LaunchOnStart;
            SnapToEdgeToggle.IsChecked = _settings.SnapToEdge;
            StartWidgetToggle.IsChecked = _settings.StartWidgetMode;
            CustomNameTextBox.Text = _settings.CustomAccountName;
            OpacitySlider.Value = _settings.Opacity * 100;
            OpacityValueText.Text = $"{Math.Round(_settings.Opacity * 100)}%";
            RefreshIntervalCombo.SelectedIndex = _settings.RefreshMinutes switch { 1 => 0, 5 => 1, _ => 2 };
            EdgeUsageWindowCombo.SelectedIndex = _settings.EdgeUsageWindow == EdgeUsageWindow.Weekly ? 1 : 0;
            ThemeCombo.SelectedIndex = _settings.Theme switch { "Dark" => 1, "System" => 2, _ => 0 };
            CornerRadiusSlider.Value = _settings.CornerRadius;
            WindowScaleSlider.Value = _settings.WindowScale * 100;
            ApplyTheme();
            ApplyAppearanceValues();
            ApplyColorButton(HighColorButton, _settings.HighColor);
            ApplyColorButton(MidColorButton, _settings.MidColor);
            ApplyColorButton(LowColorButton, _settings.LowColor);
            HighThresholdSlider.Value = _settings.HighThreshold;
            LowThresholdSlider.Value = _settings.LowThreshold;
            UpdateThresholdLabels();
            UpdateTrayMenu();
            SaveSettings();
        }
        finally
        {
            _isApplyingSettings = false;
        }
    }

    private WpfBrush GetRingBrush(int? percent)
    {
        var color = percent is null
            ? _settings.HighColor
            : percent >= _settings.HighThreshold ? _settings.HighColor
            : percent >= _settings.LowThreshold ? _settings.MidColor
            : _settings.LowColor;
        return ParseBrush(color);
    }

    private static SolidColorBrush ParseBrush(string hex)
    {
        try
        {
            var color = (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(hex)!;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Colors.Orange);
        }
    }

    private static string PlanText(PlanTier plan) => plan switch
    {
        PlanTier.Free => "Free",
        PlanTier.Go => "Go",
        PlanTier.Plus => "Plus",
        PlanTier.Pro => "Pro",
        PlanTier.Pro5x => "Pro 5x",
        PlanTier.Pro20x => "Pro 20x",
        PlanTier.Business => "Business",
        PlanTier.Edu => "Edu",
        PlanTier.Enterprise => "Enterprise",
        _ => string.Empty,
    };

    private static string FormatRelative(DateTimeOffset value)
    {
        var delta = value - DateTimeOffset.Now;
        if (delta.TotalDays >= 1) return $"{(int)delta.TotalDays}天 {delta.Hours}小时 {delta.Minutes}分钟";
        if (delta.TotalHours >= 1) return $"{(int)delta.TotalHours}小时 {delta.Minutes}分钟";
        return $"{Math.Max(1, (int)delta.TotalMinutes)}分钟";
    }

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == DisplayMode.Edge) RestoreFreeform();
        else if (_mode == DisplayMode.Full) SetMode(DisplayMode.Widget);
        else SetMode(DisplayMode.Full);
    }

    private void SetMode(DisplayMode mode, EdgeDock edge = EdgeDock.None)
    {
        if (mode == DisplayMode.Full)
        {
            RestoreFreeform();
            return;
        }

        if (_mode == DisplayMode.Full && mode != DisplayMode.Edge)
        {
            _freeformBounds = new Rect(Left, Top, Width, Height);
        }
        if (_mode == DisplayMode.Edge && mode != DisplayMode.Edge)
        {
            _freeformBounds = _freeformBounds.Width > 0
                ? _freeformBounds
                : new Rect(Left, Top, 880 * CurrentWindowScale, 310 * CurrentWindowScale);
        }

        _windowAnimationVersion++;
        _suppressWindowEvents = true;
        if (mode == DisplayMode.Edge)
        {
            _settingsVisibleBeforeEdge = SettingsView.Visibility == Visibility.Visible;
        }
        _mode = mode;
        _edge = edge;
        ApplyCardRadius();
        FullView.Visibility = Visibility.Collapsed;
        WidgetView.Visibility = mode == DisplayMode.Widget ? Visibility.Visible : Visibility.Collapsed;
        EdgeView.Visibility = mode == DisplayMode.Edge ? Visibility.Visible : Visibility.Collapsed;
        if (mode == DisplayMode.Edge)
        {
            // Edge mode renders the compact main-page strip. Keep the settings
            // page state so it can be restored after dragging the strip away.
            SettingsView.Visibility = Visibility.Collapsed;
        }
        ResizeThumbLayer.Visibility = mode == DisplayMode.Edge ? Visibility.Collapsed : Visibility.Visible;
        ResizeThumbLayer.IsHitTestVisible = mode != DisplayMode.Edge && !_isLocked;

        MinWidth = 1;
        MinHeight = 1;
        MaxWidth = 1400;
        MaxHeight = 620;
        ResizeMode = ResizeMode.NoResize;
        Rect target;
        if (mode == DisplayMode.Widget)
        {
            target = GetCenteredBounds(262, 262);
        }
        else
        {
            HorizontalEdgeView.Visibility = edge is EdgeDock.Top or EdgeDock.Bottom ? Visibility.Visible : Visibility.Collapsed;
            VerticalEdgeView.Visibility = edge is EdgeDock.Left or EdgeDock.Right ? Visibility.Visible : Visibility.Collapsed;
            target = GetEdgeBounds(edge);
        }

        AnimateWindowBounds(target, () =>
        {
            if (_mode == DisplayMode.Widget)
            {
                ApplyWindowConstraintsForMode();
                ResizeMode = ResizeMode.CanResize;
            }

            _suppressWindowEvents = false;
        });
    }

    private void RestoreFreeform(Action? completed = null)
    {
        // A settings command can arrive from the tray while the native window
        // is already at edge-strip height even if the mode flag was refreshed
        // by Windows. Treat that geometry as compact and restore it as well.
        if (_mode == DisplayMode.Full && !_isWindowAnimating && Height >= FullDesignHeight * CurrentWindowScale * 0.7)
        {
            completed?.Invoke();
            return;
        }

        _windowAnimationVersion++;
        _suppressWindowEvents = true;
        _mode = DisplayMode.Full;
        _edge = EdgeDock.None;
        ApplyCardRadius();
        FullView.Visibility = _settingsVisibleBeforeEdge ? Visibility.Collapsed : Visibility.Visible;
        WidgetView.Visibility = Visibility.Collapsed;
        EdgeView.Visibility = Visibility.Collapsed;
        HorizontalEdgeView.Visibility = Visibility.Collapsed;
        VerticalEdgeView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = _settingsVisibleBeforeEdge ? Visibility.Visible : Visibility.Collapsed;
        _settingsVisibleBeforeEdge = false;
        ResizeThumbLayer.Visibility = Visibility.Visible;
        ResizeThumbLayer.IsHitTestVisible = !_isLocked;

        // Allow the compact mode to grow back before restoring full-mode minimums.
        MinWidth = 1;
        MinHeight = 1;
        MaxWidth = 1400;
        MaxHeight = 620;
        ResizeMode = ResizeMode.CanResize;
        var bounds = _freeformBounds.Width > 0
            ? _freeformBounds
            : new Rect(Left, Top, 880 * CurrentWindowScale, 310 * CurrentWindowScale);
        AnimateWindowBounds(bounds, () =>
        {
            ApplyWindowConstraintsForMode();
            _suppressWindowEvents = false;
            // The resize thumbs sit above the content (ZIndex=100). Keep
            // them completely out of the hit-test tree while settings are
            // shown; otherwise they can swallow clicks on ComboBoxes and
            // buttons after the restore animation completes.
            if (SettingsView.Visibility == Visibility.Visible)
            {
                ResizeThumbLayer.Visibility = Visibility.Collapsed;
                ResizeThumbLayer.IsHitTestVisible = false;
            }
            completed?.Invoke();
        });
    }

    private Rect GetCenteredBounds(double width, double height)
    {
        var area = NativeMethods.GetWorkingArea(this);
        var scale = CurrentWindowScale;
        width *= scale;
        height *= scale;
        return new Rect(
            Math.Clamp(Left + (Width - width) / 2, area.Left + 12, area.Right - width - 12),
            Math.Clamp(Top + (Height - height) / 2, area.Top + 12, area.Bottom - height - 12),
            width,
            height);
    }

    private Rect GetEdgeBounds(EdgeDock edge)
    {
        var area = NativeMethods.GetWorkingArea(this);
        // CardBorder is inset by 12 DIPs to leave room for its shadow. Move
        // that transparent inset outside the work area when docked so the
        // visible strip itself sits flush against the desktop edge.
        // The window bounds must include that inset and the 1 DIP border on
        // both sides. The previous 270x48/48x180 values were outer bounds,
        // leaving only about 24 DIP of usable height for a horizontal strip.
        const double cardInset = 12;
        // Keep docked strips fixed and readable. Their outer bounds include
        // the CardBorder shadow margin; the usable content area is roughly
        // 362x28 horizontally and 32x192 vertically.
        const double horizontalWidth = 370;
        const double horizontalHeight = 56;
        const double verticalWidth = 60;
        const double verticalHeight = 220;

        if (edge is EdgeDock.Top or EdgeDock.Bottom)
        {
            return new Rect(
                Math.Clamp(Left, area.Left, area.Right - horizontalWidth),
                edge == EdgeDock.Top
                    ? area.Top - cardInset
                    : area.Bottom - horizontalHeight + cardInset,
                horizontalWidth,
                horizontalHeight);
        }

        return new Rect(
            edge == EdgeDock.Left
                ? area.Left - cardInset
                : area.Right - verticalWidth + cardInset,
            Math.Clamp(Top, area.Top, area.Bottom - verticalHeight),
            verticalWidth,
            verticalHeight);
    }

    private void AnimateWindowBounds(Rect target, Action? completed)
    {
        var version = _windowAnimationVersion;
        var from = new Rect(Left, Top, Width, Height);
        ClearWindowBoundsAnimation();

        if (!_settings.AnimateChanges || !IsLoaded)
        {
            ApplyWindowBounds(target);
            _isWindowAnimating = false;
            completed?.Invoke();
            return;
        }

        _isWindowAnimating = true;
        var duration = new Duration(TimeSpan.FromMilliseconds(190));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var finished = false;

        void Finish()
        {
            if (finished || version != _windowAnimationVersion) return;
            finished = true;
            ClearWindowBoundsAnimation();
            ApplyWindowBounds(target);
            _isWindowAnimating = false;
            completed?.Invoke();
        }

        var widthAnimation = new DoubleAnimation(from.Width, target.Width, duration) { EasingFunction = easing };
        var heightAnimation = new DoubleAnimation(from.Height, target.Height, duration) { EasingFunction = easing };
        var leftAnimation = new DoubleAnimation(from.Left, target.Left, duration) { EasingFunction = easing };
        var topAnimation = new DoubleAnimation(from.Top, target.Top, duration) { EasingFunction = easing };
        heightAnimation.Completed += (_, _) => Finish();

        BeginAnimation(LeftProperty, leftAnimation, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(TopProperty, topAnimation, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(WidthProperty, widthAnimation, HandoffBehavior.SnapshotAndReplace);
        BeginAnimation(HeightProperty, heightAnimation, HandoffBehavior.SnapshotAndReplace);
    }

    private void ClearWindowBoundsAnimation()
    {
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
    }

    private void ApplyWindowBounds(Rect bounds)
    {
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private void LockButton_Click(object sender, RoutedEventArgs e) => ToggleLock();

    private void ToggleLock()
    {
        _isLocked = !_isLocked;
        Topmost = true;
        NativeMethods.SetTopMost(this, true);
        var lockToolTip = _isLocked ? "已锁定 · 点击此图标解锁" : "锁定悬浮窗";
        var lockBackground = _isLocked ? GetResourceBrush("LockActiveBrush") : System.Windows.Media.Brushes.Transparent;
        LockButton.ToolTip = lockToolTip;
        LockButton.Background = lockBackground;
        WidgetLockButton.ToolTip = lockToolTip;
        WidgetLockButton.Background = lockBackground;
        ResizeThumbLayer.IsHitTestVisible = !_isLocked && _mode != DisplayMode.Edge;
        StatusText.Text = _isLocked ? "悬浮窗已锁定 · 点击锁图标解锁" : (_viewModel.Snapshot.Warning ?? "正在监听 Codex");
        UpdateTrayMenu();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        void ShowSettings()
        {
            SettingsView.Visibility = Visibility.Visible;
            FullView.Visibility = Visibility.Collapsed;
            WidgetView.Visibility = Visibility.Collapsed;
            EdgeView.Visibility = Visibility.Collapsed;
            System.Windows.Controls.Panel.SetZIndex(CardBorder, 200);
            ResizeThumbLayer.Visibility = Visibility.Collapsed;
            ResizeThumbLayer.IsHitTestVisible = false;
        }

        // The edge strip is only 56 DIPs tall. Always validate/restore the
        // freeform geometry before revealing settings so the page can never
        // be clipped inside a compact dock window.
        RestoreFreeform(ShowSettings);
    }

    private void BackSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsView.Visibility = Visibility.Collapsed;
        if (_mode == DisplayMode.Widget) WidgetView.Visibility = Visibility.Visible;
        else if (_mode == DisplayMode.Edge) EdgeView.Visibility = Visibility.Visible;
        else FullView.Visibility = Visibility.Visible;
        System.Windows.Controls.Panel.SetZIndex(CardBorder, 0);
        ResizeThumbLayer.Visibility = _mode == DisplayMode.Edge ? Visibility.Collapsed : Visibility.Visible;
        ResizeThumbLayer.IsHitTestVisible = !_isLocked && _mode != DisplayMode.Edge;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

    private async void AuthActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_loginUiBusy) return;
        if (_loginUiLoggedIn)
        {
            await LogoutAsync();
        }
        else
        {
            await LoginAsync();
        }
    }

    private async Task LoginAsync()
    {
        if (_loginCancellation is not null) return;

        _loginCancellation = new CancellationTokenSource();
        SetLoginUi(false, true, "正在登录 Codex…", "请在浏览器完成授权，返回后会自动确认并同步额度。", false);
        try
        {
            await _provider.StartLoginAsync(_loginCancellation.Token);
            SetLoginUi(true, true, "登录成功，正在同步额度…", "正在读取账户和额度信息。", false);
            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            SetLoginUi(false, false, "登录已取消", "可以重新点击“登录”开始授权。", false);
        }
        catch (Exception exception)
        {
            SetLoginUi(false, false, "登录失败", exception.Message, true);
        }
        finally
        {
            _loginCancellation.Dispose();
            _loginCancellation = null;
        }
    }

    private async Task LogoutAsync()
    {
        if (_loginCancellation is not null) return;

        SetLoginUi(true, true, "正在退出 Codex 登录…", "正在清除当前 Codex 会话。", false);
        try
        {
            await _provider.LogoutAsync();
            var snapshot = UsageSnapshot.Empty("已退出登录");
            _viewModel.Apply(snapshot);
            UpdateSnapshotUi(snapshot);
            SetLoginUi(false, false, "未登录 Codex", "已退出登录；外观和自定义资料已保留。", false);
        }
        catch (OperationCanceledException)
        {
            SetLoginUi(true, false, "已登录 Codex", "退出登录已取消，没有改变当前登录状态。", false);
        }
        catch (Exception exception)
        {
            SetLoginUi(true, false, "退出登录失败", exception.Message, true);
        }
    }

    private void OpenUsagePageButton_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://chatgpt.com/codex/settings/usage") { UseShellExecute = true });
    }

    private void LaunchOnStartToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = LaunchOnStartToggle.IsChecked == true;
        try
        {
            _startupService.SetEnabled(enabled);
            _settings.LaunchOnStart = enabled;
        }
        catch (Exception exception)
        {
            LaunchOnStartToggle.IsChecked = !enabled;
            System.Windows.MessageBox.Show(
                this,
                $"无法修改开机自启动设置：{exception.Message}",
                "开机自启动",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        SaveSettings();
    }

    private void SynchronizeStartupRegistration()
    {
        try
        {
            // Keep the Windows startup entry aligned with the persisted option
            // on every launch, including first launch and after an app update.
            _startupService.SetEnabled(_settings.LaunchOnStart);
        }
        catch (Exception exception)
        {
            // HKCU normally does not require elevation. If it is unavailable,
            // do not leave the UI claiming that startup registration worked.
            Debug.WriteLine($"Unable to configure Windows startup: {exception}");
            _settings.LaunchOnStart = false;
        }
    }

    private void SnapToEdgeToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.SnapToEdge = SnapToEdgeToggle.IsChecked == true;
        if (!_settings.SnapToEdge && _mode == DisplayMode.Edge)
        {
            RestoreFreeform();
        }
        SaveSettings();
    }

    private void StartWidgetToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.StartWidgetMode = StartWidgetToggle.IsChecked == true;
        SaveSettings();
    }

    private void CustomNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        _settings.CustomAccountName = CustomNameTextBox.Text.Trim();
        SaveSettings();
        UpdateProfileUi(_viewModel.Snapshot);
    }

    private void ChooseAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "选择头像",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;

        _settings.CustomAvatarPath = dialog.FileName;
        SaveSettings();
        UpdateProfileUi(_viewModel.Snapshot);
    }

    private void ResetProfileButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.CustomAccountName = string.Empty;
        _settings.CustomAvatarPath = string.Empty;
        CustomNameTextBox.Text = string.Empty;
        SaveSettings();
        UpdateProfileUi(_viewModel.Snapshot);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        _settings.Opacity = Math.Clamp(OpacitySlider.Value / 100, 0.8, 1);
        Opacity = _settings.Opacity;
        OpacityValueText.Text = $"{Math.Round(_settings.Opacity * 100)}%";
        SaveSettings();
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isApplyingSettings || ThemeCombo.SelectedItem is not ComboBoxItem item) return;
        _settings.Theme = item.Tag?.ToString() ?? "Light";
        ApplyTheme();
        SaveSettings();
    }

    private void CornerRadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        _settings.CornerRadius = CornerRadiusSlider.Value;
        ApplyAppearanceValues();
        SaveSettings();
    }

    private void WindowScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        ApplyWindowScale(WindowScaleSlider.Value / 100);
        WindowScaleValueText.Text = $"{Math.Round(_settings.WindowScale * 100)}%";
        SaveSettings();
    }

    private void HighThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        _settings.HighThreshold = Math.Clamp((int)Math.Round(HighThresholdSlider.Value), 50, 90);
        UpdateThresholdLabels();
        UpdateSnapshotUi(_viewModel.Snapshot);
        SaveSettings();
    }

    private void LowThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isApplyingSettings) return;
        _settings.LowThreshold = Math.Clamp((int)Math.Round(LowThresholdSlider.Value), 10, 45);
        UpdateThresholdLabels();
        UpdateSnapshotUi(_viewModel.Snapshot);
        SaveSettings();
    }

    private void UpdateThresholdLabels()
    {
        HighThresholdValueText.Text = $"{_settings.HighThreshold}%";
        LowThresholdValueText.Text = $"{_settings.LowThreshold}%";
    }

    private void RefreshIntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isApplyingSettings || RefreshIntervalCombo.SelectedItem is not ComboBoxItem item || !int.TryParse(item.Tag?.ToString(), out var value)) return;
        _settings.RefreshMinutes = value;
        ConfigureRefreshTimer();
        SaveSettings();
    }

    private void EdgeUsageWindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isApplyingSettings || EdgeUsageWindowCombo.SelectedItem is not ComboBoxItem item) return;
        _settings.EdgeUsageWindow = item.Tag?.ToString() == "Weekly" ? EdgeUsageWindow.Weekly : EdgeUsageWindow.FiveHour;
        UpdateSnapshotUi(_viewModel.Snapshot);
        SaveSettings();
    }

    private void HighColorButton_Click(object sender, RoutedEventArgs e) => ChooseColor(HighColorButton, "充足状态", value => _settings.HighColor = value);
    private void MidColorButton_Click(object sender, RoutedEventArgs e) => ChooseColor(MidColorButton, "注意状态", value => _settings.MidColor = value);
    private void LowColorButton_Click(object sender, RoutedEventArgs e) => ChooseColor(LowColorButton, "紧张状态", value => _settings.LowColor = value);

    private void ChooseColor(WpfButton button, string stateLabel, Action<string> assign)
    {
        var initial = button.Tag?.ToString() ?? _settings.HighColor;
        var dark = _settings.Theme == "Dark" ||
                   _settings.Theme == "System" && (Resources["CardBrush"] as SolidColorBrush)?.Color.R < 128;
        var dialog = new ColorPickerWindow(initial, stateLabel, dark) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var value = dialog.SelectedColorHex;
        assign(value);
        ApplyColorButton(button, value);
        UpdateSnapshotUi(_viewModel.Snapshot);
        SaveSettings();
    }

    private static void ApplyColorButton(WpfButton button, string value)
    {
        button.Tag = value;
        button.Background = ParseBrush(value);
        button.Foreground = button.TryFindResource("InkBrush") as WpfBrush ?? System.Windows.Media.Brushes.Black;
    }

    private void SaveSettings()
    {
        try { _settingsService.Save(_settings); } catch { }
    }

    private void ApplyAppearanceValues()
    {
        ApplyCardRadius();
        MainRing.StrokeThickness = 12;
        MainWeeklyRing.StrokeThickness = 9;
        WidgetRing.StrokeThickness = 12;
        WidgetWeeklyRing.StrokeThickness = 8;
        MainRing.InvalidateVisual();
        MainWeeklyRing.InvalidateVisual();
        WidgetRing.InvalidateVisual();
        WidgetWeeklyRing.InvalidateVisual();
        CornerRadiusValueText.Text = $"{Math.Round(_settings.CornerRadius)}px";
        WindowScaleValueText.Text = $"{Math.Round(_settings.WindowScale * 100)}%";
        UpdateCardClip();
    }

    private void ApplySettingsTypography()
    {
        foreach (var text in FindVisualChildren<TextBlock>(SettingsView))
        {
            // Settings used to be authored mostly at 10–12px. Keep the
            // original hierarchy, but make every tier readable on a normal
            // Windows desktop and make the result deterministic on reload.
            text.FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");
            text.FontSize = text.FontSize switch
            {
                <= 10.5 => 12,
                <= 11.5 => 13,
                <= 12.5 => 14,
                <= 15.5 => 16,
                <= 23 => 24,
                _ => text.FontSize,
            };
            text.FontWeight = text.FontWeight switch
            {
                var weight when weight == FontWeights.Normal => FontWeights.Medium,
                var weight when weight == FontWeights.Medium => FontWeights.SemiBold,
                var weight when weight == FontWeights.SemiBold => FontWeights.Bold,
                _ => text.FontWeight,
            };
        }

        foreach (var control in FindVisualChildren<System.Windows.Controls.Control>(SettingsView))
        {
            if (control is System.Windows.Controls.ComboBox or System.Windows.Controls.TextBox or System.Windows.Controls.Button)
            {
                control.FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Microsoft YaHei UI, Segoe UI");
                control.FontSize = Math.Max(13, control.FontSize);
                control.FontWeight = FontWeights.SemiBold;
            }
        }
    }

    private void ApplyTheme()
    {
        var dark = _settings.Theme switch
        {
            "Dark" => true,
            "System" => IsSystemDarkTheme(),
            _ => false,
        };
        SetResourceColor("CardBrush", dark ? "#1B1D1F" : "#FFFCF7");
        SetResourceColor("InkBrush", dark ? "#F4F1EB" : "#151515");
        SetResourceColor("MutedBrush", dark ? "#C6BEB2" : "#625D56");
        SetResourceColor("QuietBrush", dark ? "#9A938A" : "#8B857D");
        SetResourceColor("IconBrush", dark ? "#E4DCD0" : "#5F5A53");
        SetResourceColor("LineBrush", dark ? "#36383A" : "#E9E5DE");
        SetResourceColor("ControlBrush", dark ? "#292C2F" : "#F2EEE7");
        SetResourceColor("ControlHoverBrush", dark ? "#35383B" : "#E8E1D7");
        SetResourceColor("ControlPressedBrush", dark ? "#414448" : "#DED4C7");
        SetResourceColor("ControlBorderBrush", dark ? "#464A4D" : "#DED8CF");
        SetResourceColor("ToggleOffBrush", dark ? "#4A4D50" : "#DDD9D1");
        SetResourceColor("ToggleOnBrush", dark ? "#C87925" : "#F4B268");
        SetResourceColor("RingTrackBrush", dark ? "#34383B" : "#16A0A0A0");
        SetResourceColor("SectionBrush", dark ? "#232629" : "#FFFEFB");
        SetResourceColor("SectionBorderBrush", dark ? "#3A3E41" : "#E8E1D8");
        SetResourceColor("LockActiveBrush", dark ? "#4C3420" : "#FFE8CF");
        SetResourceColor("WarningBrush", dark ? "#E58B6D" : "#B95D43");
        SetResourceColor("SuccessBrush", dark ? "#5BD39D" : "#24A77B");
        SetResourceColor("AvatarBrush", dark ? "#203D35" : "#D9F0E5");
        SetResourceColor("AvatarBorderBrush", dark ? "#2C5B4B" : "#C8E7D9");
        SetResourceColor("AvatarInkBrush", dark ? "#75D4AE" : "#238764");
        var cardBrush = GetResourceBrush("CardBrush");
        var inkBrush = GetResourceBrush("InkBrush");
        var mutedBrush = GetResourceBrush("MutedBrush");
        var quietBrush = GetResourceBrush("QuietBrush");
        var iconBrush = GetResourceBrush("IconBrush");
        var lineBrush = GetResourceBrush("LineBrush");
        CardBorder.Background = cardBrush;
        SettingsView.Background = cardBrush;
        // The project logo already contains its own broken ring. Do not wrap
        // it in the old avatar background/border or it looks double-framed.
        AvatarFrame.Background = System.Windows.Media.Brushes.Transparent;
        AvatarFrame.BorderBrush = System.Windows.Media.Brushes.Transparent;
        AvatarFrame.BorderThickness = new Thickness(0);
        MainRing.TrackBrush = GetResourceBrush("RingTrackBrush");
        MainWeeklyRing.TrackBrush = GetResourceBrush("RingTrackBrush");
        WidgetRing.TrackBrush = GetResourceBrush("RingTrackBrush");
        WidgetWeeklyRing.TrackBrush = GetResourceBrush("RingTrackBrush");

        foreach (var text in FindVisualChildren<TextBlock>(this))
        {
            if (MatchesColor(text.Foreground, "#151515", "#F4F1EB")) text.Foreground = inkBrush;
            else if (MatchesColor(text.Foreground, "#6F6A63", "#625D56", "#B7B0A5", "#C6BEB2", "#88837C", "#B1AAA0")) text.Foreground = mutedBrush;
            else if (MatchesColor(text.Foreground, "#8B857D", "#9A938A", "#B7B2AA", "#817B73", "#B5B0A9", "#AAA49B")) text.Foreground = quietBrush;
        }

        foreach (var control in FindVisualChildren<System.Windows.Controls.Control>(this))
        {
            if (MatchesColor(control.Foreground, "#151515", "#F4F1EB")) control.Foreground = inkBrush;
        }

        foreach (var path in FindVisualChildren<System.Windows.Shapes.Path>(this))
        {
            if (MatchesColor(path.Stroke, "#5F5A53", "#6F6A63", "#76726C", "#88837C", "#B1AAA0", "#B7B0A5", "#C6BEB2")) path.Stroke = iconBrush;
        }

        foreach (var border in FindVisualChildren<Border>(this))
        {
            if (MatchesColor(border.Background, "#FFFCF7", "#1B1D1F")) border.Background = cardBrush;
            if (MatchesColor(border.BorderBrush, "#E9E5DE", "#36383A")) border.BorderBrush = lineBrush;
        }

        foreach (var progress in FindVisualChildren<System.Windows.Controls.ProgressBar>(this))
        {
            if (MatchesColor(progress.Background, "#E9E5DE", "#36383A")) progress.Background = lineBrush;
        }

        CardBorder.BorderBrush = ParseBrush(dark ? "#37393B" : "#EEE9E1");
        CardShadow.Color = (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(dark ? "#000000" : "#8D775C")!;
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value switch
            {
                int integer => integer == 0,
                uint unsignedInteger => unsignedInteger == 0,
                byte singleByte => singleByte == 0,
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private WpfBrush GetResourceBrush(string key) => Resources[key] as WpfBrush ?? ParseBrush("#000000");

    private static bool MatchesColor(WpfBrush? brush, params string[] values)
    {
        if (brush is not SolidColorBrush solid) return false;
        return values.Any(value =>
        {
            try
            {
                return solid.Color == (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(value)!;
            }
            catch
            {
                return false;
            }
        });
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is null) yield break;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private void SetResourceColor(string key, string hex)
    {
        var color = (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(hex)!;
        if (Resources[key] is SolidColorBrush brush && !brush.IsFrozen)
        {
            brush.Color = color;
        }
        else
        {
            Resources[key] = new SolidColorBrush(color);
        }
    }

    private void CreateTrayIcon()
    {
        _trayAppIcon = CreateTrayAppIcon();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayAppIcon,
            Visible = true,
            Text = "CodeX 用量浮窗",
        };
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
        UpdateTrayMenu();
    }

    private static System.Drawing.Icon CreateTrayAppIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/CodeXUsageFloat;component/Assets/Logo.ico", UriKind.Absolute));
        if (resource is null) return System.Drawing.SystemIcons.Application;

        using var source = new System.Drawing.Icon(resource.Stream);
        return (System.Drawing.Icon)source.Clone();
    }

    private void UpdateTrayMenu()
    {
        if (_trayIcon is null) return;
        _trayIcon.ContextMenuStrip?.Dispose();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 CodeX 用量", null, (_, _) => ShowFromTray());
        menu.Items.Add("设置", null, (_, _) => { ShowFromTray(); SettingsButton_Click(this, new RoutedEventArgs()); });
        menu.Items.Add(_isLocked ? "解锁悬浮窗" : "锁定悬浮窗", null, (_, _) => ToggleLock());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ((App)System.Windows.Application.Current).ExitApplication());
        _trayIcon.ContextMenuStrip = menu;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Topmost = true;
        NativeMethods.SetTopMost(this, true);
        Activate();
    }

    public void ActivateFromExternalLaunch() => ShowFromTray();
}
