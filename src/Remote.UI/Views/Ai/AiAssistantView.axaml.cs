using Remote.UI.Styles;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.Core.AI;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Ai;
using Arc = TKCode.Arc;
using TKCode.Arc.DesignTokens;
using DialogSurfaceToken = TKCode.Arc.DesignTokens.DialogSurfaceTokenKind;

namespace Remote.UI.Views.Ai;

public partial class AiAssistantView : UserControl
{
    private AiAssistantViewModel? _assistant;
    private bool _historyDeletePending;
    private bool _historyOpenPending;

    static AiAssistantView()
    {
        Control.LoadedEvent.AddClassHandler<Border>(static (border, _) =>
        {
            if (border.Name == "PART_Bubble" && border.FindAncestorOfType<AiAssistantView>() is not null)
            {
                var color = border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("HostPrimary"));
                border.Unloaded += ClearColor;
                void ClearColor(object? sender, RoutedEventArgs args)
                {
                    border.Unloaded -= ClearColor;
                    color.Dispose();
                }
            }
        });
    }

    public AiAssistantView()
    {
        InitializeComponent();
        Resources[
            Arc.DesignTokens.GlassPaneTokens.Key(
                Arc.DesignTokens.GlassPaneTokenKind.BlurRadius)] = 32d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.ThreadSideMin)] = 13d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.ThreadSideMax)] = 13d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.NarrowThreadTopPadding)] = 13d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.NarrowTurnGap)] = 12d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.TurnBodyGap)] = 12d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockSideMin)] = 12d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockTopPadding)] = 38d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockBottomPadding)] = 12d;
        Chat.Resources[AiComposerTokens.Key(AiComposerTokenKind.InlineCornerRadius)] = new CornerRadius(15);
        Chat.Resources[AiComposerTokens.Key(AiComposerTokenKind.InlineButtonDiameter)] = 24d;
        Chat.Resources[AiComposerTokens.Key(AiComposerTokenKind.InlineButtonGlyphSize)] = 15d;
        HistoryDialog.Resources[DialogSurfaceToken.PanelWidthLG] = 700d;
        ConfigureHistoryTable();
        DataContextChanged += OnDataContextChanged;
        PropertyChanged += OnAssistantViewPropertyChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        ConfigureChat();
    }

    internal Func<AiConversationSummaryViewModel, Task<bool>>?
        HistoryDeleteConfirmation { get; set; }

    private void OnNewConversation(object? sender, RoutedEventArgs args) => HistoryDialog.IsOpen = false;

    public void FocusComposer()
    {
        if (_assistant is not { CanEditDraft: true })
        {
            return;
        }

        Chat.FocusComposer();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (this.IsAttachedToVisualTree())
        {
            AttachAssistant(DataContext as AiAssistantViewModel);
        }
    }

    private void AttachAssistant(AiAssistantViewModel? assistant)
    {
        if (ReferenceEquals(_assistant, assistant))
        {
            return;
        }

        if (_assistant is not null)
        {
            _assistant.HistoryRequested -= OnAssistantHistoryRequested;
            _assistant.PropertyChanged -= OnAssistantPropertyChanged;
            _assistant.SshActionActivityChanged -= OnSshActionActivityChanged;
            _assistant.SshActionFollowUpCompleted -= OnSshActionFollowUpCompleted;
        }

        _assistant = assistant;
        if (_assistant is not null)
        {
            _assistant.HistoryRequested += OnAssistantHistoryRequested;
            _assistant.PropertyChanged += OnAssistantPropertyChanged;
            _assistant.SshActionActivityChanged += OnSshActionActivityChanged;
            _assistant.SshActionFollowUpCompleted += OnSshActionFollowUpCompleted;
        }

        UpdateStatus();
        RefreshChat();
    }

    private void OnAssistantHistoryRequested(
        object? sender,
        EventArgs e)
    {
        if (_assistant is not null)
        {
            HistoryDialog.IsOpen = true;
        }
    }

    private void OnAssistantPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AiAssistantViewModel.StatusKind) or
            nameof(AiAssistantViewModel.ErrorCategory))
        {
            UpdateStatus();
        }
        if (e.PropertyName is nameof(AiAssistantViewModel.Draft))
        {
            RefreshComposer();
        }
        else if (e.PropertyName is nameof(AiAssistantViewModel.IsEmpty) or
                     nameof(AiAssistantViewModel.IsArchived) or
                     nameof(AiAssistantViewModel.ModelName) or
                     nameof(AiAssistantViewModel.Suggestions))
        {
            RefreshChat();
        }
    }

    private void OnSshActionActivityChanged(
        object? sender,
        AiSshActionActivityChangedEventArgs e)
    {
        if (_sshActionTools.TryGetValue(e.Activity.Id, out var tool))
        {
            tool.Update(e.Activity);
        }
    }

    private void OnSshActionFollowUpCompleted(object? sender, EventArgs e) =>
        RefreshChat(rebuildTranscript: true);

    private void ConfigureHistoryTable()
    {
        HistoryTable.RowKeySelector = item =>
            ((AiConversationSummaryViewModel)item).ConversationId;
        HistoryTable.Columns.Add(
            new Arc.DataTableColumn
            {
                Header = Strings.Get("AssistantHistoryConversation"),
                Width = new GridLength(1, GridUnitType.Star),
                IsSortable = false,
                CellTemplate = new FuncDataTemplate<AiConversationSummaryViewModel>(
                    (_, _) => CreateHistoryTitleCell(),
                    supportsRecycling: true),
            });
        HistoryTable.Columns.Add(
            new Arc.DataTableColumn
            {
                Header = Strings.Get("AssistantHistoryTime"),
                Width = new GridLength(170),
                IsSortable = false,
                CellTemplate = new FuncDataTemplate<AiConversationSummaryViewModel>(
                    (_, _) => CreateHistoryTimeCell(),
                    supportsRecycling: true),
            });
        HistoryTable.DoubleTapped += OnHistoryDoubleTapped;
        HistoryTable.AddHandler(
            KeyDownEvent,
            OnHistoryKeyDown,
            RoutingStrategies.Tunnel);
    }

    private Control CreateHistoryTitleCell()
    {
        var current = new Arc.ArcGlyph
        {
            Data = Arc.ArcIcons.Check,
            Size = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        current.Bind(
            Arc.ArcGlyph.ForegroundProperty,
            new DynamicResourceExtension("Accent"));
        current.Bind(
            Visual.IsVisibleProperty,
            new Binding(nameof(AiConversationSummaryViewModel.IsCurrent)));
        current.Bind(
            AutomationProperties.NameProperty,
            new Binding(nameof(AiConversationSummaryViewModel.CurrentLabel)));

        var title = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(AiConversationSummaryViewModel.Title)));

        var archived = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(10),
            VerticalAlignment = VerticalAlignment.Center,
        };
        archived.Bind(
            TextBlock.TextProperty,
            new Binding(
                nameof(AiConversationSummaryViewModel.ArchivedLabel)));
        archived.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Muted"));
        archived.Bind(
            Visual.IsVisibleProperty,
            new Binding(nameof(AiConversationSummaryViewModel.IsReadOnly)));

        var delete = CreateHistoryDeleteButton();
        var cell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(0, 0, 5, 0),
            Focusable = true,
        };
        cell.Children.Add(current);
        Grid.SetColumn(title, 1);
        cell.Children.Add(title);
        Grid.SetColumn(archived, 2);
        cell.Children.Add(archived);
        Grid.SetColumn(delete, 3);
        cell.Children.Add(delete);
        return cell;
    }

    private Control CreateHistoryTimeCell()
    {
        var time = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        time.Bind(
            TextBlock.TextProperty,
            new Binding(
                nameof(AiConversationSummaryViewModel.LastActivityLocalText)));
        return time;
    }

    private Arc.Button CreateHistoryDeleteButton()
    {
        var icon = new Arc.ArcGlyph
        {
            Data = Arc.ArcIcons.Trash2,
            Size = 13,
        };
        icon.Bind(
            Arc.ArcGlyph.ForegroundProperty,
            new DynamicResourceExtension("Muted"));
        var button = new Arc.Button
        {
            Variant = Arc.ButtonVariant.Ghost,
            Size = Arc.ControlSize.Small,
            Width = 28,
            Height = 28,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = icon,
        };
        button.Bind(
            AutomationProperties.NameProperty,
            new Binding(nameof(AiConversationSummaryViewModel.DeleteLabel)));
        button.Bind(
            ToolTip.TipProperty,
            new Binding(nameof(AiConversationSummaryViewModel.DeleteLabel)));
        button.Click += OnHistoryDeleteClick;
        return button;
    }

    private void OnHistoryDialogOpened(object? sender, EventArgs e)
    {
        if (_assistant is not { Conversations.Count: > 0 })
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () => FocusHistoryItem(_assistant.Conversations[0]),
            DispatcherPriority.Loaded);
    }

    private void OnHistoryDialogClosed(
        object? sender,
        Arc.OverlayClosedEventArgs e)
    {
        FocusComposer();
    }

    private void OnHistoryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source &&
            source.GetVisualAncestors().OfType<Arc.Button>().Any())
        {
            return;
        }

        if (FindHistoryItem(e.Source as Visual) is { } item)
        {
            OpenHistoryItem(item);
        }
    }

    private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None ||
            IsHistoryButtonSource(e.Source))
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (GetFocusedHistoryItem() is { } item)
            {
                e.Handled = true;
                OpenHistoryItem(item);
            }

            return;
        }

        if (e.Key == Key.Delete &&
            GetFocusedHistoryItem() is { } selected)
        {
            e.Handled = true;
            SelectHistoryItem(selected);
            _ = ConfirmDeleteHistoryAsync(selected);
        }
    }

    private static bool IsHistoryButtonSource(object? source)
    {
        return source is Visual visual &&
               (visual is Arc.Button ||
                visual.GetVisualAncestors().OfType<Arc.Button>().Any());
    }

    private async void OpenHistoryItem(AiConversationSummaryViewModel item)
    {
        if (_historyOpenPending)
        {
            return;
        }

        _historyOpenPending = true;
        try
        {
            await item.OpenCommand.ExecuteAsync(null);
            if (item.IsCurrent)
            {
                HistoryDialog.IsOpen = false;
            }
        }
        finally
        {
            _historyOpenPending = false;
        }
    }

    private void OnHistoryDeleteClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control
            {
                DataContext: AiConversationSummaryViewModel item,
            })
        {
            SelectHistoryItem(item);
            _ = ConfirmDeleteHistoryAsync(
                item,
                sender as Arc.Button);
        }
    }

    private async Task ConfirmDeleteHistoryAsync(
        AiConversationSummaryViewModel item,
        Arc.Button? button = null)
    {
        if (_historyDeletePending)
        {
            return;
        }

        _historyDeletePending = true;
        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            var approved = HistoryDeleteConfirmation is null
                ? await Arc.Dialog.ConfirmAsync(
                    this,
                    Strings.Format(
                        "AssistantHistoryDeleteTitle",
                        item.Title),
                    Strings.Get("AssistantHistoryDeleteDescription"),
                    Strings.Get("Delete"),
                    Strings.Get("Cancel"),
                    isDanger: true)
                : await HistoryDeleteConfirmation(item);
            if (!approved ||
                _assistant?.Conversations.Contains(item) != true)
            {
                return;
            }

            await item.DeleteCommand.ExecuteAsync(null);
        }
        finally
        {
            _historyDeletePending = false;
            if (button is not null &&
                _assistant?.Conversations.Contains(item) == true)
            {
                button.IsEnabled = true;
            }
        }
    }

    private void SelectHistoryItem(AiConversationSummaryViewModel item)
    {
        FocusHistoryItem(item);
    }

    private void FocusHistoryItem(AiConversationSummaryViewModel item)
    {
        FindHistoryRow(item)?.Focus();
    }

    private AiConversationSummaryViewModel? GetFocusedHistoryItem()
    {
        var focused = TopLevel.GetTopLevel(this)?
            .FocusManager?
            .GetFocusedElement() as Visual;
        return FindHistoryItem(focused);
    }

    private Control? FindHistoryRow(AiConversationSummaryViewModel item)
    {
        return HistoryTable.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control =>
                control.Focusable &&
                (ReferenceEquals(control.DataContext, item) ||
                 control.GetVisualDescendants()
                     .OfType<StyledElement>()
                     .Any(element =>
                         ReferenceEquals(element.DataContext, item))));
    }

    private AiConversationSummaryViewModel? FindHistoryItem(
        Visual? source)
    {
        for (var current = source as StyledElement;
             current is not null && !ReferenceEquals(current, HistoryTable);
             current = current.Parent)
        {
            if (current.DataContext is AiConversationSummaryViewModel contextItem)
            {
                return contextItem;
            }
        }

        return source?
            .GetVisualDescendants()
            .OfType<StyledElement>()
            .Select(static element => element.DataContext)
            .OfType<AiConversationSummaryViewModel>()
            .FirstOrDefault();
    }

    private void OnAssistantViewPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && !IsVisible)
        {
            HistoryDialog.IsOpen = false;
        }
    }

    private void OnAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        Strings.CultureChanged += OnCultureChanged;
        AttachAssistant(DataContext as AiAssistantViewModel);
        UpdateHistoryHeaders();
    }

    private void OnDetachedFromVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        Strings.CultureChanged -= OnCultureChanged;
        AttachAssistant(null);
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshCulture);
            return;
        }

        RefreshCulture();
    }

    private void RefreshCulture()
    {
        if (!this.IsAttachedToVisualTree())
        {
            return;
        }

        UpdateHistoryHeaders();
        RefreshChatLabels();
        UpdateStatus();
        RefreshChat();
    }

    private void UpdateHistoryHeaders()
    {
        if (HistoryTable.Columns.Count > 0)
        {
            HistoryTable.Columns[0].Header =
                Strings.Get("AssistantHistoryConversation");
        }

        if (HistoryTable.Columns.Count > 1)
        {
            HistoryTable.Columns[1].Header =
                Strings.Get("AssistantHistoryTime");
        }
    }

    private void UpdateStatus()
    {
        var assistant = _assistant;
        if (assistant is null)
        {
            AssistantStatusText.IsVisible = false;
            return;
        }

        var (text, isError) = DescribeStatus(
            assistant.StatusKind,
            assistant.ErrorCategory);
        AssistantStatusText.Text = text;
        AssistantStatusText.IsVisible = text.Length != 0;
        AssistantStatusText.Classes.Set("error", isError);
    }

    private static (string Text, bool IsError) DescribeStatus(
        AssistantStatusKind kind,
        AiErrorCategory? error)
    {
        if (kind == AssistantStatusKind.Failed &&
            error is { } category)
        {
            var key = category switch
            {
                AiErrorCategory.Cancelled => "AssistantStatusCancelled",
                AiErrorCategory.UnsupportedProtocol =>
                    "AssistantStatusUnsupportedProtocol",
                AiErrorCategory.Authentication =>
                    "SettingsAiModelsAuthenticationFailed",
                AiErrorCategory.RateLimited =>
                    "SettingsAiModelsRateLimited",
                AiErrorCategory.RequestRejected =>
                    "SettingsAiModelsRequestRejected",
                AiErrorCategory.InvalidResponse =>
                    "SettingsAiModelsInvalidResponse",
                AiErrorCategory.Network =>
                    "SettingsAiModelsNetworkFailed",
                AiErrorCategory.BlockedByLocalPolicy =>
                    "SettingsAiModelsBlockedByLocalPolicy",
                _ => "AssistantStatusFailed",
            };
            return (
                Strings.Get(key),
                category != AiErrorCategory.Cancelled);
        }

        return kind switch
        {
            AssistantStatusKind.Ready => (string.Empty, false),
            AssistantStatusKind.ImageUnavailable => (Strings.Get("AssistantImageUnavailable"), true),
            AssistantStatusKind.Preparing =>
                (Strings.Get("AssistantStatusPreparing"), false),
            AssistantStatusKind.Sending =>
                (Strings.Get("AssistantStatusSending"), false),
            AssistantStatusKind.Cancelled =>
                (Strings.Get("AssistantStatusCancelled"), false),
            AssistantStatusKind.MissingConfiguration =>
                (Strings.Get("AssistantStatusMissingConfiguration"), false),
            AssistantStatusKind.UnsupportedProtocol =>
                (Strings.Get("AssistantStatusUnsupportedProtocol"), true),
            AssistantStatusKind.Unavailable =>
                (Strings.Get("AssistantStatusUnavailable"), true),
            _ => (Strings.Get("AssistantStatusFailed"), true),
        };
    }

}
