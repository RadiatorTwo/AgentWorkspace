using System.ComponentModel;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace AgentWorkspace.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private MainViewModel? _vm;
    private double _left = 290, _right = 380, _bottom = 230;
    private bool _closing, _closed;
    private DispatcherTimer? _timer;
    private SettingsWindow? _settings;

    public MainWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => _vm?.Notifications.ExpireToasts());
        _timer.Start();
        Closing += OnClosing;
        EnableCopy(OutputList);
        EnableCopy(ActivityList);
        FollowEnd(OutputList);
        FollowEnd(ActivityList);
    }

    /// <summary>Log lists are not text boxes: rows are selected (Ctrl/Shift for several, Ctrl+A for all) and copied as plain text.</summary>
    private void EnableCopy(ListBox list)
    {
        list.SelectionMode = SelectionMode.Multiple;
        var copy = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        copy.Click += (_, _) => _ = CopyAsync(list, all: false);
        var copyAll = new MenuItem { Header = "Copy all" };
        copyAll.Click += (_, _) => _ = CopyAsync(list, all: true);
        var selectAll = new MenuItem { Header = "Select all", InputGesture = new KeyGesture(Key.A, KeyModifiers.Control) };
        selectAll.Click += (_, _) => list.SelectAll();
        list.ContextMenu = new ContextMenu { Items = { copy, copyAll, selectAll } };
        list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control) return;
            e.Handled = true;
            _ = CopyAsync(list, all: false);
        };
    }

    private async Task CopyAsync(ListBox list, bool all)
    {
        // Selection order is click order; copy in the order shown.
        var selected = all ? null : list.SelectedItems?.Cast<object>().ToHashSet();
        var text = string.Join(Environment.NewLine, list.Items.Cast<object>().Where(i => selected == null || selected.Contains(i)).Select(LineText));
        if (text.Length == 0 || Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception) { /* clipboard can be locked by another process; nothing to recover */ }
    }

    private static string LineText(object item) => item switch
    {
        OutputLine o => $"{o.Time} {o.Source} {o.Text}",
        ActivityItem a => $"{a.TimeText} {a.Source}: {a.Text}",
        _ => item.ToString() ?? "",
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) { _vm.PropertyChanged -= OnVmChanged; _vm.SettingsRequested -= ShowSettings; }
        _vm = DataContext as MainViewModel;
        if (_vm != null) { _vm.PropertyChanged += OnVmChanged; _vm.SettingsRequested += ShowSettings; ApplyPanels(); }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ShowLeft) or nameof(MainViewModel.ShowRight) or nameof(MainViewModel.ShowBottom)) ApplyPanels();
    }

    /// <summary>Restores the persisted layout once settings are loaded.</summary>
    public void ApplySavedLayout(AppSettings s)
    {
        _left = Math.Clamp(s.LeftWidth, 180, 700); _right = Math.Clamp(s.RightWidth, 220, 900); _bottom = Math.Clamp(s.BottomHeight, 100, 700);
        if (s.WindowWidth >= MinWidth && s.WindowHeight >= MinHeight && WindowState == WindowState.Normal) { Width = s.WindowWidth; Height = s.WindowHeight; }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
        ApplyPanels();
    }

    private void ApplyPanels()
    {
        if (_vm == null) return;
        var cols = Body.ColumnDefinitions; var rows = Center.RowDefinitions;
        if (LeftPane.IsVisible && cols[0].ActualWidth > 0) _left = cols[0].ActualWidth;
        if (RightPane.IsVisible && cols[4].ActualWidth > 0) _right = cols[4].ActualWidth;
        if (BottomPane.IsVisible && rows[2].ActualHeight > 0) _bottom = rows[2].ActualHeight;
        LeftPane.IsVisible = LeftSplitter.IsVisible = _vm.ShowLeft;
        RightPane.IsVisible = RightSplitter.IsVisible = _vm.ShowRight;
        BottomPane.IsVisible = BottomSplitter.IsVisible = _vm.ShowBottom;
        cols[0].Width = new GridLength(_vm.ShowLeft ? _left : 0); cols[1].Width = new GridLength(_vm.ShowLeft ? 4 : 0);
        cols[4].Width = new GridLength(_vm.ShowRight ? _right : 0); cols[3].Width = new GridLength(_vm.ShowRight ? 4 : 0);
        rows[2].Height = new GridLength(_vm.ShowBottom ? _bottom : 0); rows[1].Height = new GridLength(_vm.ShowBottom ? 4 : 0);
    }

    private AppSettings CaptureLayout(AppSettings current)
    {
        var cols = Body.ColumnDefinitions; var rows = Center.RowDefinitions;
        if (LeftPane.IsVisible && cols[0].ActualWidth > 0) _left = cols[0].ActualWidth;
        if (RightPane.IsVisible && cols[4].ActualWidth > 0) _right = cols[4].ActualWidth;
        if (BottomPane.IsVisible && rows[2].ActualHeight > 0) _bottom = rows[2].ActualHeight;
        var normal = WindowState == WindowState.Normal;
        return current with { LeftWidth = _left, RightWidth = _right, BottomHeight = _bottom, WindowWidth = normal ? Width : current.WindowWidth, WindowHeight = normal ? Height : current.WindowHeight, WindowMaximized = WindowState == WindowState.Maximized };
    }

    /// <summary>
    /// Keeps a log list at its end while new lines arrive, but only while the user is at the end.
    /// Scrolling up stops following; scrolling back to the end resumes it.
    /// </summary>
    private static void FollowEnd(ListBox list)
    {
        var follow = true;
        list.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is not ScrollViewer sv) return;
            var max = sv.Extent.Height - sv.Viewport.Height;
            // New lines never move the offset up, so an upward move away from the end is the user reading older lines.
            // Content that fits has no position to lose.
            if (max <= 0 || sv.Offset.Y >= max - 4) follow = true;
            else if (e.OffsetDelta.Y < 0) follow = false;
            if (follow && max > sv.Offset.Y && (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0))
                Dispatcher.UIThread.Post(sv.ScrollToEnd, DispatcherPriority.Background);
        });
    }

    private void ShowSettings()
    {
        if (_vm == null) return;
        if (_settings != null) { _settings.Activate(); return; }
        var vm = new SettingsViewModel(_vm.Services, _vm);
        _settings = new SettingsWindow { DataContext = vm };
        _settings.Closed += (_, _) => { _settings = null; vm.Dispose(); };
        _settings.Show(this);
        _ = vm.LoadAsync();
    }

    /// <summary>Closing persists the layout and stops owned provider processes before the window goes away.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closed || _vm == null) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _timer?.Stop();
        try
        {
            var layout = CaptureLayout(_vm.Services.Settings.Current);
            await Task.Run(() => _vm.ShutdownAsync(layout)).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception) { /* shutdown must never keep the window open */ }
        _closed = true;
        Close();
    }
}
