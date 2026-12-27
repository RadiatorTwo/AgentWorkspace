using AgentWorkspace.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgentWorkspace.Desktop.Views;

public sealed partial class ChatView : UserControl
{
    private ChatViewModel? _vm;
    private bool _stick = true;
    private bool _scrollQueued;

    public ChatView()
    {
        InitializeComponent();
        InputBox.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Scroll.ScrollChanged += OnScrollChanged;
        // The last rows get their real height only when they are shown, which can move the end further down: go there as well.
        Scroll.AddHandler(ChatItemsPanel.JumpedToEndEvent, (_, _) => { _stick = true; OnContentGrew(); });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.ContentGrew -= OnContentGrew;
        _vm = DataContext as ChatViewModel;
        _stick = true;
        if (_vm != null) { _vm.ContentGrew += OnContentGrew; OnContentGrew(); }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm != null) _vm.ContentGrew -= OnContentGrew;
        _vm = null;
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_vm == null && DataContext is ChatViewModel vm) { _vm = vm; vm.ContentGrew += OnContentGrew; OnContentGrew(); }
    }

    /// <summary>Follows new output only while the user is at the end; reading older messages is never interrupted.</summary>
    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // A jump to the end is pending: what the layout does to the offset until then is not the user scrolling.
        // Loading a long history moves the offset into the middle in the same pass that sets the extent.
        if (_scrollQueued) return;
        // Content grew; not a user scroll. Only the rows on screen are measured, so the extent is an estimate that still
        // changes after the jump to the end: follow it.
        if (e.ExtentDelta.Y != 0 && e.OffsetDelta.Y == 0) { OnContentGrew(); return; }
        _stick = Scroll.Offset.Y >= Scroll.Extent.Height - Scroll.Viewport.Height - 48;
    }

    private void OnContentGrew()
    {
        if (!_stick || _scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() => { _scrollQueued = false; if (_stick) Scroll.ScrollToEnd(); }, DispatcherPriority.Loaded);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            _vm?.SendCommand.Execute(null);
        }
        else if (e.Key == Key.Escape && _vm is { IsBusy: true })
        {
            e.Handled = true;
            _vm.InterruptCommand.Execute(null);
        }
    }
}
