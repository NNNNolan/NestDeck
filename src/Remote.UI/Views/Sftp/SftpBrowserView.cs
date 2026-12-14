using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.Views.Sessions;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sftp;

public sealed class SftpBrowserView : UserControl
{
    private readonly Grid _layout = new();
    private readonly Grid _dialogLayer = new();
    private readonly ContentControl _noticeHost = new();
    private readonly Dictionary<SftpPaneViewModel, SftpPaneView> _paneViews = [];
    private readonly Dictionary<SftpPaneViewModel, SshConnectionInteractionView> _dialogs = [];
    private SftpBrowserViewModel? _browser;
    private Arc.Button? _noticeClose;

    public SftpBrowserView()
    {
        AutomationProperties.SetName(this, SftpText.FileBrowser);
        _layout.Name = "PaneLayout";
        _layout.Margin = new Thickness(8);
        _layout.ColumnSpacing = 8;
        _layout.RowSpacing = 8;
        _dialogLayer.Name = "DialogLayer";

        var root = new Grid { Background = null };
        root.Bind(Panel.BackgroundProperty, new DynamicResourceExtension("Canvas"));
        root.Children.Add(_layout);
        root.Children.Add(_noticeHost);
        root.Children.Add(_dialogLayer);
        Content = root;

        DataContextChanged += OnDataContextChanged;
    }

    public SftpBrowserViewModel? ViewModel => _browser;

    internal void DetachForMemoryPressure()
    {
        DetachBrowser();
        _browser = null;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var browser = DataContext as SftpBrowserViewModel;
        if (ReferenceEquals(browser, _browser))
        {
            return;
        }

        DetachBrowser();
        _browser = browser;
        AttachBrowser();
        RebuildPanes();
        _noticeClose = null;
        _noticeHost.Content = browser is null ? null : BuildNotice(browser);
        ApplyLocalization();
    }

    private void AttachBrowser()
    {
        if (_browser is not null)
        {
            _browser.Panes.CollectionChanged += OnPanesChanged;
            _browser.PropertyChanged += OnBrowserPropertyChanged;
        }
    }

    private void DetachBrowser()
    {
        if (_browser is not null)
        {
            _browser.Panes.CollectionChanged -= OnPanesChanged;
            _browser.PropertyChanged -= OnBrowserPropertyChanged;
        }

        foreach (var view in _paneViews.Values)
        {
            view.Dispose();
        }

        _paneViews.Clear();
        _dialogs.Clear();
        _noticeClose = null;
        _layout.Children.Clear();
        _dialogLayer.Children.Clear();
    }

    private Control BuildNotice(SftpBrowserViewModel browser)
    {
        var close = new Arc.Button
        {
            Variant = Arc.ButtonVariant.Ghost,
            Size = Arc.ControlSize.Small,
            Width = 26,
            Height = 26,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Content = new Arc.ArcGlyph { Data = Arc.ArcIcons.X, Size = 12 },
        };
        AutomationProperties.SetName(close, SftpText.Dismiss);
        close.Click += (_, _) => browser.DismissNotice();
        _noticeClose = close;

        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Ink"));
        text.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(SftpBrowserViewModel.Notice))
            {
                Source = browser,
            });

        var notice = new Border
        {
            MaxWidth = 440,
            Margin = new Thickness(14),
            Padding = new Thickness(12, 9),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 10,
                Children = { text, close },
            },
        };
        Grid.SetColumn(close, 1);
        notice.Bind(
            Border.BackgroundProperty,
            new DynamicResourceExtension("ImportGlass"));
        notice.Bind(
            Border.BorderBrushProperty,
            new DynamicResourceExtension("Hairline"));
        notice.Bind(
            IsVisibleProperty,
            new Binding(nameof(SftpBrowserViewModel.HasNotice))
            {
                Source = browser,
            });
        return notice;
    }

    private void OnBrowserPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            ApplyLocalization();
        }
    }

    private void ApplyLocalization()
    {
        AutomationProperties.SetName(this, SftpText.FileBrowser);
        if (_noticeClose is not null)
        {
            AutomationProperties.SetName(_noticeClose, SftpText.Dismiss);
        }
    }

    private void OnPanesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildPanes();
    }

    private void RebuildPanes()
    {
        if (_browser is null)
        {
            return;
        }

        foreach (var stale in _paneViews
                     .Where(pair => !_browser.Panes.Contains(pair.Key))
                     .ToArray())
        {
            stale.Value.Dispose();
            _paneViews.Remove(stale.Key);
        }

        foreach (var stale in _dialogs
                     .Where(pair => !_browser.Panes.Contains(pair.Key))
                     .ToArray())
        {
            _dialogs.Remove(stale.Key);
        }

        _layout.Children.Clear();
        _dialogLayer.Children.Clear();
        foreach (var pane in _browser.Panes)
        {
            if (!_paneViews.TryGetValue(pane, out var view))
            {
                view = new SftpPaneView(_browser, pane);
                _paneViews.Add(pane, view);
            }

            if (!_dialogs.TryGetValue(pane, out var dialogs))
            {
                dialogs = new SshConnectionInteractionView
                {
                    DataContext = pane.Interaction,
                };
                dialogs.Bind(
                    IsVisibleProperty,
                    new Binding(nameof(pane.Interaction.HasOpenDialog))
                    {
                        Source = pane.Interaction,
                    });
                _dialogs.Add(pane, dialogs);
            }

            _layout.Children.Add(view);
            _dialogLayer.Children.Add(dialogs);
        }

        LayoutPanes();
    }

    private void LayoutPanes()
    {
        if (_browser is null)
        {
            return;
        }

        var count = _browser.Panes.Count;
        _layout.ColumnDefinitions = new ColumnDefinitions(count > 1 ? "*,*" : "*");
        _layout.RowDefinitions = new RowDefinitions(count > 2 ? "*,*" : "*");
        for (var index = 0; index < count; index++)
        {
            var view = _paneViews[_browser.Panes[index]];
            Grid.SetColumn(view, index % 2);
            Grid.SetRow(view, index / 2);
            Grid.SetColumnSpan(view, index == 2 && count == 3 ? 2 : 1);
            view.SetChrome(index, count);
        }
    }

}
