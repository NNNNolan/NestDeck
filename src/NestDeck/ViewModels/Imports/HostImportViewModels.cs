using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Importing;
using NestDeck.Services.Importing;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Imports;

public sealed class HostImportSourceViewModel : LocalizedObservableObject
{
    public HostImportSourceViewModel(
        string name,
        string hint,
        string assetName,
        ImportFormat? format,
        bool isFolderPicker,
        Action<HostImportSourceViewModel> choose)
    {
        ArgumentNullException.ThrowIfNull(choose);

        Name = name;
        Hint = hint;
        Format = format;
        IsFolderPicker = isFolderPicker;
        Icon = LoadIcon(assetName);
        ChooseCommand = new RelayCommand(() => choose(this));
    }

    public string Name { get; }

    public string Hint { get; }

    public Bitmap Icon { get; }

    public ImportFormat? Format { get; }

    public bool IsFolderPicker { get; }

    public bool IsAvailable => Format is not null;

    public string HelpText => Format is null
        ? Strings.Format("ImportSourceUnavailable", Name)
        : Hint;

    public IRelayCommand ChooseCommand { get; }

    private static Bitmap LoadIcon(string assetName)
    {
        using var stream = AssetLoader.Open(
            new Uri($"avares://NestDeck/Assets/Import/{assetName}"));
        return new Bitmap(stream);
    }
}

public sealed record HostImportPickRequest(
    string Title,
    ImportFormat Format,
    bool IsFolder,
    IReadOnlyList<string> Patterns,
    int Generation);

public sealed partial class HostImportDifferenceViewModel : LocalizedObservableObject
{
    private readonly Action _changed;
    private readonly Func<string> _currentValue;
    private readonly Func<string> _importedValue;

    public HostImportDifferenceViewModel(
        ImportUpdateFields field,
        Func<string> currentValue,
        Func<string> importedValue,
        Action changed)
    {
        _changed = changed;
        Field = field;
        _currentValue = currentValue;
        _importedValue = importedValue;
    }

    public ImportUpdateFields Field { get; }

    public string Label => Strings.Get(Field switch
    {
        ImportUpdateFields.Name => "Name",
        ImportUpdateFields.Group => "Group",
        ImportUpdateFields.Tags => "Tags",
        _ => throw new ArgumentOutOfRangeException(nameof(Field)),
    });

    public string CurrentValue => _currentValue();

    public string ImportedValue => _importedValue();

    [ObservableProperty]
    private bool _isSelected;

    public void RefreshImportedValue()
    {
        OnPropertyChanged(nameof(ImportedValue));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        _changed();
    }
}

public sealed partial class HostImportRowViewModel : LocalizedObservableObject
{
    private readonly IReadOnlyList<ImportDiagnostic> _diagnostics;
    private readonly IReadOnlyList<HostImportDifferenceViewModel> _differences;
    private readonly Action _selectionChanged;
    private string? _targetGroupOverride;

    public HostImportRowViewModel(
        ImportPlanRow row,
        IReadOnlyList<ImportDiagnostic> diagnostics,
        bool selectNew,
        Action selectionChanged)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(diagnostics);
        _selectionChanged = selectionChanged;
        _diagnostics = diagnostics;

        Row = row;
        IsNew = row.State == ImportPlanState.New;
        IsSelectable = row.IsSelectable;
        _isSelected = IsNew &&
                      selectNew &&
                      !diagnostics.Any(diagnostic =>
                          string.Equals(
                              diagnostic.Code,
                              HostImportText.MottyRouteUnverifiedCode,
                              StringComparison.OrdinalIgnoreCase));
        Name = HostImportText.Clean(row.Candidate.Host.Name, 160);
        _differences = BuildDifferences(row);
    }

    public ImportPlanRow Row { get; }

    public int Index => Row.Index;

    public bool IsNew { get; }

    public bool IsSelectable { get; }

    public string StatusLabel => HostImportText.State(Row.State);

    public string ReasonLabel => BuildReason(Row, _diagnostics);

    public string DetailLabel => string.Join(
        " ",
        _diagnostics
            .Select(diagnostic => HostImportText.Diagnostic(diagnostic.Code))
            .Where(label => !string.Equals(label, ReasonLabel, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Take(2));

    public bool HasDetail => DetailLabel.Length > 0;

    public string OriginLabel =>
        HostImportText.OriginLabel(Row.Candidate.Location);

    public string Name { get; }

    public string ConnectionLabel => Strings.Format(
        "ImportConnectionSummary",
        HostImportText.Protocol(Row.Candidate.Host.Protocol),
        HostImportText.Clean(Row.Candidate.Host.Address, 120),
        HostImportText.Port(Row.Candidate.Host.Port),
        HostImportText.Username(Row.Candidate.Host.Username));

    public string GroupLabel => BuildGroupLabel(Row);

    public string SelectLabel => Strings.Get("ImportSelectToAdd");

    public IReadOnlyList<HostImportDifferenceViewModel> Differences => _differences;

    public bool HasDifferences => _differences.Count > 0;

    public string DetailsLabel => Strings.Get(
        IsExpanded ? "ImportHideDifferences" : "ImportReviewDifferences");

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsLabel))]
    private bool _isExpanded;

    public bool HasSelectedFieldUpdates =>
        GetSelectedFields() != ImportUpdateFields.None;

    public ImportSelection? CreateSelection()
    {
        if (Row.State == ImportPlanState.New && IsSelected)
        {
            return new ImportSelection(Index);
        }

        var fields = GetSelectedFields();
        return Row.State == ImportPlanState.Existing && fields != ImportUpdateFields.None
            ? new ImportSelection(Index, fields)
            : null;
    }

    public void SetTargetGroup(string? targetGroup)
    {
        if (string.Equals(_targetGroupOverride, targetGroup, StringComparison.Ordinal))
        {
            return;
        }

        _targetGroupOverride = targetGroup;
        OnPropertyChanged(nameof(GroupLabel));

        var groupDifference = _differences.FirstOrDefault(
            difference => difference.Field == ImportUpdateFields.Group);
        groupDifference?.RefreshImportedValue();
        OnPropertyChanged(nameof(HasSelectedFieldUpdates));
    }

    public void ClearSelection()
    {
        IsSelected = false;
        foreach (var difference in _differences)
        {
            difference.IsSelected = false;
        }
    }

    [RelayCommand]
    private void ToggleDetails()
    {
        IsExpanded = !IsExpanded;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        _selectionChanged();
    }

    private IReadOnlyList<HostImportDifferenceViewModel> BuildDifferences(
        ImportPlanRow row)
    {
        if (row.State != ImportPlanState.Existing)
        {
            return Array.Empty<HostImportDifferenceViewModel>();
        }

        var differences = new List<HostImportDifferenceViewModel>();
        if ((row.AvailableUpdates & ImportUpdateFields.Name) != 0)
        {
            differences.Add(new HostImportDifferenceViewModel(
                ImportUpdateFields.Name,
                () => HostImportText.Clean(row.ExistingName, 160),
                () => HostImportText.Clean(row.Candidate.Host.Name, 160),
                OnDifferenceChanged));
        }

        if ((row.AvailableUpdates & ImportUpdateFields.Group) != 0)
        {
            differences.Add(new HostImportDifferenceViewModel(
                ImportUpdateFields.Group,
                () => HostImportText.Group(row.ExistingGroupPath),
                () => HostImportText.Group(EffectiveTargetGroupPath),
                OnDifferenceChanged));
        }

        if ((row.AvailableUpdates & ImportUpdateFields.Tags) != 0)
        {
            differences.Add(new HostImportDifferenceViewModel(
                ImportUpdateFields.Tags,
                () => HostImportText.Tags(row.ExistingTags),
                () => HostImportText.Tags(row.Candidate.Host.Tags),
                OnDifferenceChanged));
        }

        return differences;
    }

    private void OnDifferenceChanged()
    {
        OnPropertyChanged(nameof(HasSelectedFieldUpdates));
        _selectionChanged();
    }

    private string EffectiveTargetGroupPath =>
        _targetGroupOverride ?? Row.Candidate.Host.GroupPath;

    private ImportUpdateFields GetSelectedFields()
    {
        var fields = _differences
            .Where(difference => difference.IsSelected)
            .Aggregate(
                ImportUpdateFields.None,
                (current, difference) => current | difference.Field);
        if ((fields & ImportUpdateFields.Group) != 0 &&
            string.Equals(
                Row.ExistingGroupPath,
                EffectiveTargetGroupPath,
                StringComparison.Ordinal))
        {
            fields &= ~ImportUpdateFields.Group;
        }

        return fields;
    }

    private string BuildGroupLabel(ImportPlanRow row)
    {
        return row.State == ImportPlanState.Existing
            ? Strings.Format(
                "ImportGroupSummaryExisting",
                HostImportText.Group(row.ExistingGroupPath),
                HostImportText.Group(EffectiveTargetGroupPath))
            : Strings.Format(
                "ImportGroupSummaryNew",
                HostImportText.Group(EffectiveTargetGroupPath));
    }

    private static string BuildReason(
        ImportPlanRow row,
        IReadOnlyList<ImportDiagnostic> diagnostics)
    {
        if (row.State is ImportPlanState.Conflict or ImportPlanState.Blocked)
        {
            var specific = diagnostics
                .Select(diagnostic => HostImportText.Diagnostic(diagnostic.Code))
                .FirstOrDefault(label =>
                    !string.Equals(
                        label,
                        Strings.Get("ImportReasonNeedsReview"),
                        StringComparison.Ordinal));
            if (specific is not null)
            {
                return specific;
            }
        }

        return HostImportText.Reason(row.State, row.ReasonCode);
    }
}
