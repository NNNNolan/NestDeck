using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Remote.UI.ViewModels.Imports;
using TKCode.Arc;
using TKCode.Arc.Primitives;

namespace Remote.UI.Views.Hosts;

public partial class HostImportDialogView : UserControl
{
    private IDisposable? _pageBlur;
    private IDisposable? _surfaceBackground;
    private IDisposable? _surfaceBorder;
    private TopLevel? _window;
    private HostImportViewModel? _viewModel;

    public HostImportDialogView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PickRequested -= OnPickRequested;
        }

        _viewModel = DataContext as HostImportViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PickRequested += OnPickRequested;
        }
    }

    private async void OnPickRequested(object? sender, HostImportPickRequest request)
    {
        var viewModel = _viewModel;
        var storage = _window?.StorageProvider ?? TopLevel.GetTopLevel(this)?.StorageProvider;
        if (viewModel is null || storage is null)
        {
            viewModel?.ReportPickerError();
            return;
        }

        try
        {
            if (request.IsFolder)
            {
                var folders = await storage.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions
                    {
                        Title = request.Title,
                        AllowMultiple = false
                    });
                if (!IsCurrentPick(viewModel, request))
                {
                    return;
                }

                var path = folders.Count == 1
                    ? folders[0].TryGetLocalPath()
                    : null;
                if (folders.Count == 0)
                {
                    return;
                }

                if (path is null)
                {
                    viewModel.ReportUnreadableSelection();
                    return;
                }

                await viewModel.PreviewAsync([path], request.Format);
                return;
            }

            var fileType = new FilePickerFileType(request.Title)
            {
                Patterns = request.Patterns.ToArray()
            };
            var files = await storage.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = request.Title,
                    AllowMultiple = true,
                    FileTypeFilter = [fileType]
                });
            if (!IsCurrentPick(viewModel, request))
            {
                return;
            }

            if (files.Count == 0)
            {
                return;
            }

            var paths = files
                .Select(file => file.TryGetLocalPath())
                .ToArray();
            if (paths.Any(path => path is null))
            {
                viewModel.ReportUnreadableSelection();
                return;
            }

            await viewModel.PreviewAsync(
                paths.Cast<string>().ToArray(),
                request.Format);
        }
        catch (Exception exception)
        {
            HostImportLog.Error("picker", exception);
            if (IsCurrentPick(viewModel, request))
            {
                viewModel.ReportPickerError();
            }
        }
    }

    private bool IsCurrentPick(
        HostImportViewModel viewModel,
        HostImportPickRequest request)
    {
        return ReferenceEquals(DataContext, viewModel) &&
               ReferenceEquals(_viewModel, viewModel) &&
               viewModel.IsPickerResultCurrent(request.Generation);
    }

    private static void OnSourceTileSizeChanged(
        object? sender,
        SizeChangedEventArgs e)
    {
        if (sender is TKCode.Arc.Button { Content: Grid row } tile)
        {
            row.Width = Math.Max(
                0,
                e.NewSize.Width - tile.Padding.Left - tile.Padding.Right - 2);
        }
    }

    private void OnHostImportOpened(object? sender, EventArgs e)
    {
        RestorePageBlur();
        RestoreSurface();

        _window = TopLevel.GetTopLevel(this);
        var page = _window?
            .GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control => control.Name == "HostPageSurface");
        if (page is not null)
        {
            _pageBlur = page.SetValue(
                Visual.EffectProperty,
                new BlurEffect { Radius = 22 },
                BindingPriority.StyleTrigger);
        }

        var surface = HostImportDialog.Surface;
        if (surface is not null)
        {
            _surfaceBackground = surface.Bind(
                TemplatedControl.BackgroundProperty,
                new DynamicResourceExtension("ImportGlass"));
            _surfaceBorder = surface.Bind(
                TemplatedControl.BorderBrushProperty,
                new DynamicResourceExtension("Line"));
        }

        if (_window is not null)
        {
            _window.SizeChanged += OnWindowSizeChanged;
        }

        FitBody();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        FitBody();
    }

    private void FitBody()
    {
        var height = _window?.ClientSize.Height ?? 0;
        var contentHeight = Math.Clamp(height - 270, 160, 620);
        var rowsHeight = Math.Clamp(contentHeight - 160, 80, 430);
        HostImportPreviewPanel.MaxHeight = contentHeight;
        HostImportRowsScroll.MaxHeight = rowsHeight;
        HostImportResultScroll.MaxHeight = contentHeight;
    }

    private void OnHostImportClosing(object? sender, OverlayClosingEventArgs e)
    {
        if (e.Reason != DismissReason.Programmatic &&
            DataContext is HostImportViewModel { IsCommitting: true })
        {
            e.Cancel = true;
        }
    }

    private void OnHostImportClosed(object? sender, OverlayClosedEventArgs e)
    {
        if (_window is not null)
        {
            _window.SizeChanged -= OnWindowSizeChanged;
            _window = null;
        }

        RestorePageBlur();
        RestoreSurface();
    }

    private void RestorePageBlur()
    {
        _pageBlur?.Dispose();
        _pageBlur = null;
    }

    private void RestoreSurface()
    {
        _surfaceBackground?.Dispose();
        _surfaceBackground = null;
        _surfaceBorder?.Dispose();
        _surfaceBorder = null;
    }
}
