using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Remote.UI.Models.Hosts;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Hosts;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Primitives;

namespace Remote.UI.Views.Hosts;

public partial class HostLibraryView : UserControl
{
    private HostLibraryViewModel? _viewModel;
    private Combobox? _groupCombobox;
    private IDisposable? _pageBlur;
    private IDisposable? _surfaceBackground;
    private IDisposable? _surfaceBorder;
    private string _groupSearchDraft = string.Empty;
    private bool _groupSelectionMade;
    private bool _loaded;

    internal Func<TopLevel?, Task<string?>>? ChoosePrivateKeyFile { get; set; }

    public HostLibraryView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _loaded = true;
        _ = _viewModel?.InitializeAsync();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _loaded = false;
        OnHostGroupComboboxUnloaded(_groupCombobox, new RoutedEventArgs());
        RestorePageBlur();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
            _viewModel.PropertyChanged -= OnHostLibraryPropertyChanged;
        }

        _viewModel = DataContext as HostLibraryViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested += OnFocusSearchRequested;
            _viewModel.PropertyChanged += OnHostLibraryPropertyChanged;
            ResetGroupDraft();
            if (_loaded)
            {
                _ = _viewModel.InitializeAsync();
            }
        }
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        HostSearch.Focus();
    }

    private async void OnChoosePrivateKeyFile(object? sender, RoutedEventArgs e)
    {
        await PickPrivateKeyFileAsync(sender as Control);
    }

    internal async Task PickPrivateKeyFileAsync(Control? source = null)
    {
        var editor = _viewModel?.Editor;
        if (editor is null || !editor.CanChoosePrivateKeyFile)
        {
            return;
        }

        var current = true;
        void OnEditorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(HostEditorViewModel.Protocol) or
                nameof(HostEditorViewModel.SshAuthenticationMethod) or
                nameof(HostEditorViewModel.IsOpen))
            {
                current = false;
            }
        }

        var anchor = source ?? this;
        var topLevel = TopLevel.GetTopLevel(anchor);
        bool IsCurrent() => current &&
            ReferenceEquals(_viewModel?.Editor, editor) &&
            editor.IsOpen && editor.ShowPrivateKeyReference &&
            ReferenceEquals(TopLevel.GetTopLevel(anchor), topLevel);

        editor.PropertyChanged += OnEditorChanged;
        editor.IsChoosingPrivateKeyFile = true;
        try
        {
            var path = ChoosePrivateKeyFile is { } choose
                ? await choose(topLevel)
                : await PickPrivateKeyFileAsync(topLevel);
            if (path is not null && IsCurrent())
            {
                editor.SetPrivateKeyFile(path);
            }
        }
        catch (Exception)
        {
            if (IsCurrent())
            {
                editor.ReportPrivateKeyPickerError();
            }
        }
        finally
        {
            editor.PropertyChanged -= OnEditorChanged;
            editor.IsChoosingPrivateKeyFile = false;
        }
    }

    private static async Task<string?> PickPrivateKeyFileAsync(TopLevel? topLevel)
    {
        var provider = topLevel?.StorageProvider;
        if (provider?.CanOpen != true)
        {
            throw new InvalidOperationException("The file picker is unavailable.");
        }

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.Get("PrivateKeyFilePickerTitle"),
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.All]
        });
        try
        {
            if (files.Count == 0)
            {
                return null;
            }

            if (files.Count != 1 || files[0].TryGetLocalPath() is not { } path)
            {
                throw new InvalidDataException("The selection is not a local private key file.");
            }

            return path;
        }
        finally
        {
            foreach (var file in files)
            {
                file.Dispose();
            }
        }
    }

    private void OnHostLibraryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HostLibraryViewModel.Editor))
        {
            ResetGroupDraft();
        }
    }

    private void OnHostGroupComboboxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not Combobox combobox)
        {
            return;
        }

        if (e.Property.Name == nameof(Combobox.SearchText))
        {
            if (!combobox.IsOpen)
            {
                return;
            }

            var text = combobox.SearchText?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                _groupSearchDraft = string.Empty;
                return;
            }

            _groupSearchDraft = text;

            var selected = combobox.SelectedItem as HostGroupChoice;
            if (selected is null ||
                (!string.Equals(text, selected.Path, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(text, selected.Label, StringComparison.OrdinalIgnoreCase)))
            {
                _groupSelectionMade = false;
            }

            return;
        }

        if (e.Property.Name == nameof(Combobox.IsOpen))
        {
            if (combobox.IsOpen)
            {
                ResetGroupDraft();
            }
            else
            {
                CommitGroupDraft();
            }

            return;
        }

        if (e.Property.Name == nameof(SelectingItemsControl.SelectedItem) &&
            e.NewValue is HostGroupChoice)
        {
            _groupSelectionMade = true;
            _groupSearchDraft = string.Empty;
        }
    }

    private void CommitGroupDraft()
    {
        var draft = _groupSearchDraft;
        var selectionMade = _groupSelectionMade;
        ResetGroupDraft();
        if (!selectionMade &&
            draft.Length > 0 &&
            _viewModel?.Editor is { IsOpen: true } editor)
        {
            editor.SetGroupPath(draft);
        }
    }

    private void ResetGroupDraft()
    {
        _groupSearchDraft = string.Empty;
        _groupSelectionMade = false;
    }

    private async void OnHostEditorOpened(object? sender, EventArgs e)
    {
        RestoreEditorSurface();
        RestorePageBlur();
        _pageBlur = HostPageSurface.SetValue(
            Visual.EffectProperty,
            new BlurEffect { Radius = 22 },
            BindingPriority.StyleTrigger);

        var passwordLoad = _viewModel?.Editor?.LoadStoredLoginPasswordAsync();
        var surface = HostEditorDialog.Surface;
        if (surface is null)
        {
            if (passwordLoad is not null)
            {
                await passwordLoad;
            }

            return;
        }

        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.HeaderPadding)] = new Thickness(24, 12);
        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.BodyPadding)] =
            new Thickness(24, 10, 24, 12);
        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.ActionsMargin)] =
            new Thickness(24, 10, 24, 24);

        _surfaceBackground = surface.Bind(
            TemplatedControl.BackgroundProperty,
            new DynamicResourceExtension("ImportGlass"));
        _surfaceBorder = surface.Bind(
            TemplatedControl.BorderBrushProperty,
            new DynamicResourceExtension("Line"));

        if (passwordLoad is not null)
        {
            await passwordLoad;
        }
    }

    private void OnHostGroupComboboxLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Combobox combobox)
        {
            return;
        }

        OnHostGroupComboboxUnloaded(null, new RoutedEventArgs());
        _groupCombobox = combobox;
        _groupCombobox.PropertyChanged += OnHostGroupComboboxPropertyChanged;
    }

    private void OnHostGroupComboboxUnloaded(object? sender, RoutedEventArgs e)
    {
        if (_groupCombobox is null)
        {
            return;
        }

        _groupCombobox.PropertyChanged -= OnHostGroupComboboxPropertyChanged;
        _groupCombobox = null;
        ResetGroupDraft();
    }

    private void OnHostEditorClosing(object? sender, OverlayClosingEventArgs e)
    {
        var editor = _viewModel?.Editor;
        if (e.Reason != DismissReason.Programmatic &&
            editor is not null &&
            (editor.IsSaving || editor.IsReloading))
        {
            e.Cancel = true;
        }
    }

    private void OnHostEditorClosed(object? sender, OverlayClosedEventArgs e)
    {
        RestoreEditorSurface();
        RestorePageBlur();
        ResetGroupDraft();
    }

    private void RestorePageBlur()
    {
        _pageBlur?.Dispose();
        _pageBlur = null;
    }

    private void RestoreEditorSurface()
    {
        _surfaceBackground?.Dispose();
        _surfaceBackground = null;
        _surfaceBorder?.Dispose();
        _surfaceBorder = null;
    }
}
