using Avalonia.Controls;
using Remote.Core.AI;
using Remote.Services.Ai;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Settings;
using Remote.UI.ViewModels.Workspace;

namespace Remote.UI.Views.Sessions;

public partial class SshTerminalPaneView
{
    private AppearanceSettingsViewModel? _translationSettings;
    private PublicDescriptionTranslationService? _publicTranslations;
    private CancellationTokenSource? _completionTranslations;
    private (PublicDescriptionSourceId Source, Control Row)[] _visibleTranslationRows = [];

    private void SubscribeTranslationSettings()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is not WorkspaceViewModel workspace ||
            workspace.Appearance is not { } settings || workspace.PublicTranslations is not { } service)
        {
            return;
        }

        _publicTranslations = service;
        _translationSettings = settings;
        settings.TranslationSettingsChanged += OnTranslationSettingsChanged;
        LayoutUpdated += OnCompletionLayoutUpdated;
        CompletionScrollViewer.ScrollChanged += OnCompletionLayoutUpdated;
    }

    private void UnsubscribeTranslationSettings()
    {
        if (_translationSettings is { } settings)
        {
            settings.TranslationSettingsChanged -= OnTranslationSettingsChanged;
            LayoutUpdated -= OnCompletionLayoutUpdated;
            CompletionScrollViewer.ScrollChanged -= OnCompletionLayoutUpdated;
            _translationSettings = null;
        }

        _publicTranslations = null;
    }

    private void OnTranslationSettingsChanged(object? sender, EventArgs e)
    {
        for (var index = 0; index < _completions.Count; index++)
        {
            var candidate = _completions[index];
            if (index < CompletionRows.Children.Count &&
                _completionDescriptions.TryGetValue(
                    CompletionRows.Children[index],
                    out var description))
            {
                description.Text = GetInlineDescription(candidate);
            }
        }

        CancelCompletionTranslations();
        RefreshCompletionTranslations();
    }

    private void OnCompletionLayoutUpdated(object? sender, EventArgs e) => RefreshCompletionTranslations();

    private void RefreshCompletionTranslations()
    {
        if (_translationSettings is not { } settings || _publicTranslations is not { } service)
        {
            return;
        }

        if (!CompletionPanel.IsEffectivelyVisible || _completions.Count == 0)
        {
            if (_visibleTranslationRows.Length != 0)
            {
                CancelCompletionTranslations();
            }

            return;
        }

        var viewportTop = CompletionScrollViewer.Offset.Y;
        var viewportBottom = viewportTop + CompletionScrollViewer.Viewport.Height;
        var rows = new List<(PublicDescriptionSourceId Source, Control Row)>();
        for (var index = 0; index < _completions.Count; index++)
        {
            var row = CompletionRows.Children[index];
            if (_completions[index] is
                {
                    DescriptionSource: { } source,
                    BuiltInChineseDescription: null,
                } &&
                row.Bounds.Height > 0 &&
                viewportBottom > viewportTop && row.Bounds.Bottom > viewportTop && row.Bounds.Top < viewportBottom)
            {
                rows.Add((source, row));
            }
        }

        if (_visibleTranslationRows.SequenceEqual(rows))
        {
            return;
        }

        CancelCompletionTranslations(clearStatus: false);
        if (rows.Count == 0)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _completionTranslations = cancellation;
        _visibleTranslationRows = rows.ToArray();
        var selectedRow = CompletionRows.Children[Math.Max(0, _selectedCompletion)];
        _ = LoadCompletionTranslationsAsync(
            service,
            rows.OrderByDescending(row => ReferenceEquals(row.Row, selectedRow)).ToArray(),
            settings.TranslationProvider,
            settings.TranslatePublicDescriptions,
            cancellation);
    }

    private async Task LoadCompletionTranslationsAsync(
        PublicDescriptionTranslationService service, (PublicDescriptionSourceId Source, Control Row)[] rows,
        string provider, bool allowRequest, CancellationTokenSource cancellation)
    {
        try
        {
            var missing = new List<(PublicDescriptionSourceId Source, Control Row)>();
            foreach (var (source, row) in rows)
            {
                var translated = await service.TranslateAsync(source, provider, allowRequest: false, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (translated is not null)
                {
                    ApplyCompletionTranslation(row, translated);
                }
                else if (allowRequest)
                {
                    missing.Add((source, row));
                }
            }

            foreach (var (source, row) in missing)
            {
                var translated = await service.TranslateAsync(source, provider, allowRequest: true, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (translated is not null)
                {
                    ApplyCompletionTranslation(row, translated);
                }
            }

            if (ReferenceEquals(_completionTranslations, cancellation))
            {
                CompletionTranslationStatus.IsVisible = false;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (AiServiceException exception) when (exception.Category == AiErrorCategory.Cancelled)
        {
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_completionTranslations, cancellation))
            {
                var label = provider == PublicDescriptionTranslationService.MyMemory
                    ? "MyMemory" : Strings.Get("SettingsTranslationCurrentAi");
                var detail = exception switch
                {
                    AiServiceException { Category: AiErrorCategory.RateLimited } => "TranslationRateLimited",
                    AiServiceException { Category: AiErrorCategory.Authentication } => "TranslationAuthentication",
                    _ => "TranslationUnavailable"
                };
                CompletionTranslationStatus.Text = Strings.Format(detail, label);
                CompletionTranslationStatus.IsVisible = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_completionTranslations, cancellation))
            {
                _completionTranslations = null;
            }

            cancellation.Dispose();
        }
    }

    private void ApplyCompletionTranslation(Control row, string translation)
    {
        if (_completionDescriptions.TryGetValue(row, out var description))
        {
            description.Text = translation;
        }
    }

    private void CancelCompletionTranslations(bool clearStatus = true)
    {
        var cancellation = _completionTranslations;
        _completionTranslations = null;
        _visibleTranslationRows = [];
        cancellation?.Cancel();
        if (clearStatus)
        {
            CompletionTranslationStatus.IsVisible = false;
        }
    }
}
