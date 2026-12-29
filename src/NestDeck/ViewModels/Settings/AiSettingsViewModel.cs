using System.Security;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Services.Ai;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Settings;

public sealed class AiProtocolOption : LocalizedObservableObject
{
    private readonly string _resourceKey;

    internal AiProtocolOption(AiProtocol value, string resourceKey)
    {
        Value = value;
        _resourceKey = resourceKey;
    }

    public AiProtocol Value { get; }

    public string DisplayName => Strings.Get(_resourceKey);

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(DisplayName));
    }
}

public sealed class AiReasoningEffortOption : LocalizedObservableObject
{
    private readonly string _resourceKey;

    internal AiReasoningEffortOption(AiReasoningEffort value, string resourceKey)
    {
        Value = value;
        _resourceKey = resourceKey;
    }

    public AiReasoningEffort Value { get; }

    public string DisplayName => Strings.Get(_resourceKey);

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(DisplayName));
    }
}

public sealed class AiContextWindowOption : LocalizedObservableObject
{
    private readonly string _resourceKey;

    internal AiContextWindowOption(int value, string resourceKey)
    {
        Value = value;
        _resourceKey = resourceKey;
    }

    public int Value { get; }

    public string DisplayName => Strings.Get(_resourceKey);

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(DisplayName));
    }
}

public sealed partial class AiSettingsViewModel :
    LocalizedObservableObject,
    IDisposable
{
    private static readonly int[] PauseStepPresets = [0, 20, 50, 100, 200];
    private static readonly int[] ToolPresets = [8, 16, 25, 50, 100];

    private readonly AiSettingsService _service;
    private readonly IReadOnlyList<AiProtocolOption> _protocolOptions;
    private readonly IReadOnlyList<AiReasoningEffortOption> _reasoningEffortOptions;
    private readonly IReadOnlyList<AiContextWindowOption> _contextWindowOptions;
    private AiSettingsSnapshot? _saved;
    private FeedbackMessage? _loadError;
    private FeedbackMessage? _status;
    private FeedbackMessage? _modelListStatus;
    private Operation? _currentOperation;
    private IReadOnlyList<string> _modelChoices = [string.Empty];
    private bool _isSettingsActive;
    private bool _isClearKeyPending;
    private bool _isApplyingState;
    private int _disposed;

    public event EventHandler? SettingsSaved;

    public event EventHandler? SaveSucceeded;

    internal Func<Task<bool>>? ConfirmHttpSaveAsync { get; set; }

    public AiSettingsViewModel(AiSettingsService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _protocolOptions =
        [
            new(
                AiProtocol.OpenAiChatCompletions,
                "SettingsAiProtocolOpenAiChatCompletions"),
            new(
                AiProtocol.OpenAiResponses,
                "SettingsAiProtocolOpenAiResponses"),
            new(
                AiProtocol.AnthropicMessages,
                "SettingsAiProtocolAnthropicMessages"),
        ];
        _selectedProtocol = _protocolOptions[0];
        _reasoningEffortOptions =
        [
            new(AiReasoningEffort.ModelDefault, "SettingsAiReasoningModelDefault"),
            new(AiReasoningEffort.Off, "SettingsAiReasoningOff"),
            new(AiReasoningEffort.Low, "SettingsAiReasoningLow"),
            new(AiReasoningEffort.Medium, "SettingsAiReasoningMedium"),
            new(AiReasoningEffort.High, "SettingsAiReasoningHigh"),
        ];
        _contextWindowOptions =
        [
            new(1_000_000, "SettingsAiContext1M"),
            new(256 * 1024, "SettingsAiContext256K"),
            new(0, "SettingsAiContextCustom"),
        ];
        _selectedReasoningEffort = _reasoningEffortOptions[0];
        _selectedContextWindow = _contextWindowOptions[0];
    }

    public IReadOnlyList<AiProtocolOption> ProtocolOptions =>
        _protocolOptions;

    public IReadOnlyList<AiReasoningEffortOption> ReasoningEffortOptions =>
        _reasoningEffortOptions;

    public IReadOnlyList<AiContextWindowOption> ContextWindowOptions =>
        _contextWindowOptions;

    [ObservableProperty]
    private AiProtocolOption _selectedProtocol;

    [ObservableProperty]
    private string _baseAddress = string.Empty;

    [ObservableProperty]
    private string _newApiKey = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<string> _availableModels = [];

    [ObservableProperty]
    private string _selectedModel = string.Empty;

    [ObservableProperty]
    private bool _enableSshInlineCompletion;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private AiReasoningEffortOption _selectedReasoningEffort;

    [ObservableProperty]
    private AiContextWindowOption _selectedContextWindow;

    [ObservableProperty]
    private string _customContextWindow = string.Empty;

    [ObservableProperty]
    private string _maxOutputTokens = "4096";

    [ObservableProperty]
    private string _reviewModel = string.Empty;

    [ObservableProperty]
    private string _inlineTaskModel = string.Empty;

    [ObservableProperty]
    private string _completionModel = string.Empty;

    [ObservableProperty]
    private bool _enableInlineTask = true;

    [ObservableProperty]
    private bool _enablePredictNext;

    [ObservableProperty]
    private string _rules = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<int> _pauseStepChoices = PauseStepPresets;

    [ObservableProperty]
    private int _pauseEverySteps;

    [ObservableProperty]
    private IReadOnlyList<int> _maxToolChoices = ToolPresets;

    [ObservableProperty]
    private int _maxToolsPerReply = 25;

    [ObservableProperty]
    private string _inlineExcludedHostIds = string.Empty;

    [ObservableProperty]
    private string _completionExcludedHostIds = string.Empty;

    public bool IsCustomContextWindow => SelectedContextWindow.Value == 0;

    public IReadOnlyList<string> ModelChoices => _modelChoices;

    public string SavedModel => _saved?.Model ?? string.Empty;

    public bool HasSavedModel => SavedModel.Length != 0;

    public bool ShowSavedModel =>
        HasSavedModel &&
        !string.Equals(SelectedModel, SavedModel, StringComparison.Ordinal);

    public string ModelPlaceholder =>
        HasSavedModel && !HasDestinationChanges
            ? SavedModel
            : Strings.Get("SettingsAiSelectModel");

    public bool IsLoaded => _saved is not null;

    public bool HasSavedApiKey => _saved?.HasApiKey == true;

    public IReadOnlyList<Guid> CompletionExcludedHosts =>
        _saved?.CompletionExcludedHosts ?? [];

    public IReadOnlyList<Guid> PredictionExcludedHosts =>
        _saved?.CompletionExcludedHosts ?? [];

    public bool IsClearKeyPending => _isClearKeyPending;

    public bool IsLoading => _currentOperation?.Kind == AiOperation.Load;

    public bool IsSaving => _currentOperation?.Kind == AiOperation.Save;

    public bool IsGettingModels =>
        _currentOperation?.Kind == AiOperation.GetModels;

    public bool IsBusy => _currentOperation is not null;

    public bool IsFormEnabled => IsLoaded && !IsLoading && !IsSaving;

    public bool CanEditApiKey =>
        IsFormEnabled && !IsClearKeyPending;

    public bool CanSave =>
        IsFormEnabled &&
        !IsGettingModels &&
        !string.IsNullOrWhiteSpace(BaseAddress) &&
        HasValidModelSelection;

    public bool CanCancel =>
        IsLoaded && !IsLoading && !IsSaving;

    public bool CanGetModels =>
        IsFormEnabled &&
        !IsGettingModels &&
        !IsClearKeyPending &&
        !string.IsNullOrWhiteSpace(BaseAddress);

    public bool CanClearApiKey =>
        IsFormEnabled &&
        HasSavedApiKey &&
        !IsClearKeyPending;

    public bool CanRetryLoad => HasLoadError && !IsBusy;

    public bool HasLoadError => _loadError is not null;

    internal bool IsInlineTaskAvailableFor(Guid hostId)
    {
        try
        {
            return Enabled &&
                   EnableInlineTask &&
                   !ParseHostIds(InlineExcludedHostIds).Contains(hostId);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal int InlineTaskPauseEverySteps => PauseEverySteps;

    internal int InlineTaskMaxTools => MaxToolsPerReply;

    public string LoadErrorText => _loadError?.Message.Text ?? string.Empty;

    public bool HasStatus => _status is not null;

    public string StatusText => _status?.Message.Text ?? string.Empty;

    public bool IsStatusError => _status?.IsError == true;

    public bool HasModelListStatus => _modelListStatus is not null;

    public string ModelListStatus =>
        _modelListStatus?.Message.Text ?? string.Empty;

    public bool IsModelListError =>
        _modelListStatus?.IsError == true;

    public string ApiKeyStatus
    {
        get
        {
            if (!IsLoaded)
            {
                return string.Empty;
            }

            if (IsClearKeyPending)
            {
                return Strings.Get("SettingsAiKeyWillClear");
            }

            if (HasNewApiKey)
            {
                return Strings.Get(
                    HasSavedApiKey
                        ? "SettingsAiKeyWillReplace"
                        : "SettingsAiKeyWillSave");
            }

            return Strings.Get(
                HasSavedApiKey
                    ? "SettingsAiKeySaved"
                    : "SettingsAiKeyNotSaved");
        }
    }

    public bool IsDirty
    {
        get
        {
            if (_saved is null)
            {
                return false;
            }

            return !string.Equals(
                       BaseAddress,
                       _saved.BaseAddress,
                       StringComparison.Ordinal) ||
                   (SelectedModel.Length != 0 &&
                    !string.Equals(
                        SelectedModel,
                        _saved.Model,
                        StringComparison.Ordinal)) ||
                   SelectedProtocol.Value != _saved.Protocol ||
                   Enabled != _saved.Enabled ||
                   SelectedReasoningEffort.Value != _saved.ReasoningEffort ||
                   !string.Equals(ReviewModel, _saved.ReviewModel ?? string.Empty, StringComparison.Ordinal) ||
                   !string.Equals(InlineTaskModel, _saved.InlineTaskModel ?? string.Empty, StringComparison.Ordinal) ||
                   !string.Equals(CompletionModel, _saved.CompletionModel ?? string.Empty, StringComparison.Ordinal) ||
                   !string.Equals(MaxOutputTokens, _saved.MaxOutputTokens.ToString(), StringComparison.Ordinal) ||
                   EffectiveContextWindow != _saved.ContextWindow ||
                   EnableInlineTask != _saved.EnableInlineTask ||
                   EnableSshInlineCompletion != _saved.EnableSshInlineCompletion ||
                   EnablePredictNext != _saved.EnablePredictNext ||
                   !string.Equals(Rules, _saved.Rules ?? string.Empty, StringComparison.Ordinal) ||
                   PauseEverySteps != _saved.PauseEverySteps ||
                   MaxToolsPerReply != _saved.MaxToolsPerReply ||
                   !string.Equals(
                       NormalizeHostIdsText(InlineExcludedHostIds),
                       FormatHostIds(_saved.InlineExcludedHosts),
                       StringComparison.Ordinal) ||
                   !string.Equals(
                       NormalizeHostIdsText(CompletionExcludedHostIds),
                       FormatHostIds(_saved.CompletionExcludedHosts),
                       StringComparison.Ordinal) ||
                   HasNewApiKey ||
                   IsClearKeyPending;
        }
    }

    internal bool IsSettingsActive => _isSettingsActive;

    private bool HasNewApiKey =>
        !string.IsNullOrWhiteSpace(NewApiKey);

    private int EffectiveContextWindow =>
        SelectedContextWindow.Value != 0
            ? SelectedContextWindow.Value
            : int.TryParse(CustomContextWindow, out var value)
                ? value
                : -1;

    private static string NormalizeHostIdsText(string value) =>
        string.Join(
            ',',
            value.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal));

    private static string FormatHostIds(IReadOnlyList<Guid> values) =>
        string.Join(
            ',',
            values
                .Select(static value => value.ToString("D"))
                .Order(StringComparer.Ordinal));

    private static IReadOnlyList<Guid> ParseHostIds(string value)
    {
        var ids = new List<Guid>();
        foreach (var token in value.Split(
                     [',', ';', ' ', '\r', '\n', '\t'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Guid.TryParse(token, out var id) || id == Guid.Empty)
            {
                throw new ArgumentException("The AI excluded host identifiers are invalid.");
            }

            if (!ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private bool HasDestinationChanges =>
        _saved is not null &&
        (!string.Equals(
             BaseAddress,
             _saved.BaseAddress,
             StringComparison.Ordinal) ||
         SelectedProtocol.Value != _saved.Protocol ||
         HasNewApiKey);

    private bool HasCurrentModelChoice =>
        SelectedModel.Length != 0 &&
        AvailableModels.Contains(
            SelectedModel,
            StringComparer.Ordinal);

    private bool HasValidModelSelection =>
        HasCurrentModelChoice ||
        (!HasDestinationChanges && SavedModel.Length != 0);

    private string ModelToSave =>
        HasCurrentModelChoice
            ? SelectedModel
            : !HasDestinationChanges
                ? SavedModel
                : string.Empty;

    internal void BeginSettings()
    {
        _isSettingsActive = true;
        CancelOperation(notify: false);
        ResetAllState();
    }

    internal void EndSettings()
    {
        _isSettingsActive = false;
        CancelOperation(notify: false);
        ResetAllState();
    }

    public Task ActivateAsync()
    {
        if (!_isSettingsActive ||
            IsLoaded ||
            _currentOperation is not null ||
            Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        return LoadFromServiceAsync();
    }

    public void Deactivate()
    {
        var operation = _currentOperation;
        var keyChanged = HasNewApiKey || IsClearKeyPending;
        CancelOperation(notify: false);
        ClearKeyInput(notify: false);
        ClearStatus(notify: false);
        ClearModelListStatus(notify: false);

        if (keyChanged || operation?.Kind == AiOperation.GetModels)
        {
            ClearModelDiscovery(notify: false);
        }

        if (operation?.Kind is AiOperation.Load or AiOperation.Save)
        {
            ResetContentState(notify: false);
        }

        NotifyStatusChanged();
        NotifyModelListStatusChanged();
        NotifyDerivedStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRetryLoad))]
    private async Task RetryLoadAsync()
    {
        await LoadFromServiceAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanGetModels))]
    private async Task GetModelsAsync()
    {
        if (!CanGetModels)
        {
            return;
        }

        var baseAddress = BaseAddress;
        var protocol = SelectedProtocol.Value;
        using var draftKey = HasNewApiKey
            ? SecretMaterial.FromString(NewApiKey)
            : null;
        ClearModelDiscovery(notify: false);
        var operation = BeginOperation(AiOperation.GetModels);
        NotifyModelListStatusChanged();
        try
        {
            var models = await _service.GetModelsAsync(
                    baseAddress,
                    protocol,
                    draftKey,
                    operation.Token)
                .ConfigureAwait(true);
            if (!IsCurrent(operation))
            {
                return;
            }

            _isApplyingState = true;
            try
            {
                AvailableModels = models.ToArray();
                SelectedModel = string.Empty;
            }
            finally
            {
                _isApplyingState = false;
            }
            RefreshModelChoices();

            SetModelListStatus(
                AvailableModels.Count == 0
                    ? new LocalizedMessage("SettingsAiModelsEmpty")
                    : new LocalizedMessage(
                        "SettingsAiModelsFetched",
                        AvailableModels.Count),
                isError: AvailableModels.Count == 0);
            NotifyDerivedStateChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (AiServiceException exception)
        {
            if (!IsCurrent(operation) ||
                exception.Category == AiErrorCategory.Cancelled)
            {
                return;
            }

            SetModelListStatus(
                GetModelListFailure(exception.Category),
                isError: true);
        }
        catch (ArgumentException)
        {
            if (!IsCurrent(operation))
            {
                return;
            }

            SetModelListStatus(
                new LocalizedMessage("SettingsAiInvalidConfiguration"),
                isError: true);
        }
        catch (Exception exception) when (IsExpectedStorageFailure(exception))
        {
            if (!IsCurrent(operation))
            {
                return;
            }

            SetModelListStatus(
                new LocalizedMessage("SettingsAiModelsFailed"),
                isError: true);
        }
        finally
        {
            CompleteOperation(operation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        var baseAddress = BaseAddress;
        var protocol = SelectedProtocol.Value;
        var model = ModelToSave;
        var keyChange = IsClearKeyPending
            ? AiKeyChange.Clear
            : HasNewApiKey
                ? AiKeyChange.Replace
                : AiKeyChange.Keep;
        AiSettingsEdit edit;
        try
        {
            edit = CreateEdit(baseAddress, model, protocol);
        }
        catch (ArgumentException)
        {
            ClearStatus();
            SetStatus(
                new LocalizedMessage("SettingsAiInvalidConfiguration"),
                isError: true);
            return;
        }

        using var replacement = keyChange == AiKeyChange.Replace
            ? SecretMaterial.FromString(NewApiKey)
            : null;
        var operation = BeginOperation(AiOperation.Save);
        var committed = false;
        var succeeded = false;
        ClearStatus();
        try
        {
            if (AiSettingsService.RequiresHttpConfirmation(baseAddress, _saved!.BaseAddress) &&
                (ConfirmHttpSaveAsync is null || !await ConfirmHttpSaveAsync() || !IsCurrent(operation)))
            {
                return;
            }

            var result = await _service.SaveAsync(
                    edit,
                    keyChange,
                    replacement,
                    operation.Token)
                .ConfigureAwait(true);
            committed = true;
            if (!IsCurrent(operation))
            {
                return;
            }

            succeeded = !result.KeyCleanupFailed;
            ApplySaved(result.Settings, preserveModels: true);
            SetStatus(
                new LocalizedMessage(
                    result.KeyCleanupFailed
                        ? "SettingsAiSavedKeyCleanupFailed"
                        : "SettingsAiSaved"),
                isError: result.KeyCleanupFailed);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException)
        {
            if (!IsCurrent(operation))
            {
                return;
            }

            SetStatus(
                new LocalizedMessage("SettingsAiInvalidConfiguration"),
                isError: true);
        }
        catch (Exception exception) when (IsExpectedStorageFailure(exception))
        {
            if (!IsCurrent(operation))
            {
                return;
            }

            SetStatus(
                new LocalizedMessage("SettingsAiSaveFailed"),
                isError: true);
        }
        finally
        {
            CompleteOperation(operation);
            if (committed)
            {
                SettingsSaved?.Invoke(this, EventArgs.Empty);
            }

            if (succeeded)
            {
                SaveSucceeded?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync()
    {
        CancelOperation(notify: false);
        ClearKeyInput(notify: false);
        ClearStatus(notify: false);
        ClearModelListStatus(notify: false);
        NotifyStatusChanged();
        NotifyModelListStatusChanged();
        NotifyDerivedStateChanged();
        await LoadFromServiceAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanClearApiKey))]
    private void ClearApiKey()
    {
        if (!CanClearApiKey)
        {
            return;
        }

        _isApplyingState = true;
        try
        {
            NewApiKey = string.Empty;
            _isClearKeyPending = true;
            if (_currentOperation?.Kind == AiOperation.GetModels)
            {
                CancelOperation(notify: false);
            }

            AvailableModels = [];
            SelectedModel = string.Empty;
            _status = null;
            _modelListStatus = null;
        }
        finally
        {
            _isApplyingState = false;
        }

        NotifyStatusChanged();
        NotifyModelListStatusChanged();
        NotifyDerivedStateChanged();
    }

    private async Task LoadFromServiceAsync()
    {
        if (!_isSettingsActive ||
            _currentOperation is not null ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ClearLoadError(notifyState: false);
        var operation = BeginOperation(AiOperation.Load);
        try
        {
            var snapshot = await _service.LoadAsync(operation.Token)
                .ConfigureAwait(true);
            if (!IsCurrent(operation))
            {
                return;
            }

            ApplySaved(snapshot, preserveModels: false);
            ClearLoadError();
            ClearStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsExpectedStorageFailure(exception))
        {
            if (!IsCurrent(operation))
            {
                return;
            }

            ResetContentState(notify: false);
            SetLoadError(new LocalizedMessage("SettingsAiLoadFailed"));
        }
        finally
        {
            CompleteOperation(operation);
        }
    }

    private void ApplySaved(
        AiSettingsSnapshot snapshot,
        bool preserveModels)
    {
        _isApplyingState = true;
        try
        {
            _saved = snapshot;
            Enabled = snapshot.Enabled;
            EnableSshInlineCompletion = snapshot.EnableSshInlineCompletion;
            ReviewModel = snapshot.ReviewModel ?? string.Empty;
            InlineTaskModel = snapshot.InlineTaskModel ?? string.Empty;
            CompletionModel = snapshot.CompletionModel ?? string.Empty;
            SelectedReasoningEffort = GetReasoningEffortOption(snapshot.ReasoningEffort);
            SelectContextWindow(snapshot.ContextWindow);
            MaxOutputTokens = snapshot.MaxOutputTokens.ToString();
            EnableInlineTask = snapshot.EnableInlineTask;
            EnablePredictNext = snapshot.EnablePredictNext;
            Rules = snapshot.Rules ?? string.Empty;
            PauseEverySteps = snapshot.PauseEverySteps;
            MaxToolsPerReply = snapshot.MaxToolsPerReply;
            RefreshLimitChoices();
            InlineExcludedHostIds = FormatHostIds(snapshot.InlineExcludedHosts);
            CompletionExcludedHostIds = FormatHostIds(snapshot.CompletionExcludedHosts);
            BaseAddress = snapshot.BaseAddress;
            SelectedProtocol = GetProtocolOption(snapshot.Protocol);
            NewApiKey = string.Empty;
            _isClearKeyPending = false;
            if (!preserveModels)
            {
                AvailableModels = [];
                SelectedModel = string.Empty;
            }
            else if (!HasCurrentModelChoice)
            {
                SelectedModel = string.Empty;
            }
        }
        finally
        {
            _isApplyingState = false;
        }
        RefreshModelChoices();

        if (!preserveModels)
        {
            ClearModelListStatus();
        }

        NotifyDerivedStateChanged();
    }

    private void ResetAllState()
    {
        ResetContentState(notify: false);
        _loadError = null;
        _status = null;
        _modelListStatus = null;
        NotifyLoadErrorChanged();
        NotifyStatusChanged();
        NotifyModelListStatusChanged();
        NotifyDerivedStateChanged();
    }

    private AiSettingsEdit CreateEdit(
        string baseAddress,
        string model,
        AiProtocol protocol)
    {
        var contextWindow = EffectiveContextWindow;
        if (contextWindow <= 0 ||
            !int.TryParse(MaxOutputTokens, out var maxOutputTokens) ||
            maxOutputTokens <= 0)
        {
            throw new ArgumentException("The AI numeric settings are invalid.");
        }

        return new AiSettingsEdit(
            baseAddress,
            model,
            protocol,
            enabled: Enabled,
            reviewModel: ReviewModel,
            inlineTaskModel: InlineTaskModel,
            completionModel: CompletionModel,
            reasoningEffort: SelectedReasoningEffort.Value,
            contextWindow: contextWindow,
            maxOutputTokens: maxOutputTokens,
            enableInlineTask: EnableInlineTask,
            enableSshInlineCompletion: EnableSshInlineCompletion,
            enablePredictNext: EnablePredictNext,
            rules: Rules,
            pauseEverySteps: PauseEverySteps,
            maxToolsPerReply: MaxToolsPerReply,
            inlineExcludedHostIds: ParseHostIds(InlineExcludedHostIds),
            completionExcludedHostIds: ParseHostIds(CompletionExcludedHostIds));
    }

    private AiReasoningEffortOption GetReasoningEffortOption(
        AiReasoningEffort value) =>
        _reasoningEffortOptions.FirstOrDefault(option => option.Value == value) ??
        _reasoningEffortOptions[0];

    private void SelectContextWindow(int value)
    {
        var option = _contextWindowOptions.FirstOrDefault(
            candidate => candidate.Value == value && value != 0);
        if (option is null)
        {
            SelectedContextWindow = _contextWindowOptions[^1];
            CustomContextWindow = value.ToString();
            return;
        }

        SelectedContextWindow = option;
        CustomContextWindow = string.Empty;
    }

    private void ResetContentState(bool notify = true)
    {
        _isApplyingState = true;
        try
        {
            _saved = null;
            Enabled = false;
            EnableSshInlineCompletion = false;
            ReviewModel = string.Empty;
            InlineTaskModel = string.Empty;
            CompletionModel = string.Empty;
            SelectedReasoningEffort = _reasoningEffortOptions[0];
            SelectedContextWindow = _contextWindowOptions[0];
            CustomContextWindow = string.Empty;
            MaxOutputTokens = "4096";
            EnableInlineTask = true;
            EnablePredictNext = false;
            Rules = string.Empty;
            PauseEverySteps = 0;
            MaxToolsPerReply = 25;
            RefreshLimitChoices();
            InlineExcludedHostIds = string.Empty;
            CompletionExcludedHostIds = string.Empty;
            BaseAddress = string.Empty;
            SelectedProtocol = _protocolOptions[0];
            NewApiKey = string.Empty;
            _isClearKeyPending = false;
            AvailableModels = [];
            SelectedModel = string.Empty;
        }
        finally
        {
            _isApplyingState = false;
        }
        RefreshModelChoices();

        if (notify)
        {
            NotifyDerivedStateChanged();
        }
    }

    private void ClearKeyInput(bool notify = true)
    {
        if (string.IsNullOrEmpty(NewApiKey) && !_isClearKeyPending)
        {
            return;
        }

        _isApplyingState = true;
        try
        {
            NewApiKey = string.Empty;
            _isClearKeyPending = false;
        }
        finally
        {
            _isApplyingState = false;
        }

        if (notify)
        {
            NotifyDerivedStateChanged();
        }
    }

    private void ClearModelDiscovery(bool notify = true)
    {
        _isApplyingState = true;
        try
        {
            AvailableModels = [];
            SelectedModel = string.Empty;
        }
        finally
        {
            _isApplyingState = false;
        }
        RefreshModelChoices();

        ClearModelListStatus(notify: false);
        if (notify)
        {
            NotifyModelListStatusChanged();
            NotifyDerivedStateChanged();
        }
    }

    private void InvalidateModelCatalog()
    {
        if (_currentOperation?.Kind == AiOperation.GetModels)
        {
            CancelOperation(notify: false);
        }

        ClearModelDiscovery();
    }

    private void SetStatus(LocalizedMessage message, bool isError)
    {
        _status = new FeedbackMessage(message, isError);
        NotifyStatusChanged();
    }

    private void ClearStatus(bool notify = true)
    {
        if (_status is null)
        {
            return;
        }

        _status = null;
        if (notify)
        {
            NotifyStatusChanged();
        }
    }

    private void SetModelListStatus(
        LocalizedMessage message,
        bool isError)
    {
        _modelListStatus = new FeedbackMessage(message, isError);
        NotifyModelListStatusChanged();
    }

    private void ClearModelListStatus(bool notify = true)
    {
        if (_modelListStatus is null)
        {
            return;
        }

        _modelListStatus = null;
        if (notify)
        {
            NotifyModelListStatusChanged();
        }
    }

    private void SetLoadError(LocalizedMessage message)
    {
        _loadError = new FeedbackMessage(message, IsError: true);
        NotifyLoadErrorChanged();
        NotifyDerivedStateChanged();
    }

    private void ClearLoadError(bool notifyState = true)
    {
        if (_loadError is null)
        {
            return;
        }

        _loadError = null;
        NotifyLoadErrorChanged();
        if (notifyState)
        {
            NotifyDerivedStateChanged();
        }
    }

    partial void OnBaseAddressChanged(string value)
    {
        if (_isApplyingState)
        {
            return;
        }

        InvalidateModelCatalog();
        ClearStatus();
    }

    partial void OnNewApiKeyChanged(string value)
    {
        if (_isApplyingState)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            _isClearKeyPending = false;
        }

        InvalidateModelCatalog();
        ClearStatus();
    }

    partial void OnSelectedProtocolChanged(AiProtocolOption value)
    {
        if (_isApplyingState)
        {
            return;
        }

        InvalidateModelCatalog();
        ClearStatus();
    }

    partial void OnSelectedModelChanged(string value)
    {
        if (_isApplyingState)
        {
            return;
        }

        ClearStatus();
        NotifyDerivedStateChanged();
    }

    partial void OnAvailableModelsChanged(IReadOnlyList<string> value)
    {
        if (_isApplyingState)
        {
            return;
        }

        RefreshModelChoices();
        NotifyDerivedStateChanged();
    }

    partial void OnEnabledChanged(bool value) => OnAuxiliarySettingChanged();

    partial void OnReviewModelChanged(string value) => OnAuxiliaryModelChanged();

    partial void OnInlineTaskModelChanged(string value) => OnAuxiliaryModelChanged();

    partial void OnCompletionModelChanged(string value) => OnAuxiliaryModelChanged();

    partial void OnSelectedReasoningEffortChanged(AiReasoningEffortOption value) =>
        OnAuxiliarySettingChanged();

    partial void OnSelectedContextWindowChanged(AiContextWindowOption value)
    {
        OnPropertyChanged(nameof(IsCustomContextWindow));
        OnAuxiliarySettingChanged();
    }

    partial void OnCustomContextWindowChanged(string value) => OnAuxiliarySettingChanged();

    partial void OnMaxOutputTokensChanged(string value) => OnAuxiliarySettingChanged();

    partial void OnEnableInlineTaskChanged(bool value) => OnAuxiliarySettingChanged();

    partial void OnEnableSshInlineCompletionChanged(bool value) => OnAuxiliarySettingChanged();

    partial void OnEnablePredictNextChanged(bool value) => OnAuxiliarySettingChanged();

    partial void OnRulesChanged(string value) => OnAuxiliarySettingChanged();

    partial void OnPauseEveryStepsChanged(int value)
    {
        RefreshLimitChoices();
        OnAuxiliarySettingChanged();
    }

    partial void OnMaxToolsPerReplyChanged(int value)
    {
        RefreshLimitChoices();
        OnAuxiliarySettingChanged();
    }

    partial void OnInlineExcludedHostIdsChanged(string value) => OnAuxiliarySettingChanged();

    partial void OnCompletionExcludedHostIdsChanged(string value) => OnAuxiliarySettingChanged();

    private void OnAuxiliaryModelChanged()
    {
        RefreshModelChoices();
        OnAuxiliarySettingChanged();
    }

    private void RefreshLimitChoices()
    {
        var pauseStepChoices = PauseStepPresets
            .Append(PauseEverySteps)
            .Where(static value => value is >= 0 and <= 1000)
            .Distinct()
            .Order()
            .ToArray();
        if (!PauseStepChoices.SequenceEqual(pauseStepChoices))
        {
            PauseStepChoices = pauseStepChoices;
        }

        var maxToolChoices = ToolPresets
            .Append(MaxToolsPerReply)
            .Where(static value => value is >= 1 and <= 100)
            .Distinct()
            .Order()
            .ToArray();
        if (!MaxToolChoices.SequenceEqual(maxToolChoices))
        {
            MaxToolChoices = maxToolChoices;
        }
    }

    private void RefreshModelChoices()
    {
        if (_isApplyingState)
        {
            return;
        }

        var models = new List<string> { string.Empty };
        foreach (var model in AvailableModels
                     .Append(SavedModel)
                     .Append(ReviewModel)
                     .Append(InlineTaskModel)
                     .Append(CompletionModel)
                     .Where(static model => !string.IsNullOrWhiteSpace(model)))
        {
            if (!models.Contains(model, StringComparer.Ordinal))
            {
                models.Add(model);
            }
        }

        if (models.SequenceEqual(_modelChoices, StringComparer.Ordinal))
        {
            return;
        }

        _modelChoices = models;
        OnPropertyChanged(nameof(ModelChoices));
    }

    private void OnAuxiliarySettingChanged()
    {
        if (_isApplyingState)
        {
            return;
        }

        ClearStatus();
        OnPropertyChanged(nameof(IsDirty));
    }

    private void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(IsStatusError));
    }

    private void NotifyModelListStatusChanged()
    {
        OnPropertyChanged(nameof(ModelListStatus));
        OnPropertyChanged(nameof(HasModelListStatus));
        OnPropertyChanged(nameof(IsModelListError));
    }

    private void NotifyLoadErrorChanged()
    {
        OnPropertyChanged(nameof(LoadErrorText));
        OnPropertyChanged(nameof(HasLoadError));
    }

    private void NotifyDerivedStateChanged()
    {
        OnPropertyChanged(string.Empty);
        SaveCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        GetModelsCommand.NotifyCanExecuteChanged();
        ClearApiKeyCommand.NotifyCanExecuteChanged();
        RetryLoadCommand.NotifyCanExecuteChanged();
    }

    private Operation BeginOperation(AiOperation operation)
    {
        var previous = _currentOperation;
        if (previous is not null)
        {
            _currentOperation = null;
            previous.Cancel();
        }

        var current = new Operation(operation);
        _currentOperation = current;
        NotifyDerivedStateChanged();
        return current;
    }

    private void CompleteOperation(Operation operation)
    {
        var isCurrent = ReferenceEquals(_currentOperation, operation);
        if (isCurrent)
        {
            _currentOperation = null;
        }

        operation.Dispose();
        if (isCurrent)
        {
            NotifyDerivedStateChanged();
        }
    }

    private bool IsCurrent(Operation operation)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               _isSettingsActive &&
               ReferenceEquals(_currentOperation, operation) &&
               !operation.Token.IsCancellationRequested;
    }

    private void CancelOperation(bool notify = true)
    {
        var operation = _currentOperation;
        if (operation is null)
        {
            return;
        }

        _currentOperation = null;
        operation.Cancel();
        if (notify)
        {
            NotifyDerivedStateChanged();
        }
    }

    private AiProtocolOption GetProtocolOption(AiProtocol protocol)
    {
        return _protocolOptions.FirstOrDefault(
                   option => option.Value == protocol) ??
               _protocolOptions[0];
    }

    private static bool IsExpectedStorageFailure(Exception exception)
    {
        return exception is ArgumentException or IOException or
            UnauthorizedAccessException or SecurityException or
            InvalidDataException or JsonException or
            SecretStoreException or AiServiceException;
    }

    private static LocalizedMessage GetModelListFailure(
        AiErrorCategory category)
    {
        return new LocalizedMessage(category switch
        {
            AiErrorCategory.Authentication =>
                "SettingsAiModelsAuthenticationFailed",
            AiErrorCategory.RateLimited =>
                "SettingsAiModelsRateLimited",
            AiErrorCategory.RequestRejected =>
                "SettingsAiModelsRequestRejected",
            AiErrorCategory.UnsupportedProtocol =>
                "SettingsAiModelsUnsupportedProtocol",
            AiErrorCategory.InvalidResponse =>
                "SettingsAiModelsInvalidResponse",
            AiErrorCategory.Network =>
                "SettingsAiModelsNetworkFailed",
            AiErrorCategory.BlockedByLocalPolicy =>
                "SettingsAiModelsBlockedByLocalPolicy",
            _ => "SettingsAiModelsFailed",
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isSettingsActive = false;
        CancelOperation(notify: false);
        _isApplyingState = true;
        try
        {
            NewApiKey = string.Empty;
            _isClearKeyPending = false;
        }
        finally
        {
            _isApplyingState = false;
        }
    }

    private sealed class Operation
    {
        private readonly CancellationTokenSource _cancellation = new();

        public Operation(AiOperation kind)
        {
            Kind = kind;
            Token = _cancellation.Token;
        }

        public AiOperation Kind { get; }

        public CancellationToken Token { get; }

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            finally
            {
                _cancellation.Dispose();
            }
        }

        public void Dispose()
        {
            _cancellation.Dispose();
        }
    }

    private sealed record FeedbackMessage(
        LocalizedMessage Message,
        bool IsError);

    private enum AiOperation
    {
        Load,
        Save,
        GetModels,
    }
}
