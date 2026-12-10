using Remote.UI.Styles;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Remote.Rdp;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.Views.Sessions;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Workspace;

public partial class WorkspaceWindow
{
    private RdpClipboardAction? _pendingRdpClipboardAction;
    private RdpSessionTabViewModel? _pendingRdpClipboardSession;
    private long _pendingRdpClipboardGeneration;

    private void OnRdpCopyClick(
        object? sender,
        RoutedEventArgs e)
    {
        ScheduleRdpClipboardAction(RdpClipboardAction.Copy);
    }

    private void OnRdpAutotypeClick(
        object? sender,
        RoutedEventArgs e)
    {
        var session = _viewModel.SelectedRdpSession;
        if (session?.IsRdpAutotypeRunning == true)
        {
            _ = session.TryStopRdpAutotype();
            return;
        }

        ScheduleRdpClipboardAction(RdpClipboardAction.Autotype);
    }

    private void OnRdpSaveFilesClick(
        object? sender,
        RoutedEventArgs e)
    {
        var session = _viewModel.SelectedRdpSession;
        if (session?.IsRdpClipboardSaveRunning == true)
        {
            session.CancelRdpClipboardFileSave();
            ClearPendingRdpClipboardAction();
            _pendingSecureAttentionSession = null;
            _pendingSecureAttentionGeneration = 0;
            ClearPendingRdpPaste();
            _focusRdpViewportAfterKeysMenu = true;
            CloseRdpKeyMenus();
            RestoreRdpViewportAfterMenuIfClosed();
            return;
        }

        ScheduleRdpClipboardAction(RdpClipboardAction.SaveFiles);
    }

    private void ScheduleRdpClipboardAction(RdpClipboardAction action)
    {
        var session = _viewModel.SelectedRdpSession;
        if (session is null)
        {
            return;
        }

        var generation = session.CaptureInputGeneration();
        if (generation == 0)
        {
            return;
        }

        _pendingRdpClipboardAction = action;
        _pendingRdpClipboardSession = session;
        _pendingRdpClipboardGeneration = generation;
        _pendingSecureAttentionSession = null;
        _pendingSecureAttentionGeneration = 0;
        ClearPendingRdpPaste();
        _focusRdpViewportAfterKeysMenu = true;
        CloseRdpKeyMenus();
        RestoreRdpViewportAfterMenuIfClosed();
    }

    private RdpSessionTabViewModel? TakePendingRdpClipboardAction(
        out long generation,
        out RdpClipboardAction action)
    {
        var session = _pendingRdpClipboardSession;
        generation = _pendingRdpClipboardGeneration;
        action = _pendingRdpClipboardAction ?? RdpClipboardAction.None;
        _pendingRdpClipboardSession = null;
        _pendingRdpClipboardGeneration = 0;
        _pendingRdpClipboardAction = null;
        return session;
    }

    private void ClearPendingRdpClipboardAction()
    {
        _pendingRdpClipboardAction = null;
        _pendingRdpClipboardSession = null;
        _pendingRdpClipboardGeneration = 0;
    }

    private void ClearPendingRdpMenuActions()
    {
        ClearPendingRdpClipboardAction();
        ClearPendingRdpPaste();
        _pendingSecureAttentionSession = null;
        _pendingSecureAttentionGeneration = 0;
    }

    private async Task RunRdpClipboardActionAsync(
        RdpSessionTabViewModel session,
        long generation,
        RdpClipboardAction action)
    {
        if (!ReferenceEquals(_viewModel.SelectedRdpSession, session) ||
            session.CaptureInputGeneration() != generation)
        {
            return;
        }

        switch (action)
        {
            case RdpClipboardAction.Copy:
                if (_rdpViewport is not null)
                {
                    await _rdpViewport.StartClipboardCopyAsync(
                        session,
                        generation);
                }

                break;
            case RdpClipboardAction.Autotype:
                await StartRdpAutotypeAsync(session, generation);
                break;
            case RdpClipboardAction.SaveFiles:
                await StartRdpClipboardSaveAsync(session, generation);
                break;
        }
    }

    private async Task StartRdpAutotypeAsync(
        RdpSessionTabViewModel session,
        long generation)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            session.ShowClipboardPasteStatus("RdpAutotypeUnavailable");
            return;
        }

        RdpClipboardPasteContent? content;
        try
        {
            content = await RdpViewportView.ReadClipboardContentAsync(
                clipboard,
                CancellationToken.None);
        }
        catch (Exception)
        {
            session.ShowClipboardPasteStatus("RdpAutotypeUnavailable");
            return;
        }

        if (content is not { } clipboardContent ||
            clipboardContent.HasFiles ||
            clipboardContent.Text is not { } text ||
            !ReferenceEquals(_viewModel.SelectedRdpSession, session) ||
            session.CaptureInputGeneration() != generation)
        {
            session.ShowClipboardPasteStatus("RdpAutotypeNoText");
            return;
        }

        if (!RdpSessionTabViewModel.TryValidateRdpAutotypeText(
                text,
                out var validationError))
        {
            session.ShowClipboardPasteStatus(validationError);
            return;
        }

        var contentPanel = new StackPanel
        {
            Width = 420,
            Spacing = 10,
        };
        contentPanel.Children.Add(RdpActionField(
            Strings.Get("RdpAutotypeTarget"),
            $"{session.Host.Name}\n{session.Endpoint}"));
        contentPanel.Children.Add(RdpActionField(
            Strings.Get("RdpAutotypeLength"),
            text.Length.ToString()));
        contentPanel.Children.Add(RdpActionField(
            Strings.Get("RdpAutotypeInputs"),
            Strings.Get("RdpAutotypeInputBehavior")));

        var confirmed = await Arc.Dialog.ShowAsync(
            this,
            Strings.Get("RdpAutotypeConfirmTitle"),
            contentPanel,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                false,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                Strings.Get("RdpAutotypeStart"),
                true,
                Arc.ButtonVariant.Primary));
        FocusRdpViewport();
        RefreshRdpKeyboardCapture();
        if (confirmed is not true ||
            _rdpViewport is null ||
            !ReferenceEquals(_viewModel.SelectedRdpSession, session) ||
            session.CaptureInputGeneration() != generation)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(
            () => { },
            DispatcherPriority.Input);
        await session.StartRdpAutotypeAsync(
            generation,
            text,
            () => _rdpViewport?.IsInputContextCurrent(session) == true);
    }

    private async Task StartRdpClipboardSaveAsync(
        RdpSessionTabViewModel session,
        long generation)
    {
        var request = session.CaptureRdpClipboardSaveRequest(
            generation,
            out var failure);
        if (request is null)
        {
            session.ShowClipboardPasteStatus(failure switch
            {
                RdpClipboardActionFailure.ClipboardUnavailable or
                    RdpClipboardActionFailure.Unavailable =>
                    "RdpSaveFilesUnavailable",
                RdpClipboardActionFailure.NoFiles =>
                    "RdpSaveFilesNoFiles",
                _ => "RdpSaveFilesStale",
            });
            return;
        }

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            session.ShowClipboardPasteStatus("RdpSaveFilesUnavailable");
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = Strings.Get("RdpSaveFilesFolderTitle"),
                AllowMultiple = false,
            });
        var destination = folders.Count == 1
            ? folders[0].TryGetLocalPath()
            : null;
        if (string.IsNullOrWhiteSpace(destination) ||
            !Path.IsPathFullyQualified(destination) ||
            !Directory.Exists(destination))
        {
            if (folders.Count > 0)
            {
                session.ShowClipboardPasteStatus(
                    "RdpSaveFilesInvalidDestination");
            }

            return;
        }

        var conflictPolicy = await SelectRdpSaveConflictPolicyAsync();
        if (conflictPolicy is null ||
            !session.IsRdpClipboardSaveRequestCurrent(request))
        {
            if (conflictPolicy is null)
            {
                return;
            }

            session.ShowClipboardPasteStatus("RdpSaveFilesStale");
            return;
        }

        await session.StartRdpClipboardFileSaveAsync(
            request,
            destination,
            conflictPolicy.Value);
    }

    private async Task<RdpClipboardConflictPolicy?> SelectRdpSaveConflictPolicyAsync()
    {
        var content = new TextBlock
        {
            Width = 420,
            Text = Strings.Get("RdpSaveFilesConflictDescription"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        var result = await Arc.Dialog.ShowAsync(
            this,
            Strings.Get("RdpSaveFilesConflictTitle"),
            content,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                null,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                Strings.Get("RdpSaveFilesConflictSkip"),
                RdpClipboardConflictPolicy.Skip,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                Strings.Get("RdpSaveFilesConflictReplace"),
                RdpClipboardConflictPolicy.Replace,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                Strings.Get("RdpSaveFilesConflictRename"),
                RdpClipboardConflictPolicy.Rename,
                Arc.ButtonVariant.Primary));
        return result is RdpClipboardConflictPolicy policy
            ? policy
            : null;
    }

    private static StackPanel RdpActionField(string label, string value)
    {
        var panel = new StackPanel
        {
            Spacing = 2,
        };
        var labelBlock = new TextBlock
        {
            Text = label,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
        };
        labelBlock.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Muted"));
        panel.Children.Add(labelBlock);
        var valueBlock = new TextBlock
        {
            Text = value,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        valueBlock.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Ink"));
        panel.Children.Add(valueBlock);
        return panel;
    }

    private enum RdpClipboardAction
    {
        None,
        Copy,
        Autotype,
        SaveFiles,
    }
}
