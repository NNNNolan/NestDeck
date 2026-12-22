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

    public AiAssistantView()
    {
        InitializeComponent();
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.ThreadSideMin)] = 11d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.ThreadSideMax)] = 11d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.NarrowThreadTopPadding)] = 12d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.NarrowTurnGap)] = 13d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.TurnBodyGap)] = 13d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.ReplyGap)] = 5d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockSideMin)] = 10d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockBottomPadding)] = 10d;
        Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockTopPadding)] = 38d;
        Chat.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.TypeSM)] = 11d;
        Chat.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.TypeBase)] = 11d;
        Chat.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.TypeLG)] = 12d;
        Chat.Resources[TokenTextEditorTokens.Key(TokenTextEditorTokenKind.EditorLineHeight)] = 18d;
        Chat.Resources[AiComposerTokens.Key(AiComposerTokenKind.ButtonGlyphSize)] = 14d;
        Chat.Resources[CardTokens.Key(CardTokenKind.ContentPadding)] = new Thickness(10);
        ApprovalMode.TemplateApplied += (_, args) =>
        {
            var popup = args.NameScope.Get<TKCode.Arc.Primitives.ArcPopup>("PART_Popup");
            popup.Opened += (_, _) =>
            {
                if (popup.Surface is { } menu)
                {
                    menu.MinWidth = 144;
                }
            };
        };
        ConfigureHistoryTable();
        DataContextChanged += OnDataContextChanged;
        PropertyChanged += OnAssistantViewPropertyChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        ConfigureChat();
    }

    internal Func<AiConversationSummaryViewModel, Task<bool>>?
        HistoryDeleteConfirmation { get; set; }

    private void OnSessionMenuClick(object? sender, RoutedEventArgs args)
    {
        if (SessionMenu.IsOpen)
        {
            SessionMenu.Close();
        }
        else if (sender is Arc.Button anchor)
        {
            SessionMenu.ShowAt(anchor);
        }
    }

    private void OnSessionMenuItemClick(object? sender, RoutedEventArgs args) => SessionMenu.Close();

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
        }

        _assistant = assistant;
        if (_assistant is not null)
        {
            _assistant.HistoryRequested += OnAssistantHistoryRequested;
            _assistant.PropertyChanged += OnAssistantPropertyChanged;
            _assistant.SshActionActivityChanged += OnSshActionActivityChanged;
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
                 nameof(AiAssistantViewModel.HasSessionContext) or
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
            return;
        }

        // Follow-up cards can arrive after the native reply has finished streaming.
        if (e.Activity is { CanApprove: true, Status: AiSshActionActivityStatus.Pending } &&
            Chat.CurrentConversation?.Turns.LastOrDefault()?.SelectedVersion?.Reply is { } reply &&
            reply.Tools.OfType<AiSshActionToolItem>().Any(item => item.Activity.MessageId == e.Activity.MessageId))
        {
            AddSshActionTool(reply, e.Activity);
        }
    }

    private void ConfigureHistoryTable()
    {
        HistoryTable.Resources[TableTokens.Key(TableTokenKind.HeaderHeight)] = 34d;
        HistoryTable.Resources[TableTokens.Key(TableTokenKind.RowHeight)] = 46d;
        HistoryTable.Resources[TableTokens.Key(TableTokenKind.CellInlinePadding)] = 12d;
        HistoryTable.Resources[TableTokens.Key(TableTokenKind.CellBlockPadding)] = 0d;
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
        HistoryTable.Tapped += OnHistoryTapped;
        HistoryTable.DoubleTapped += OnHistoryTapped;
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

        var currentLabel = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(10),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentStrong"),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        currentLabel.Bind(TextBlock.TextProperty, new Binding(nameof(AiConversationSummaryViewModel.CurrentBadge)));

        var title = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            FontWeight = FontWeight.SemiBold,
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

        var delete = CreateHistoryDeleteButton();
        var cell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16,*,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(0, 0, 5, 0),
            Focusable = true,
        };
        cell.Children.Add(current);
        Grid.SetColumn(title, 1);
        cell.Children.Add(title);
        var currentBadge = HistoryBadge(currentLabel, nameof(AiConversationSummaryViewModel.IsCurrent));
        var archivedBadge = HistoryBadge(archived, nameof(AiConversationSummaryViewModel.IsReadOnly));
        Grid.SetColumn(currentBadge, 2);
        cell.Children.Add(currentBadge);
        Grid.SetColumn(archivedBadge, 3);
        cell.Children.Add(archivedBadge);
        Grid.SetColumn(delete, 4);
        cell.Children.Add(delete);
        return HistoryCell(cell, showAccent: true);
    }

    private static Border HistoryBadge(TextBlock label, string visibilityProperty)
    {
        var badge = new Border
        {
            [!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceSubtle"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.Bind(IsVisibleProperty, new Binding(visibilityProperty));
        return badge;
    }

    private Control CreateHistoryTimeCell()
    {
        var time = new TextBlock
        {
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(11),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        time.Bind(
            TextBlock.TextProperty,
            new Binding(
                nameof(AiConversationSummaryViewModel.LastActivityLocalText)));
        return HistoryCell(time, showAccent: false);
    }

    private static Panel HistoryCell(Control content, bool showAccent)
    {
        var highlight = new Border
        {
            [!Border.BackgroundProperty] = new DynamicResourceExtension("AccentWash"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Accent"),
            BorderThickness = new Thickness(showAccent ? 2 : 0, 0, 0, 0),
            Margin = new Thickness(-12, 0),
            IsHitTestVisible = false,
        };
        highlight.Bind(IsVisibleProperty, new Binding(nameof(AiConversationSummaryViewModel.IsCurrent)));
        return new Panel { Height = 45, Children = { highlight, content } };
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
        if (HistoryDialog.Surface is { } surface)
        {
            surface.CornerRadius = new CornerRadius(14);
            surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceToken.PanelWidthLG)] = 700d;
            surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceToken.HeaderPadding)] = new Thickness(20, 14);
            surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceToken.BodyPadding)] = new Thickness(18, 14, 18, 18);
        }

        if (_assistant is not { Conversations.Count: > 0 })
        {
            return;
        }

        var first = _assistant.Conversations.FirstOrDefault(item => item.IsCurrent) ?? _assistant.Conversations[0];
        Dispatcher.UIThread.Post(
            () => FocusHistoryItem(first),
            DispatcherPriority.Loaded);
    }

    private void OnHistoryDialogClosed(
        object? sender,
        Arc.OverlayClosedEventArgs e)
    {
        FocusComposer();
    }

    private void OnHistoryTapped(object? sender, TappedEventArgs e)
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

        if (e.Key is Key.Up or Key.Down && _assistant?.Conversations is { Count: > 0 } conversations)
        {
            var index = Array.IndexOf(conversations.ToArray(), GetFocusedHistoryItem());
            var next = Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, conversations.Count - 1);
            FocusHistoryItem(conversations[next]);
            e.Handled = true;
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
