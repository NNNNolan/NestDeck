using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Services.Importing;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Imports;

public enum HostImportStage
{
    Sources,
    Preview,
    Result
}

public sealed class HostImportDiagnosticViewModel : LocalizedObservableObject
{
    public HostImportDiagnosticViewModel(ImportDiagnostic diagnostic)
    {
        Diagnostic = diagnostic ??
            throw new ArgumentNullException(nameof(diagnostic));
    }

    public ImportDiagnostic Diagnostic { get; }

    public string Code => Diagnostic.Code;

    public ImportSourceLocation Location => Diagnostic.Location;

    public string Message => HostImportText.Diagnostic(Diagnostic.Code);

    public string Origin => HostImportText.OriginLabel(Diagnostic.Location);
}

public sealed partial class HostImportViewModel : LocalizedObservableObject, IDisposable
{
    private static readonly (string Name, string Hint, string Asset, ImportFormat? Format, bool IsFolder)[] SourceDefinitions =
    [
        ("OpenSSH", "~/.ssh/config", "openssh.png", ImportFormat.OpenSsh, true),
        ("PuTTY", ".reg", "putty.png", ImportFormat.PuTTY, false),
        ("MobaXterm", "MobaXterm.ini / .mxtsessions", "mobaxterm.png", ImportFormat.MobaXterm, false),
        ("SecureCRT", "Sessions", "securecrt.png", ImportFormat.SecureCrt, true),
        ("Xshell", "Sessions", "xshell.png", ImportFormat.Xshell, true),
        ("FinalShell", "conn", "finalshell.png", ImportFormat.FinalShell, true),
        ("Tabby", "config.yaml", "tabby.png", ImportFormat.Tabby, false),
        ("Netcatty", ".csv", "netcatty.png", ImportFormat.Netcatty, false),
        ("1Remote", ".db", "1remote.png", ImportFormat.OneRemoteSqlite, false)
    ];

    private readonly HostImportService _service;
    private readonly Func<Task>? _afterCommit;
    private readonly object _operationLock = new();
    private CancellationTokenSource? _previewCancellation;
    private CancellationTokenSource? _commitCancellation;
    private HostImportPlan? _plan;
    private string? _effectiveTargetGroup;
    private int _operationGeneration;
    private bool _disposed;

    public HostImportViewModel(
        HostImportService service,
        Func<Task>? afterCommit = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _afterCommit = afterCommit;
        Sources = SourceDefinitions
            .Select(definition => new HostImportSourceViewModel(
                definition.Name,
                definition.Hint,
                definition.Asset,
                definition.Format,
                definition.IsFolder,
                ChooseSource))
            .ToArray();
    }

    public event EventHandler<HostImportPickRequest>? PickRequested;

    public IReadOnlyList<HostImportSourceViewModel> Sources { get; }

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSourceState))]
    [NotifyPropertyChangedFor(nameof(IsPreviewState))]
    [NotifyPropertyChangedFor(nameof(IsResultState))]
    private HostImportStage _stage;

    [ObservableProperty]
    private IReadOnlyList<HostImportRowViewModel> _rows = Array.Empty<HostImportRowViewModel>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlanDiagnostics))]
    private IReadOnlyList<HostImportDiagnosticViewModel> _planDiagnostics =
        Array.Empty<HostImportDiagnosticViewModel>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultDiagnostics))]
    private IReadOnlyList<HostImportDiagnosticViewModel> _resultDiagnostics =
        Array.Empty<HostImportDiagnosticViewModel>();

    private LocalizedMessage? _sourceNotice;
    private LocalizedMessage? _errorMessage;
    private LocalizedMessage? _notice;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isPreviewing;

    [ObservableProperty]
    private bool _isCommitting;

    [ObservableProperty]
    private bool _isIncomplete;

    [ObservableProperty]
    private string _targetGroupText = string.Empty;

    [ObservableProperty]
    private bool _isClearTargetGroup;

    [ObservableProperty]
    private bool _migrateCredentials;

    private LocalizedMessage? _targetGroupError;
    private LocalizedMessage? _sourceSummaryLabel;
    private LocalizedMessage? _planSummaryLabel;
    private LocalizedMessage? _busyLabel;

    [ObservableProperty]
    private int _resultAdded;

    [ObservableProperty]
    private int _resultUpdated;

    [ObservableProperty]
    private int _resultSkipped;

    [ObservableProperty]
    private int _resultFailed;

    [ObservableProperty]
    private int _resultUnselected;

    [ObservableProperty]
    private int _resultBlocked;

    public bool IsSourceState => Stage == HostImportStage.Sources;

    public bool IsPreviewState => Stage == HostImportStage.Preview;

    public bool IsResultState => Stage == HostImportStage.Result;

    public string? SourceNotice => _sourceNotice?.Text;

    public string? ErrorMessage => _errorMessage?.Text;

    public string? Notice => _notice?.Text;

    public string? TargetGroupError => _targetGroupError?.Text;

    public string SourceSummaryLabel =>
        _sourceSummaryLabel?.Text ?? string.Empty;

    public string PlanSummaryLabel =>
        _planSummaryLabel?.Text ?? string.Empty;

    public string BusyLabel => _busyLabel?.Text ?? string.Empty;

    public bool HasSourceNotice => !string.IsNullOrWhiteSpace(SourceNotice);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public bool HasPlanDiagnostics => PlanDiagnostics.Count > 0;

    public bool HasResultDiagnostics => ResultDiagnostics.Count > 0;

    public bool HasRows => Rows.Count > 0;

    public bool HasPendingSummary => IsPreviewState && Rows.Count > 0;

    public bool CanChooseSource => IsSourceState && !IsBusy;

    public bool CanSelectRows => IsPreviewState && !IsBusy;

    public bool HasCredentialMigrationOption => _plan?.CanMigrateCredentials == true;

    public bool CanMigrateSelectedCredentials =>
        CanSelectRows && HasCredentialMigrationOption &&
        Rows.Any(row => row.IsSelected && row.Row.CanMigrateCredentials);

    public bool CanClose => !IsCommitting;

    public bool CanBackToSources => IsPreviewState && !IsCommitting;

    public int PendingAddCount => Rows.Count(row =>
        row.Row.State == ImportPlanState.New && row.IsSelected);

    public int PendingUpdateCount => Rows.Count(row =>
        row.Row.State == ImportPlanState.Existing && row.HasSelectedFieldUpdates);

    public int PendingCount => PendingAddCount + PendingUpdateCount;

    public int PendingSkipCount => Rows.Count - PendingCount;

    public string PendingTitle => Strings.Get("ImportPendingTitle");

    public string PendingAddLabel => Strings.Format("ImportCountAdded", PendingAddCount);

    public string PendingUpdateLabel => Strings.Format("ImportCountUpdated", PendingUpdateCount);

    public string PendingSkipLabel => Strings.Format("ImportCountSkipped", PendingSkipCount);

    public string CommitLabel => Strings.Format("ImportConfirmCount", PendingCount);

    public string IncompleteMessage => Strings.Get("ImportPlanIncomplete");

    public string DiagnosticsTitle => Strings.Get("ImportDiagnosticsTitle");

    public string ResultSkippedDetail => Strings.Format(
        "ImportResultSkippedDetail",
        ResultUnselected,
        ResultBlocked);

    public string ResultSkippedDetailLabel =>
        ResultUnselected + ResultBlocked == 0 ? string.Empty : ResultSkippedDetail;

    public bool HasResultSkippedDetail => ResultUnselected + ResultBlocked > 0;

    public bool HasResultFailures => ResultFailed > 0;

    public bool CanCommit =>
        IsPreviewState &&
        _plan is not null &&
        !IsBusy &&
        PendingCount > 0 &&
        string.IsNullOrWhiteSpace(TargetGroupError);

    public string ResultAddedLabel => Strings.Format("ImportResultAdded", ResultAdded);

    public string ResultUpdatedLabel => Strings.Format("ImportResultUpdated", ResultUpdated);

    public string ResultSkippedLabel => Strings.Format("ImportResultSkipped", ResultSkipped);

    public string ResultFailedLabel => Strings.Format("ImportResultFailed", ResultFailed);

    internal HostImportPlan? CurrentPlan => _plan;

    [RelayCommand]
    private void Open()
    {
        if (_disposed || IsCommitting)
        {
            return;
        }

        CancelPreview();
        _plan = null;
        MigrateCredentials = false;
        Stage = HostImportStage.Sources;
        Rows = Array.Empty<HostImportRowViewModel>();
        PlanDiagnostics = Array.Empty<HostImportDiagnosticViewModel>();
        ResultDiagnostics = Array.Empty<HostImportDiagnosticViewModel>();
        SetSourceNotice(null);
        SetError(null);
        SetNotice(null);
        IsIncomplete = false;
        ResetTargetGroupOverride();
        IsBusy = false;
        IsPreviewing = false;
        SetBusyLabel(null);
        ResetResult();
        RefreshSummary();
        IsOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close()
    {
        if (IsCommitting)
        {
            return;
        }

        CancelPreview();
        MigrateCredentials = false;
        IsPreviewing = false;
        IsBusy = false;
        IsOpen = false;
    }

    [RelayCommand(CanExecute = nameof(CanBackToSources))]
    private void BackToSources()
    {
        if (IsCommitting)
        {
            return;
        }

        CancelPreview();
        _plan = null;
        MigrateCredentials = false;
        Stage = HostImportStage.Sources;
        Rows = Array.Empty<HostImportRowViewModel>();
        PlanDiagnostics = Array.Empty<HostImportDiagnosticViewModel>();
        SetSourceSummaryLabel(null);
        SetPlanSummaryLabel(null);
        SetNotice(null);
        SetError(null);
        IsIncomplete = false;
        ResetTargetGroupOverride();
        IsBusy = false;
        RefreshSummary();
    }

    [RelayCommand]
    private void ChooseAuto()
    {
        if (!CanChooseSource)
        {
            return;
        }

        RequestPick(
            Strings.Get("ImportFilePickerTitle"),
            ImportFormat.Auto,
            isFolder: false,
            PatternsFor(ImportFormat.Auto));
    }

    public async Task PreviewAsync(
        IReadOnlyList<string> paths,
        ImportFormat format = ImportFormat.Auto)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (_disposed || IsCommitting)
        {
            return;
        }

        if (paths.Count == 0)
        {
            SetError(new LocalizedMessage("ImportSelectionUnreadable"));
            return;
        }

        CancelPreview();
        _plan = null;
        MigrateCredentials = false;
        var cancellation = new CancellationTokenSource();
        int generation;
        lock (_operationLock)
        {
            _previewCancellation = cancellation;
            generation = ++_operationGeneration;
        }

        Stage = HostImportStage.Sources;
        SetSourceNotice(null);
        SetError(null);
        SetNotice(null);
        IsPreviewing = true;
        IsBusy = true;
        SetBusyLabel(new LocalizedMessage("ImportLoadingPreview"));

        try
        {
            var plan = await _service.PreviewAsync(
                new ImportRequest(paths, format),
                cancellation.Token);
            if (!IsCurrentOperation(generation))
            {
                return;
            }

            ApplyPlan(plan, selectNew: true);
            Stage = HostImportStage.Preview;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (ImportFormatException exception)
        {
            HostImportLog.Error("preview", exception);
            if (IsCurrentOperation(generation))
            {
                SetError(new LocalizedMessage(
                    "ImportPreviewFailedReason",
                    (Func<string>)(() =>
                        HostImportText.Diagnostic(exception.Code))));
                Stage = HostImportStage.Sources;
            }
        }
        catch (Exception exception)
        {
            HostImportLog.Error("preview", exception);
            if (IsCurrentOperation(generation))
            {
                SetError(new LocalizedMessage("ImportPreviewFailed"));
                Stage = HostImportStage.Sources;
            }
        }
        finally
        {
            lock (_operationLock)
            {
                if (ReferenceEquals(_previewCancellation, cancellation))
                {
                    _previewCancellation = null;
                }
            }

            cancellation.Dispose();
            if (IsCurrentOperation(generation))
            {
                IsPreviewing = false;
                IsBusy = false;
                SetBusyLabel(null);
                RefreshSummary();
            }
        }
    }

    public void ReportPickerError()
    {
        if (!_disposed)
        {
            SetError(new LocalizedMessage("ImportPickerError"));
        }
    }

    public void ReportUnreadableSelection()
    {
        if (!_disposed)
        {
            SetError(new LocalizedMessage("ImportSelectionUnreadable"));
        }
    }

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private async Task CommitAsync()
    {
        var plan = _plan;
        if (plan is null ||
            !CanCommit ||
            !TryResolveTargetGroup(out var targetGroup))
        {
            return;
        }

        var selections = Rows
            .Select(row => row.CreateSelection())
            .Where(selection => selection is not null)
            .Cast<ImportSelection>()
            .ToArray();
        if (selections.Length == 0)
        {
            return;
        }

        var migrateCredentials = MigrateCredentials && CanMigrateSelectedCredentials;
        var cancellation = new CancellationTokenSource();
        lock (_operationLock)
        {
            _commitCancellation = cancellation;
        }

        IsCommitting = true;
        IsBusy = true;
        SetBusyLabel(new LocalizedMessage("ImportLoadingCommit"));
        SetError(null);
        SetNotice(null);
        NotifyCommandStates();

        try
        {
            var result = migrateCredentials
                ? await _service.CommitWithCredentialsAsync(plan, selections, targetGroup, cancellation.Token)
                : await _service.CommitAsync(plan, selections, targetGroup, cancellationToken: cancellation.Token);
            if (_disposed)
            {
                return;
            }

            if (result.RefreshedPlan is not null)
            {
                ApplyPlan(result.RefreshedPlan, selectNew: false);
                SetNotice(new LocalizedMessage("ImportPreviewExpired"));
                Stage = HostImportStage.Preview;
                return;
            }

            ApplyResult(result);
            MigrateCredentials = false;
            Stage = HostImportStage.Result;
            if (result.Added + result.Updated > 0 && _afterCommit is not null)
            {
                try
                {
                    await _afterCommit();
                }
                catch (Exception exception)
                {
                    HostImportLog.Error("refresh", exception);
                    if (!_disposed)
                    {
                        SetError(new LocalizedMessage(
                            "ImportResultRefreshFailed"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_disposed && IsOpen)
            {
                SetError(new LocalizedMessage("ImportCommitCanceled"));
            }
        }
        catch (ImportFormatException exception) when (migrateCredentials)
        {
            HostImportLog.Error("commit", exception);
            if (!_disposed && IsOpen)
            {
                MigrateCredentials = false;
                if (exception.Code == "credential-source-changed")
                {
                    _plan = null;
                    RefreshSummary();
                }

                SetError(new LocalizedMessage(
                    "ImportCommitFailedReason",
                    (Func<string>)(() => HostImportText.Diagnostic(exception.Code))));
            }
        }
        catch (Exception exception)
        {
            HostImportLog.Error("commit", exception);
            if (!_disposed && IsOpen)
            {
                SetError(new LocalizedMessage("ImportCommitFailed"));
            }
        }
        finally
        {
            lock (_operationLock)
            {
                if (ReferenceEquals(_commitCancellation, cancellation))
                {
                    _commitCancellation = null;
                }
            }

            cancellation.Dispose();
            if (!_disposed)
            {
                IsCommitting = false;
                IsBusy = false;
                SetBusyLabel(null);
                NotifyCommandStates();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPreview();
        lock (_operationLock)
        {
            _commitCancellation?.Cancel();
        }

        foreach (var source in Sources)
        {
            source.Icon.Dispose();
        }
    }

    public async Task DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPreview();
        lock (_operationLock)
        {
            _commitCancellation?.Cancel();
        }

        var commitTask = CommitCommand.ExecutionTask;
        if (commitTask is not null)
        {
            try
            {
                await commitTask.ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                HostImportLog.Error("shutdown", exception);
            }
        }

        foreach (var source in Sources)
        {
            source.Icon.Dispose();
        }
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (!value && !IsCommitting)
        {
            CancelPreview();
            MigrateCredentials = false;
            IsPreviewing = false;
            IsBusy = false;
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanMigrateSelectedCredentials));
        NotifyCommandStates();
    }

    partial void OnIsCommittingChanged(bool value)
    {
        NotifyCommandStates();
    }

    partial void OnStageChanged(HostImportStage value)
    {
        OnPropertyChanged(nameof(CanMigrateSelectedCredentials));
        OnPropertyChanged(nameof(HasPendingSummary));
        NotifyCommandStates();
    }

    partial void OnTargetGroupTextChanged(string value)
    {
        RefreshTargetGroup();
    }

    partial void OnIsClearTargetGroupChanged(bool value)
    {
        RefreshTargetGroup();
    }

    partial void OnResultAddedChanged(int value) =>
        NotifyResultProperties();

    partial void OnResultUpdatedChanged(int value) =>
        NotifyResultProperties();

    partial void OnResultSkippedChanged(int value) =>
        NotifyResultProperties();

    partial void OnResultFailedChanged(int value) =>
        NotifyResultProperties();

    partial void OnResultUnselectedChanged(int value) =>
        NotifyResultProperties();

    partial void OnResultBlockedChanged(int value) =>
        NotifyResultProperties();

    private void ChooseSource(HostImportSourceViewModel source)
    {
        if (!CanChooseSource)
        {
            return;
        }

        if (!source.IsAvailable || source.Format is null)
        {
            SetSourceNotice(new LocalizedMessage(
                "ImportSourceUnavailable",
                source.Name));
            return;
        }

        SetSourceNotice(null);
        var title = source.IsFolderPicker
            ? source.Format == ImportFormat.OpenSsh
                ? Strings.Get("ImportOpenSshFolderTitle")
                : source.Name
            : Strings.Get("ImportFilePickerTitle");
        RequestPick(
            title,
            source.Format.Value,
            source.IsFolderPicker,
            PatternsFor(source.Format.Value));
    }

    private void RequestPick(
        string title,
        ImportFormat format,
        bool isFolder,
        IReadOnlyList<string> patterns)
    {
        var handler = PickRequested;
        if (handler is null)
        {
            ReportPickerError();
            return;
        }

        handler(
            this,
            new HostImportPickRequest(
                title,
                format,
                isFolder,
                patterns,
                Volatile.Read(ref _operationGeneration)));
    }

    internal bool IsPickerResultCurrent(int generation)
    {
        return !_disposed &&
               IsOpen &&
               IsSourceState &&
               Volatile.Read(ref _operationGeneration) == generation;
    }

    private void ApplyPlan(HostImportPlan plan, bool selectNew)
    {
        _plan = plan;
        MigrateCredentials = false;
        IsIncomplete = !plan.IsComplete;

        var migratableLocations = plan.Rows
            .Where(row => row.CanMigrateCredentials)
            .Select(row => row.Candidate.Location)
            .ToHashSet();
        var displayDiagnostics = plan.Diagnostics
            .Select(diagnostic => migratableLocations.Contains(diagnostic.Location)
                ? CredentialPresenceDiagnostic(diagnostic)
                : diagnostic)
            .ToArray();
        var diagnostics = displayDiagnostics
            .Select(diagnostic =>
                new HostImportDiagnosticViewModel(diagnostic))
            .DistinctBy(item => (item.Code, item.Location))
            .Take(8)
            .ToArray();
        PlanDiagnostics = diagnostics;

        var diagnosticsByLocation = displayDiagnostics
            .ToLookup(diagnostic => diagnostic.Location);
        var rows = plan.Rows
            .Select(row =>
            {
                var rowDiagnostics = diagnosticsByLocation[row.Candidate.Location]
                    .ToArray();
                return new HostImportRowViewModel(
                    row,
                    rowDiagnostics,
                    selectNew,
                    RefreshSummary);
            })
            .ToArray();
        Rows = rows;
        ApplyTargetGroupToRows();

        var sourceNames = rows
            .Select(row => HostImportText.FileName(
                row.Row.Candidate.Location.SourceName))
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        SetSourceSummaryLabel(sourceNames.Length switch
        {
            0 => null,
            1 => new LocalizedMessage(
                "ImportSourceSummary",
                sourceNames[0]),
            _ => new LocalizedMessage(
                "ImportSourceSummaryMany",
                sourceNames[0],
                sourceNames.Length - 1)
        });
        SetPlanSummaryLabel(new LocalizedMessage(
            "ImportPlanSummary",
            rows.Length,
            rows.Count(row => row.IsSelectable)));
        RefreshSummary();
    }

    private static ImportDiagnostic CredentialPresenceDiagnostic(ImportDiagnostic diagnostic) =>
        diagnostic.Code switch
        {
            "credential-migration-disabled" => diagnostic with { Code = "credential-source-present" },
            "gateway-credential-needs-binding" => diagnostic with { Code = "gateway-credential-source-present" },
            _ => diagnostic
        };

    private void ApplyResult(HostImportCommitResult result)
    {
        ResultAdded = result.Added;
        ResultUpdated = result.Updated;
        ResultSkipped = result.Skipped;
        ResultFailed = result.Failed;
        ResultUnselected = result.Unselected;
        ResultBlocked = result.Blocked;
        ResultDiagnostics = result.Diagnostics
            .Select(diagnostic =>
                new HostImportDiagnosticViewModel(diagnostic))
            .DistinctBy(item => (item.Code, item.Location))
            .Take(8)
            .ToArray();
        NotifyResultProperties();
    }

    private void ResetResult()
    {
        ResultAdded = 0;
        ResultUpdated = 0;
        ResultSkipped = 0;
        ResultFailed = 0;
        ResultUnselected = 0;
        ResultBlocked = 0;
        ResultDiagnostics = Array.Empty<HostImportDiagnosticViewModel>();
        NotifyResultProperties();
    }

    private void RefreshSummary()
    {
        OnPropertyChanged(nameof(HasCredentialMigrationOption));
        OnPropertyChanged(nameof(CanMigrateSelectedCredentials));
        if (MigrateCredentials && !Rows.Any(row => row.IsSelected && row.Row.CanMigrateCredentials))
        {
            MigrateCredentials = false;
        }

        OnPropertyChanged(nameof(PendingAddCount));
        OnPropertyChanged(nameof(PendingUpdateCount));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(PendingSkipCount));
        OnPropertyChanged(nameof(PendingAddLabel));
        OnPropertyChanged(nameof(PendingUpdateLabel));
        OnPropertyChanged(nameof(PendingSkipLabel));
        OnPropertyChanged(nameof(CommitLabel));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(HasPendingSummary));
        NotifyCommandStates();
    }

    private void RefreshTargetGroup()
    {
        if (TryResolveTargetGroup(out var targetGroup))
        {
            _effectiveTargetGroup = targetGroup;
            ApplyTargetGroupToRows();
        }
        else
        {
            _effectiveTargetGroup = null;
            ApplyTargetGroupToRows();
        }

        RefreshSummary();
    }

    private bool TryResolveTargetGroup(out string? targetGroup)
    {
        SetTargetGroupError(null);
        if (IsClearTargetGroup)
        {
            targetGroup = string.Empty;
            return true;
        }

        var value = TargetGroupText.Trim();
        if (value.Length == 0)
        {
            targetGroup = null;
            return true;
        }

        try
        {
            targetGroup = HostProfileRules.NormalizeGroupPath(value);
            return true;
        }
        catch (HostValidationException exception)
        {
            SetTargetGroupError(DescribeGroupError(exception));
            targetGroup = null;
            return false;
        }
    }

    private void ApplyTargetGroupToRows()
    {
        foreach (var row in Rows)
        {
            row.SetTargetGroup(_effectiveTargetGroup);
        }
    }

    private void ResetTargetGroupOverride()
    {
        _effectiveTargetGroup = null;
        TargetGroupText = string.Empty;
        IsClearTargetGroup = false;
        SetTargetGroupError(null);
    }

    private static LocalizedMessage DescribeGroupError(
        HostValidationException exception)
    {
        return new LocalizedMessage(exception.Errors.FirstOrDefault()?.Code switch
        {
            "too-long" => "ValueTooLong",
            "invalid-character" => "GroupPathInvalid",
            _ => "ValueInvalid"
        });
    }

    private void SetSourceNotice(LocalizedMessage? message)
    {
        _sourceNotice = message;
        OnPropertyChanged(nameof(SourceNotice));
        OnPropertyChanged(nameof(HasSourceNotice));
    }

    private void SetError(LocalizedMessage? message)
    {
        _errorMessage = message;
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    private void SetNotice(LocalizedMessage? message)
    {
        _notice = message;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void SetTargetGroupError(LocalizedMessage? message)
    {
        _targetGroupError = message;
        OnPropertyChanged(nameof(TargetGroupError));
        OnPropertyChanged(nameof(CanCommit));
        CommitCommand.NotifyCanExecuteChanged();
    }

    private void SetSourceSummaryLabel(LocalizedMessage? message)
    {
        _sourceSummaryLabel = message;
        OnPropertyChanged(nameof(SourceSummaryLabel));
    }

    private void SetPlanSummaryLabel(LocalizedMessage? message)
    {
        _planSummaryLabel = message;
        OnPropertyChanged(nameof(PlanSummaryLabel));
    }

    private void SetBusyLabel(LocalizedMessage? message)
    {
        _busyLabel = message;
        OnPropertyChanged(nameof(BusyLabel));
    }

    private void NotifyResultProperties()
    {
        OnPropertyChanged(nameof(ResultSkippedDetail));
        OnPropertyChanged(nameof(ResultSkippedDetailLabel));
        OnPropertyChanged(nameof(HasResultSkippedDetail));
        OnPropertyChanged(nameof(HasResultFailures));
        OnPropertyChanged(nameof(HasResultDiagnostics));
        OnPropertyChanged(nameof(ResultAddedLabel));
        OnPropertyChanged(nameof(ResultUpdatedLabel));
        OnPropertyChanged(nameof(ResultSkippedLabel));
        OnPropertyChanged(nameof(ResultFailedLabel));
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(CanChooseSource));
        OnPropertyChanged(nameof(CanSelectRows));
        OnPropertyChanged(nameof(CanClose));
        OnPropertyChanged(nameof(CanBackToSources));
        OnPropertyChanged(nameof(CanCommit));
        CloseCommand.NotifyCanExecuteChanged();
        BackToSourcesCommand.NotifyCanExecuteChanged();
        CommitCommand.NotifyCanExecuteChanged();
    }

    private void CancelPreview()
    {
        CancellationTokenSource? cancellation;
        lock (_operationLock)
        {
            _operationGeneration++;
            cancellation = _previewCancellation;
            _previewCancellation = null;
        }

        cancellation?.Cancel();
    }

    private bool IsCurrentOperation(int generation)
    {
        return !_disposed &&
               Volatile.Read(ref _operationGeneration) == generation;
    }

    private static IReadOnlyList<string> PatternsFor(ImportFormat format)
    {
        return format switch
        {
            ImportFormat.Csv => ["*.csv"],
            ImportFormat.MobaXterm => ["*.ini", "*.mxtsessions"],
            ImportFormat.Netcatty => ["*.csv"],
            ImportFormat.PuTTY => ["*.reg"],
            ImportFormat.SecureCrt => ["*.ini"],
            ImportFormat.Xshell => ["*.xsh"],
            ImportFormat.FinalShell => ["*_connect_config.json"],
            ImportFormat.Tabby => ["*.yaml", "*.yml"],
            ImportFormat.OneRemoteSqlite => ["*.db", "*.sqlite"],
            _ =>
            [
                "*.csv",
                "*.reg",
                "*.json",
                "*.ini",
                "*.mxtsessions",
                "*.xsh",
                "*.yaml",
                "*.yml",
                "*.db",
                "*.sqlite",
                "config"
            ]
        };
    }
}
