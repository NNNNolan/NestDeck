using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;
using NestDeck.Resources;
using NestDeck.ViewModels.Settings;
using TKCode.Arc;

namespace NestDeck.Views.Settings;

public partial class SettingsView : UserControl
{
    private readonly TextBlock _followSystemLabel = new()
    {
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly List<Visual> _visibilitySources = [];

    private AppearanceSettingsViewModel? _viewModel;
    private AiSettingsViewModel? _activeAiSettings;
    private ScrollViewer? _dialogScrollViewer;
    private bool _wasEffectivelyVisible;

    public SettingsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateSummary();
        UiFontSizeSlider.ValueFormatter = FormatFontSize;
        TerminalFontSizeSlider.ValueFormatter = FormatFontSize;
        AiProtocolSelect.TextSelector = GetAiProtocolText;
        AiModelSelect.TextSelector = GetAiModelText;
        AiReviewModelSelect.TextSelector = GetAiAuxiliaryModelText;
        AiReasoningEffortSelect.TextSelector = GetAiReasoningEffortText;
        AiContextWindowSelect.TextSelector = GetAiContextWindowText;
        AiInlineTaskModelSelect.TextSelector = GetAiAuxiliaryModelText;
        AiCompletionModelSelect.TextSelector = GetAiAuxiliaryModelText;
        AiPauseEveryStepsSelect.TextSelector = GetAiPauseEveryStepsText;
        AiMaxToolsPerReplySelect.TextSelector = GetAiMaxToolsPerReplyText;
        SshPromptThemeSelect.TextSelector = GetSshPromptThemeText;
        SettingsPageHost.Labels = new SettingsPageLabels
        {
            Save = Strings.Get("Save"),
            Discard = Strings.Get("SettingsDiscard"),
            UnsavedChanges = Strings.Get("SettingsUnsavedChanges"),
            NavigationName = Strings.Get("SettingsTitle"),
            UnsavedSection = Strings.Get("SettingsUnsavedSection"),
        };
        ShortcutInput.AddHandler(
            KeyDownEvent,
            OnShortcutInputKeyDown,
            RoutingStrategies.Tunnel);
        BuildLanguageChoices();
        _followSystemLabel.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(LocalizedText.Value))
            {
                Source = LocalizedText.For("SettingsLanguageSystem"),
            });
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
    }

    private static string FormatFontSize(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0");

    private static string GetAiProtocolText(object? item) =>
        item is AiProtocolOption option
            ? option.DisplayName
            : string.Empty;

    private static string GetAiModelText(object? item) =>
        item as string ?? string.Empty;

    private static string GetAiAuxiliaryModelText(object? item) =>
        item is string { Length: > 0 } model
            ? model
            : Strings.Get("SettingsAiFollowDefaultModel");

    private static string GetAiReasoningEffortText(object? item) =>
        item is AiReasoningEffortOption option
            ? option.DisplayName
            : string.Empty;

    private static string GetAiContextWindowText(object? item) =>
        item is AiContextWindowOption option
            ? option.DisplayName
            : string.Empty;

    private static string GetAiPauseEveryStepsText(object? item) =>
        item switch
        {
            0 => Strings.Get("SettingsAiPauseNever"),
            int value => value.ToString(),
            _ => string.Empty,
        };

    private static string GetAiMaxToolsPerReplyText(object? item) =>
        item is int value ? value.ToString() : string.Empty;

    private static string GetSshPromptThemeText(object? item)
    {
        if (item is not string key)
        {
            return string.Empty;
        }

        return key switch
        {
            AppearancePreferences.NativePromptTheme =>
                Strings.Get("SettingsSshPromptNative"),
            AppearancePreferences.SimplePromptTheme =>
                Strings.Get("SettingsSshPromptSimple"),
            AppearancePreferences.PowerlinePromptTheme => "Powerline",
            _ when OhMyPoshThemeStore.TryReadDownloadedName(key, out var name) =>
                name,
            _ => string.Empty,
        };
    }

    public void ShowAiTab()
    {
        SelectAiTab();
    }

    public void ShowAiTabInDialog()
    {
        SettingsPageHost.Title = string.Empty;
        SelectAiTab();
        Dispatcher.UIThread.Post(
            () => _ = ActivateAiSettingsAsync(requireVisible: false),
            DispatcherPriority.Loaded);
    }

    private void SelectAiTab()
    {
        ResetApiKeyReveal();
        SettingsPageHost.Select(AiSection);
        ActivateAiSettingsIfSelected();
    }

    private bool IsAiSelected =>
        ReferenceEquals(SettingsPageHost?.SelectedSection, AiSection);

    private void UpdateSummary()
    {
        if (SettingsSummary is not null)
        {
            SettingsSummary.IsVisible = Bounds.Width >= 1120 && !IsAiSelected &&
                !ReferenceEquals(SettingsPageHost.SelectedSection, AboutSection) &&
                !ReferenceEquals(SettingsPageHost.SelectedSection, McpSection);
        }
    }

    private void OnSettingsPageSelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (SettingsPageHost is null)
        {
            return;
        }

        UpdateSummary();
        _viewModel?.EndShortcutCapture();
        if (IsAiSelected)
        {
            ResetApiKeyReveal();
            _ = ActivateAiSettingsAsync();
            return;
        }

        DeactivateAiSettings();
    }

    private async void OnCopyMcp(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string text })
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
            await clipboard.SetTextAsync(text);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("NestDeck.MCP.Clipboard {0}", error.GetType().Name);
            Toast.Show(this, Strings.Get("HostCopyUnavailable", Strings.Culture), ToastKind.Error);
            return;
        }

        Toast.Show(this, Strings.Get("SettingsMcpCopied", Strings.Culture), ToastKind.Success);
    }

    private async void OnAddSharedFolder(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { IsWindows: false, IsSaving: false } settings)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            settings.ReportFolderPickerError();
            return;
        }

        try
        {
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Strings.Get("SettingsAddSharedFolder"),
                AllowMultiple = true
            });
            try
            {
                if (folders.Count > 0 && settings == _viewModel && AddSharedFolderButton.IsEffectivelyVisible && !settings.IsSaving)
                {
                    settings.AddSharedFolders(folders.Select(folder => folder.TryGetLocalPath() ?? string.Empty));
                }
            }
            finally
            {
                foreach (var folder in folders)
                {
                    folder.Dispose();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            settings.ReportFolderPickerError();
        }
    }

    private void OnRemoveSharedFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: string path })
        {
            _viewModel?.RemoveSharedFolder(path);
        }
    }

    private void OnSettingsPageSaveRequested(
        object? sender,
        SettingsSectionEventArgs e)
    {
        if (ReferenceEquals(e.Section, AboutSection) || ReferenceEquals(e.Section, McpSection))
        {
            return;
        }

        if (ReferenceEquals(e.Section, AiSection))
        {
            if (_viewModel?.Ai.SaveCommand.CanExecute(null) == true)
            {
                _viewModel.Ai.SaveCommand.Execute(null);
            }

            return;
        }

        if (_viewModel?.SaveCommand.CanExecute(null) == true)
        {
            _viewModel.SaveCommand.Execute(null);
        }
    }

    private void OnSettingsPageDiscardRequested(
        object? sender,
        SettingsSectionEventArgs e)
    {
        if (ReferenceEquals(e.Section, AboutSection) || ReferenceEquals(e.Section, McpSection))
        {
            return;
        }

        if (ReferenceEquals(e.Section, AiSection))
        {
            if (_viewModel?.Ai.CancelCommand.CanExecute(null) == true)
            {
                _viewModel.Ai.CancelCommand.Execute(null);
            }

            return;
        }

        if (_viewModel?.CancelCommand.CanExecute(null) == true)
        {
            _viewModel.CancelCommand.Execute(null);
        }
    }

    private void OnAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        if (SettingsPageHost.SelectedSection is null)
        {
            SettingsPageHost.Select(AppearanceSection);
        }

        AttachVisibilityWatch();
        AttachDialogHeightConstraint();
    }

    private void OnDetachedFromVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        _viewModel?.EndShortcutCapture();
        DetachVisibilityWatch();
        DeactivateAiSettings();
        DetachDialogHeightConstraint();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _viewModel?.EndShortcutCapture();
        DeactivateAiSettings();
        _viewModel = DataContext as AppearanceSettingsViewModel;
        ActivateAiSettingsIfSelected();
    }

    private void OnSettingsViewIsEffectivelyVisibleChanged(
        object? sender,
        EventArgs e)
    {
        if (IsEffectivelyVisible)
        {
            ResetApiKeyReveal();
            ActivateAiSettingsIfSelected();
            return;
        }

        DeactivateAiSettings();
    }

    private void AttachVisibilityWatch()
    {
        DetachVisibilityWatch();
        _visibilitySources.Add(this);
        _visibilitySources.AddRange(
            this.GetVisualAncestors());
        foreach (var source in _visibilitySources)
        {
            source.PropertyChanged += OnVisibilitySourcePropertyChanged;
        }

        UpdateEffectiveVisibility();
    }

    private void DetachVisibilityWatch()
    {
        foreach (var source in _visibilitySources)
        {
            source.PropertyChanged -= OnVisibilitySourcePropertyChanged;
        }

        _visibilitySources.Clear();
        _wasEffectivelyVisible = false;
    }

    private void OnVisibilitySourcePropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            UpdateEffectiveVisibility();
        }
    }

    private void UpdateEffectiveVisibility()
    {
        var visible = IsEffectivelyVisible;
        if (visible == _wasEffectivelyVisible)
        {
            return;
        }

        _wasEffectivelyVisible = visible;
        OnSettingsViewIsEffectivelyVisibleChanged(this, EventArgs.Empty);
    }

    private void OnShortcutInputGotFocus(
        object? sender,
        FocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ShortcutInput))
        {
            _viewModel?.BeginShortcutCapture();
        }
    }

    private void OnShortcutInputLostFocus(
        object? sender,
        FocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ShortcutInput))
        {
            _viewModel?.EndShortcutCapture();
        }
    }

    private void OnShortcutInputKeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            _viewModel.CancelShortcutCapture();
            e.Handled = true;
            return;
        }

        if (LauncherShortcut.IsModifierKey(e.Key) ||
            (e.KeyModifiers == KeyModifiers.None &&
             e.Key is Key.Tab or Key.Enter or Key.Left or Key.Right or
                 Key.Up or Key.Down or Key.Home or Key.End))
        {
            return;
        }

        if (_viewModel.SetShortcutKey(e.Key, e.KeyModifiers))
        {
            e.Handled = true;
        }
    }

    private void ActivateAiSettingsIfSelected()
    {
        if (IsAiSelected &&
            IsEffectivelyVisible)
        {
            _ = ActivateAiSettingsAsync();
        }
    }

    private async Task ActivateAiSettingsAsync(bool requireVisible = true)
    {
        if (requireVisible && !IsEffectivelyVisible)
        {
            return;
        }

        var aiSettings = _viewModel?.Ai;
        if (aiSettings is null ||
            (ReferenceEquals(aiSettings, _activeAiSettings) &&
             aiSettings.IsLoaded))
        {
            return;
        }

        _activeAiSettings = aiSettings;
        aiSettings.ConfirmHttpSaveAsync = ConfirmHttpSaveAsync;
        await aiSettings.ActivateAsync();
    }

    private async Task<bool> ConfirmHttpSaveAsync() =>
        await Dialog.ConfirmAsync(
            this,
            Strings.Get("SettingsAiHttpTitle"),
            Strings.Get("SettingsAiHttpWarning"),
            Strings.Get("Save"),
            Strings.Get("Cancel"));

    private void DeactivateAiSettings()
    {
        var aiSettings = _activeAiSettings;
        _activeAiSettings = null;
        ResetApiKeyReveal();
        if (aiSettings is not null)
        {
            aiSettings.ConfirmHttpSaveAsync = null;
            aiSettings.Deactivate();
        }
    }

    private void ResetApiKeyReveal()
    {
        if (AiApiKeyField is not null)
        {
            AiApiKeyField.IsRevealed = false;
        }
    }

    private void AttachDialogHeightConstraint()
    {
        DetachDialogHeightConstraint();
        _dialogScrollViewer = this.GetVisualAncestors()
            .OfType<ScrollViewer>()
            .FirstOrDefault();
        if (_dialogScrollViewer is null)
        {
            MaxHeight = double.PositiveInfinity;
            return;
        }

        _dialogScrollViewer.SizeChanged +=
            OnDialogScrollViewerSizeChanged;
        Dispatcher.UIThread.Post(
            UpdateDialogHeightConstraint,
            DispatcherPriority.Loaded);
    }

    private void DetachDialogHeightConstraint()
    {
        if (_dialogScrollViewer is not null)
        {
            _dialogScrollViewer.SizeChanged -=
                OnDialogScrollViewerSizeChanged;
            _dialogScrollViewer = null;
        }

        MaxHeight = double.PositiveInfinity;
    }

    private void OnDialogScrollViewerSizeChanged(
        object? sender,
        SizeChangedEventArgs e)
    {
        UpdateDialogHeightConstraint();
    }

    private void UpdateDialogHeightConstraint()
    {
        var scrollViewer = _dialogScrollViewer;
        if (scrollViewer is null ||
            scrollViewer.Viewport.Height <= 0 ||
            this.TranslatePoint(new Point(0, 0), scrollViewer) is not { } origin)
        {
            return;
        }

        var body = this.GetVisualAncestors()
            .OfType<StackPanel>()
            .FirstOrDefault(panel => panel.Name == "PART_Body");
        var bottomInset = body?.Margin.Bottom ?? 24;
        var available = scrollViewer.Viewport.Height -
                        origin.Y -
                        bottomInset;
        if (available > 0)
        {
            MaxHeight = available;
        }
    }

    private void BuildLanguageChoices()
    {
        var options = new List<RadioCardOption>
        {
            new()
            {
                Value = SupportedLanguages.SystemValue,
                Label = _followSystemLabel,
            },
        };
        options.AddRange(SupportedLanguages.All.Select(language =>
            new RadioCardOption
            {
                Value = language.CultureName,
                Label = new TextBlock
                {
                    Text = language.NativeName,
                    TextWrapping = TextWrapping.Wrap,
                },
            }));
        LanguageChoices.ItemsSource = options;
    }
}
