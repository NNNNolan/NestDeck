using Remote.UI.Styles;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sftp;

public sealed class PathBar : UserControl
{
    private readonly Border _blankHitTarget = new()
    {
        Background = Brushes.Transparent,
    };
    private readonly Arc.Breadcrumb _breadcrumb = new()
    {
        Name = "Breadcrumb",
        ClipToBounds = true,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Arc.Input _editor = new()
    {
        Name = "PathEditor",
        IsLabelVisible = false,
        IsVisible = false,
        Size = Arc.ControlSize.Small,
        [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
        Height = 28,
        MinHeight = 0,
        Padding = new Thickness(6, 0),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
    };
    private object? _source;
    private string _currentPath = string.Empty;
    private bool _editing;
    private bool _submitting;
    private bool _selectAllOnFocus;
    private bool _hasPathBinding;
    private int _editVersion;

    public PathBar()
    {
        MinHeight = 28;
        _breadcrumb.MaxVisibleItems = 2;
        _editor.LostFocus += (_, _) =>
        {
            if (_editing)
            {
                CancelEdit();
            }
        };
        _editor.GotFocus += (_, _) =>
        {
            if (!_selectAllOnFocus)
            {
                return;
            }

            _selectAllOnFocus = false;
            _editor.SelectAll();
        };
        _editor.KeyDown += OnEditorKeyDown;
        _breadcrumb.ItemClick += OnBreadcrumbItemClick;
        _breadcrumb.PointerPressed += OnBreadcrumbPointerPressed;
        _blankHitTarget.PointerPressed += OnBreadcrumbPointerPressed;
        _breadcrumb.DoubleTapped += OnBreadcrumbDoubleTapped;

        Content = new Grid
        {
            Children =
            {
                _blankHitTarget,
                _breadcrumb,
                _editor,
            },
        };
    }

    public Func<string, Task<bool>>? NavigateAsync { get; set; }

    public string Label
    {
        get => _breadcrumb.Label;
        set
        {
            _breadcrumb.Label = value;
            _editor.Label = value;
            AutomationProperties.SetName(_editor, value);
        }
    }

    public string OverflowLabel
    {
        get => _breadcrumb.OverflowLabel;
        set => _breadcrumb.OverflowLabel = value;
    }

    public string CurrentPath => _currentPath;

    public bool IsEditing => _editing;

    internal Arc.Breadcrumb Breadcrumb => _breadcrumb;

    internal Arc.Input Editor => _editor;

    public void SetPath(
        string currentPath,
        IEnumerable<Arc.BreadcrumbItem> items,
        object? source = null)
    {
        ArgumentNullException.ThrowIfNull(currentPath);
        ArgumentNullException.ThrowIfNull(items);

        var sourceChanged = !ReferenceEquals(_source, source);
        var pathChanged = !string.Equals(
            currentPath,
            _currentPath,
            StringComparison.Ordinal);
        var rebuildItems = !_hasPathBinding || sourceChanged || pathChanged;
        _source = source;
        _currentPath = currentPath;

        if (rebuildItems)
        {
            _hasPathBinding = true;
            _breadcrumb.Items.Clear();
            foreach (var item in items)
            {
                _breadcrumb.Items.Add(item);
            }

            ToolTip.SetTip(_breadcrumb, currentPath);
            ToolTip.SetTip(_editor, currentPath);
            IsVisible = _breadcrumb.Items.Count > 0;
        }

        if (_breadcrumb.Items.Count == 0)
        {
            CancelEdit();
            return;
        }

        if (_editing &&
            (sourceChanged || (!_submitting && pathChanged)))
        {
            CancelEdit();
            return;
        }

        _breadcrumb.IsVisible = !_editing;
    }

    public void BeginEdit()
    {
        if (_editing || _breadcrumb.Items.Count == 0)
        {
            return;
        }

        _editVersion++;
        _editor.Text = _currentPath;
        _editor.SelectionStart = 0;
        _editor.SelectionEnd = _currentPath.Length;
        _editor.CaretIndex = _currentPath.Length;
        _breadcrumb.IsVisible = false;
        _editor.IsVisible = true;
        _editing = true;
        _selectAllOnFocus = true;
        _editor.Focus();
        _editor.SelectAll();
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_editing)
                {
                    return;
                }

                _editor.Focus();
                _editor.SelectAll();
            },
            DispatcherPriority.Background);
    }

    public void CancelEdit()
    {
        if (!_editing)
        {
            return;
        }

        _editing = false;
        _submitting = false;
        _selectAllOnFocus = false;
        _editVersion++;
        _editor.IsVisible = false;
        _breadcrumb.IsVisible = _breadcrumb.Items.Count > 0;
    }

    private void OnBreadcrumbItemClick(
        object? sender,
        Arc.BreadcrumbItemClickEventArgs e)
    {
        if (e.Item is Arc.BreadcrumbItem { Tag: string path } item &&
            _breadcrumb.Items.Count > 0 &&
            !ReferenceEquals(item, _breadcrumb.Items[_breadcrumb.Items.Count - 1]))
        {
            _ = NavigateItemAsync(path);
        }
    }

    private async Task NavigateItemAsync(string path)
    {
        if (NavigateAsync is { } navigate)
        {
            await navigate(path);
        }
    }

    private void OnBreadcrumbPointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            FindBreadcrumbItem(e.Source) is not null)
        {
            return;
        }

        e.Handled = true;
        BeginEdit();
    }

    private void OnBreadcrumbDoubleTapped(
        object? sender,
        TappedEventArgs e)
    {
        if (_editing ||
            _breadcrumb.Items.Count == 0 ||
            !ReferenceEquals(
                FindBreadcrumbItem(e.Source),
                _breadcrumb.Items[_breadcrumb.Items.Count - 1]))
        {
            return;
        }

        e.Handled = true;
        BeginEdit();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelEdit();
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            _ = SubmitAsync();
        }
    }

    private async Task SubmitAsync()
    {
        if (_submitting || NavigateAsync is not { } navigate)
        {
            return;
        }

        var version = _editVersion;
        var source = _source;
        var path = _editor.Text ?? string.Empty;
        _submitting = true;
        bool succeeded;
        try
        {
            succeeded = await navigate(path);
        }
        finally
        {
            if (version == _editVersion)
            {
                _submitting = false;
            }
        }

        if (version != _editVersion ||
            !_editing ||
            !ReferenceEquals(source, _source))
        {
            return;
        }

        if (succeeded)
        {
            CancelEdit();
        }
    }

    private static Arc.BreadcrumbItem? FindBreadcrumbItem(object? source)
    {
        if (source is Arc.BreadcrumbItem item)
        {
            return item;
        }

        return source is Visual visual
            ? visual.GetVisualAncestors().OfType<Arc.BreadcrumbItem>().FirstOrDefault()
            : null;
    }
}
