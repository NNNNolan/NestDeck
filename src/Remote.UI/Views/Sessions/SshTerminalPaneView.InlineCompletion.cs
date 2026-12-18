using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Remote.Core.AI;
using Remote.Services.Ai;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Settings;
using Remote.UI.ViewModels.Workspace;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace Remote.UI.Views.Sessions;

public partial class SshTerminalPaneView
{
    private static readonly TimeSpan InlineCompletionDebounceDelay = TimeSpan.FromMilliseconds(325);
    private AiChatService? _inlineCompletionService;
    private AiSettingsViewModel? _inlineSettingsSource;
    private AiSettingsSnapshot? _inlineRuntimeSettings;
    private CancellationTokenSource? _inlineSettingsRequest;
    private long _inlineSettingsRevision;
    private CancellationTokenSource? _inlineRequest;
    private InlineCompletionContext? _lastInlineContext;
    private string? _inlineSuffix;

    internal string? InlineCompletionSuffix => _inlineSuffix;

    internal AiSettingsSnapshot? InlineRuntimeSettings => _inlineRuntimeSettings;

    private void SubscribeInlineCompletionSettings()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is not WorkspaceViewModel workspace)
        {
            return;
        }

        _inlineCompletionService = workspace.InlineCompletionService;
        _inlineSettingsSource = workspace.Appearance?.Ai;
        if (_inlineCompletionService is null)
        {
            return;
        }

        if (_inlineSettingsSource is not null)
        {
            _inlineSettingsSource.SettingsSaved += OnInlineSettingsSaved;
        }

        _ = ReloadInlineRuntimeSettingsAsync();
    }

    private void UnsubscribeInlineCompletionSettings()
    {
        if (_inlineSettingsSource is not null)
        {
            _inlineSettingsSource.SettingsSaved -= OnInlineSettingsSaved;
            _inlineSettingsSource = null;
        }

        var settingsRequest = _inlineSettingsRequest;
        _inlineSettingsRequest = null;
        settingsRequest?.Cancel();
        _inlineSettingsRevision++;
        _inlineRuntimeSettings = null;
        _inlineCompletionService = null;
        _lastInlineContext = null;
    }

    private void OnInlineSettingsSaved(object? sender, EventArgs args)
    {
        _inlineSettingsRevision++;
        _inlineRuntimeSettings = null;
        CancelInlineCompletion();
        InvalidateInlineTask();
        _lastInlineContext = null;
        _ = ReloadInlineRuntimeSettingsAsync();
    }

    private async Task ReloadInlineRuntimeSettingsAsync()
    {
        if (!_attached || TopLevel.GetTopLevel(this)?.DataContext is not WorkspaceViewModel workspace)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previous = _inlineSettingsRequest;
        _inlineSettingsRequest = cancellation;
        previous?.Cancel();
        var revision = ++_inlineSettingsRevision;
        try
        {
            var snapshot = await workspace.LoadAiSettingsAsync(cancellation.Token);
            if (!IsInlineSettingsContextCurrent(workspace, revision, cancellation))
            {
                return;
            }

            _inlineRuntimeSettings = snapshot;
            CancelInlineCompletion();
            InvalidateInlineTask();
            RefreshInlineCompletion();
            RefreshInlineTaskSurface();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (IsInlineSettingsContextCurrent(workspace, revision, cancellation))
            {
                _inlineRuntimeSettings = null;
                CancelInlineCompletion();
                _inlineTaskState = InlineTaskUiState.Failed;
                InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskUnavailable");
                ShowInlineCompletionStatus("AiSshInlineCompletionUnavailable");
                RefreshInlineTaskSurface();
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineSettingsRequest, cancellation))
            {
                _inlineSettingsRequest = null;
            }

            cancellation.Dispose();
        }
    }

    private bool IsInlineSettingsContextCurrent(
        WorkspaceViewModel workspace,
        long revision,
        CancellationTokenSource cancellation) =>
        _attached &&
        _inlineSettingsRevision == revision &&
        ReferenceEquals(_inlineSettingsRequest, cancellation) &&
        !cancellation.IsCancellationRequested &&
        ReferenceEquals(TopLevel.GetTopLevel(this)?.DataContext, workspace);

    private void RefreshInlineCompletion()
    {
        if (_inlineCompletionService is not { } service || _pane is not { } pane ||
            !CanShowCompletions(pane) || !pane.Session.IsSelected ||
            pane.GetInlineCompletionRequest() is not { } request ||
            !IsInlineCompletionEnabled(pane.Session.Host.Id, request.IsPrediction))
        {
            CancelInlineCompletion();
            return;
        }

        var context = new InlineCompletionContext(pane, pane.CurrentHandleGeneration, pane.CompletionRevision,
            _inputRevision, request);
        if (Equals(_lastInlineContext, context))
        {
            return;
        }

        CancelInlineCompletion();
        _lastInlineContext = context;
        var cancellation = new CancellationTokenSource();
        _inlineRequest = cancellation;
        _ = RequestInlineCompletionAsync(service, context, cancellation);
    }

    private async Task RequestInlineCompletionAsync(
        AiChatService service, InlineCompletionContext context, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(InlineCompletionDebounceDelay, cancellation.Token);
            if (!IsInlineContextCurrent(context))
            {
                return;
            }

            cancellation.CancelAfter(TimeSpan.FromSeconds(8));
            var suggestion = context.Request.IsPrediction
                ? await service.SuggestSshPredictionAsync(
                    context.Request.PublicContext!,
                    context.Pane.Session.Host.Id,
                    cancellation.Token)
                : await service.SuggestSshCompletionAsync(
                    context.Request.Draft,
                    context.Pane.Session.Host.Id,
                    cancellation.Token);
            if (ReferenceEquals(_inlineRequest, cancellation) && IsInlineContextCurrent(context) && !cancellation.IsCancellationRequested)
            {
                _inlineSuffix = suggestion;
                PositionInlineTaskButton();
                Terminal.InvalidateVisual();
            }
        }
        catch (OperationCanceledException)
            when (!ReferenceEquals(_inlineRequest, cancellation))
        {
        }
        catch (OperationCanceledException)
        {
            if (IsInlineContextCurrent(context))
            {
                ShowInlineCompletionStatus("AiSshInlineCompletionUnavailable");
            }
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_inlineRequest, cancellation) && IsInlineContextCurrent(context))
            {
                var key = exception switch
                {
                    AiServiceException { Category: AiErrorCategory.RateLimited } => "AiSshInlineCompletionRateLimited",
                    AiServiceException { Category: AiErrorCategory.Authentication } => "AiSshInlineCompletionAuthentication",
                    _ => "AiSshInlineCompletionUnavailable"
                };
                ShowInlineCompletionStatus(key);
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineRequest, cancellation))
            {
                _inlineRequest = null;
            }

            cancellation.Dispose();
        }
    }

    private void ShowInlineCompletionStatus(string key)
    {
        InlineCompletionStatus.Text = Strings.Get(key);
        InlineCompletionStatus.IsVisible = true;
    }

    private bool TryHandleInlineCompletionKey(SshTerminalPaneViewModel pane, KeyInput input)
    {
        if (GetShortcutModifiers(input) != KeyMods.None || _lastInlineContext is not { } context ||
            !ReferenceEquals(context.Pane, pane) || !IsInlineContextCurrent(context))
        {
            return false;
        }

        if (input.Key == TerminalKey.Escape && _inlineSuffix is not null)
        {
            if (context.Request.IsPrediction)
            {
                pane.DismissPrediction();
            }

            HideCompletions();
            return true;
        }

        if (input.Key != TerminalKey.ArrowRight || _inlineSuffix is not { } suffix ||
            Terminal.Snapshot is not { } frame || !InlineSuggestionFits(frame, suffix))
        {
            return false;
        }

        _inputRevision++;
        if (context.Request.IsPrediction)
        {
            pane.AcceptPrediction();
        }
        else
        {
            pane.TrackCompletionText(suffix);
        }

        HideCompletions();
        _ = pane.Session.SendTextInputAsync(pane, suffix);
        return true;
    }

    private bool IsInlineContextCurrent(InlineCompletionContext context) =>
        IsInputCurrent(context.Pane, context.Generation, context.InputRevision) && CanShowCompletions(context.Pane) &&
        context.Pane.CompletionRevision == context.DraftRevision &&
        Equals(context.Pane.GetInlineCompletionRequest(), context.Request);

    private bool IsInlineCompletionEnabled(Guid hostId, bool prediction) =>
        _inlineRuntimeSettings is { } settings &&
        settings.Enabled &&
        (prediction ? settings.EnablePredictNext : settings.EnableSshInlineCompletion) &&
        !settings.CompletionExcludedHosts.Contains(hostId);

    private void CancelInlineCompletion()
    {
        var cancellation = _inlineRequest;
        _inlineRequest = null;
        cancellation?.Cancel();
        InlineCompletionStatus.IsVisible = false;
        if (_inlineSuffix is not null)
        {
            _inlineSuffix = null;
            PositionInlineTaskButton();
            Terminal.InvalidateVisual();
        }
    }

    private static bool InlineSuggestionFits(FrameSnapshot frame, string suffix)
    {
        var cursor = frame.Cursor;
        if (!cursor.Visible || cursor.Column < 0 || cursor.Column >= frame.Columns - suffix.Length ||
            (uint)cursor.Row >= (uint)frame.Rows.Length)
        {
            return false;
        }

        var row = frame.Rows[cursor.Row];
        for (var index = 0; index <= suffix.Length; index++)
        {
            if (row.TextAt(cursor.Column + index) is not (null or " "))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record InlineCompletionContext(
        SshTerminalPaneViewModel Pane,
        long? Generation,
        long DraftRevision,
        long InputRevision,
        InlineCompletionRequest Request);

    private sealed class InlineCompletionLayer(SshTerminalPaneView owner) : ITerminalRenderLayer
    {
        private string? _cachedText;
        private FontFamily? _cachedFontFamily;
        private double _cachedFontSize;
        private IBrush? _cachedBrush;
        private FormattedText? _cachedFormattedText;

        public TerminalLayerPlacement Placement => TerminalLayerPlacement.AboveText;

        public void Render(DrawingContext draw, TerminalRenderContext context)
        {
            if (owner._inlineSuffix is not { } suffix || owner.Terminal.Snapshot is not { } frame ||
                owner._lastInlineContext is not { } input || !owner.IsInlineContextCurrent(input) || !InlineSuggestionFits(frame, suffix))
            {
                ResetTextCache();
                return;
            }

            var cursor = frame.Cursor;
            var cells = context.CellBounds(cursor.Column + 1, cursor.Row, suffix.Length);
            if (Application.Current?.Resources["TerminalMuted"] is not IBrush muted)
            {
                return;
            }

            var fontFamily = owner.Terminal.FontFamily;
            var fontSize = owner.Terminal.FontSize;
            if (_cachedFormattedText is null ||
                !string.Equals(_cachedText, suffix, StringComparison.Ordinal) ||
                !Equals(_cachedFontFamily, fontFamily) ||
                _cachedFontSize != fontSize ||
                !ReferenceEquals(_cachedBrush, muted))
            {
                _cachedText = suffix;
                _cachedFontFamily = fontFamily;
                _cachedFontSize = fontSize;
                _cachedBrush = muted;
                _cachedFormattedText = new FormattedText(
                    suffix,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(fontFamily),
                    fontSize,
                    muted);
            }

            var text = _cachedFormattedText;
            draw.DrawText(text, new Point(cells.X, cells.Y + Math.Max(0, (cells.Height - text.Height) / 2)));
        }

        private void ResetTextCache()
        {
            _cachedText = null;
            _cachedFontFamily = null;
            _cachedFontSize = 0;
            _cachedBrush = null;
            _cachedFormattedText = null;
        }
    }
}
