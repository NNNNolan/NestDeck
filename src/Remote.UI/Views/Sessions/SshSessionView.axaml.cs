using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using TKCode.Arc;

namespace Remote.UI.Views.Sessions;

public partial class SshSessionView : UserControl
{
    private SshSessionTabViewModel? _session;
    private SshSessionTabViewModel? _subscribedSession;
    private SessionLayoutNode? _builtLayout;
    private readonly ConditionalWeakTable<SessionLayoutNode, Control> _layoutCache = new();
    private readonly List<Visual> _visibilityAncestors = [];
    private bool _attached;

    public SshSessionView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        LayoutScroll.SizeChanged += OnLayoutScrollSizeChanged;
        SizeChanged += OnViewSizeChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var session = DataContext as SshSessionTabViewModel;
        if (ReferenceEquals(session, _session))
        {
            return;
        }

        DetachSession();
        _session?.Monitor.SetHostActive(false);
        _session = session;
        AttachSession();
        RebuildLayout();
        UpdateMonitorActivity();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        SubscribeVisibilityChanges();
        AttachSession();
        UpdateMonitorActivity();
        if (_session is not null && !ReferenceEquals(_builtLayout, _session.RootLayout))
        {
            RebuildLayout();
        }
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UnsubscribeVisibilityChanges();
        DetachSession();
        UpdateMonitorActivity();
    }

    private void SubscribeVisibilityChanges()
    {
        if (_visibilityAncestors.Count > 0)
        {
            return;
        }

        PropertyChanged += OnVisibilityPropertyChanged;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnVisibilityPropertyChanged;
            _visibilityAncestors.Add(ancestor);
        }
    }

    private void UnsubscribeVisibilityChanges()
    {
        PropertyChanged -= OnVisibilityPropertyChanged;
        foreach (var ancestor in _visibilityAncestors)
        {
            ancestor.PropertyChanged -= OnVisibilityPropertyChanged;
        }

        _visibilityAncestors.Clear();
    }

    private void OnVisibilityPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty ||
            e.Property == Window.WindowStateProperty)
        {
            UpdateMonitorActivity();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SshSessionTabViewModel.RootLayout) &&
            !ReferenceEquals(_session?.RootLayout, _builtLayout))
        {
            RebuildLayout();
        }

        if (e.PropertyName == nameof(SshSessionTabViewModel.IsMonitorVisible))
        {
            UpdateMonitorActivity();
        }
    }

    private void RebuildLayout()
    {
        var layout = _session?.RootLayout;
        _builtLayout = layout;
        LayoutHost.Content = null;
        LayoutHost.Content = layout is { } current
            ? _layoutCache.GetValue(current, BuildLayout)
            : null;
        UpdateLayoutExtent();
    }

    private void OnLayoutScrollSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateLayoutExtent();
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var windowHeight =
            TopLevel.GetTopLevel(this)?.ClientSize.Height ??
            e.NewSize.Height;
        var windowWidth =
            TopLevel.GetTopLevel(this)?.ClientSize.Width ??
            e.NewSize.Width;
        MonitorDockHost.Width =
            windowWidth is > 0 and <= 1300 ? 210 : 244;
        FileDockHost.Height =
            SshFileDockView.CalculateHeight(windowHeight);
    }

    private void UpdateLayoutExtent()
    {
        if (_builtLayout is null || LayoutHost.Content is not Control content)
        {
            return;
        }

        var compact = LayoutScroll.Bounds.Width is > 0 and <= 630;
        PaneCountText.IsVisible = !compact;
        var minimum = SizePanes(_builtLayout, content, compact);
        var margin = LayoutHost.Margin;
        LayoutHost.Width = Math.Max(
            minimum.Width,
            LayoutScroll.Bounds.Width - margin.Left - margin.Right);
        LayoutHost.Height = Math.Max(
            minimum.Height,
            LayoutScroll.Bounds.Height - margin.Top - margin.Bottom);
    }

    private void AttachSession()
    {
        if (!_attached ||
            _session is null ||
            ReferenceEquals(_subscribedSession, _session))
        {
            return;
        }

        _session.PropertyChanged += OnSessionPropertyChanged;
        _subscribedSession = _session;
    }

    private void DetachSession()
    {
        if (_subscribedSession is null)
        {
            return;
        }

        _subscribedSession.PropertyChanged -= OnSessionPropertyChanged;
        _subscribedSession = null;
    }

    private void UpdateMonitorActivity()
    {
        _session?.Monitor.SetHostActive(
            _attached &&
            IsEffectivelyVisible &&
            TopLevel.GetTopLevel(this) is not Window
            {
                WindowState: WindowState.Minimized
            });
    }

    private static Control BuildLayout(SessionLayoutNode node)
    {
        return node switch
        {
            SessionPaneNode pane => new SshTerminalPaneView
            {
                DataContext = pane.Pane
            },
            SessionSplitNode split => BuildSplit(split),
            _ => throw new ArgumentOutOfRangeException(nameof(node))
        };
    }

    private static Control BuildSplit(SessionSplitNode split)
    {
        var horizontal = split.Orientation == Orientation.Horizontal;
        var panels = new ResizablePanels
        {
            Orientation = split.Orientation,
            Gap = SplitGap,
            Label = Strings.Get("SessionSplitAccessible")
        };
        panels.Bind(
            ResizablePanels.LabelProperty,
            new Avalonia.Data.Binding(nameof(LocalizedText.Value))
            {
                Source = LocalizedText.For("SessionSplitAccessible")
            });
        panels.Panels.Add(new ResizablePanel
        {
            DefaultSize = horizontal ? 59 : 50,
            Content = BuildLayout(split.First)
        });
        panels.Panels.Add(new ResizablePanel
        {
            DefaultSize = horizontal ? 41 : 50,
            Content = BuildLayout(split.Second)
        });
        return panels;
    }

    private static Size SizePanes(SessionLayoutNode node, Control content, bool compact)
    {
        if (node is SessionPaneNode)
        {
            return new Size(194, 96);
        }

        var split = (SessionSplitNode)node;
        var panels = (ResizablePanels)content;
        var firstPanel = panels.Panels[0];
        var secondPanel = panels.Panels[1];
        var first = SizePanes(split.First, (Control)firstPanel.Content!, compact);
        var second = SizePanes(split.Second, (Control)secondPanel.Content!, compact);
        panels.Orientation = compact ? Orientation.Vertical : split.Orientation;
        var horizontal = panels.Orientation == Orientation.Horizontal;
        firstPanel.MinSize = horizontal ? first.Width : first.Height;
        secondPanel.MinSize = horizontal ? second.Width : second.Height;
        return horizontal
            ? new Size(
                first.Width + second.Width + SplitGap,
                Math.Max(first.Height, second.Height))
            : new Size(
                Math.Max(first.Width, second.Width),
                first.Height + second.Height + SplitGap);
    }

    private const double SplitGap = 1;
}
