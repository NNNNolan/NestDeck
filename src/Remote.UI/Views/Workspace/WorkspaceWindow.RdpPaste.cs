using Avalonia.Interactivity;
using Avalonia.Threading;
using Remote.UI.ViewModels.Sessions;

namespace Remote.UI.Views.Workspace;

public partial class WorkspaceWindow
{
    private RdpSessionTabViewModel? _pendingRdpPasteSession;
    private long _pendingRdpPasteGeneration;

    private void OnRdpPasteClick(
        object? sender,
        RoutedEventArgs e)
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

        _pendingRdpPasteSession = session;
        _pendingRdpPasteGeneration = generation;
        _pendingSecureAttentionSession = null;
        _pendingSecureAttentionGeneration = 0;
        ClearPendingRdpClipboardAction();
        _focusRdpViewportAfterKeysMenu = true;
        CloseRdpKeyMenus();
        RestoreRdpViewportAfterMenuIfClosed();
    }

    private RdpSessionTabViewModel? TakePendingRdpPaste(
        out long generation)
    {
        var session = _pendingRdpPasteSession;
        generation = _pendingRdpPasteGeneration;
        _pendingRdpPasteSession = null;
        _pendingRdpPasteGeneration = 0;
        return session;
    }

    private void ClearPendingRdpPaste()
    {
        _pendingRdpPasteSession = null;
        _pendingRdpPasteGeneration = 0;
    }

    internal void CancelRdpClipboardPaste()
    {
        _rdpViewport?.CancelClipboardPaste();
    }
}
