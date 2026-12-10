using Remote.Core.Files;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sftp;

internal sealed class PermissionEditorViewModel : LocalizedObservableObject
{
    private readonly bool _canEdit;
    private UnixFileMode _initialMode;
    private UnixFileMode _mode;
    private string _octalText;
    private bool _isSaving;
    private bool _editingLocked;
    private string? _error;

    internal PermissionEditorViewModel(
        UnixFileMode mode,
        bool canEdit)
    {
        PosixPermissionRules.Validate(mode);
        _canEdit = canEdit;
        _initialMode = mode;
        _mode = mode;
        _octalText = Format(mode);
    }

    internal UnixFileMode Mode => _mode;

    internal bool CanEdit => _canEdit;

    public bool IsInputEnabled =>
        _canEdit &&
        !_isSaving &&
        !_editingLocked;

    public bool IsOctalReadOnly => !IsInputEnabled;

    public bool OwnerRead
    {
        get => Has(UnixFileMode.UserRead);
        set => SetFlag(UnixFileMode.UserRead, value);
    }

    public bool OwnerWrite
    {
        get => Has(UnixFileMode.UserWrite);
        set => SetFlag(UnixFileMode.UserWrite, value);
    }

    public bool OwnerExecute
    {
        get => Has(UnixFileMode.UserExecute);
        set => SetFlag(UnixFileMode.UserExecute, value);
    }

    public bool OwnerSetUid
    {
        get => Has(UnixFileMode.SetUser);
        set => SetFlag(UnixFileMode.SetUser, value);
    }

    public bool GroupRead
    {
        get => Has(UnixFileMode.GroupRead);
        set => SetFlag(UnixFileMode.GroupRead, value);
    }

    public bool GroupWrite
    {
        get => Has(UnixFileMode.GroupWrite);
        set => SetFlag(UnixFileMode.GroupWrite, value);
    }

    public bool GroupExecute
    {
        get => Has(UnixFileMode.GroupExecute);
        set => SetFlag(UnixFileMode.GroupExecute, value);
    }

    public bool GroupSetGid
    {
        get => Has(UnixFileMode.SetGroup);
        set => SetFlag(UnixFileMode.SetGroup, value);
    }

    public bool OtherRead
    {
        get => Has(UnixFileMode.OtherRead);
        set => SetFlag(UnixFileMode.OtherRead, value);
    }

    public bool OtherWrite
    {
        get => Has(UnixFileMode.OtherWrite);
        set => SetFlag(UnixFileMode.OtherWrite, value);
    }

    public bool OtherExecute
    {
        get => Has(UnixFileMode.OtherExecute);
        set => SetFlag(UnixFileMode.OtherExecute, value);
    }

    public bool OtherStickyBit
    {
        get => Has(UnixFileMode.StickyBit);
        set => SetFlag(UnixFileMode.StickyBit, value);
    }

    public string OctalText
    {
        get => _octalText;
        set
        {
            if (!IsInputEnabled)
            {
                return;
            }

            value ??= string.Empty;
            if (!SetProperty(ref _octalText, value))
            {
                return;
            }

            _error = null;
            if (TryParse(value, out var parsed))
            {
                _mode = parsed;
            }

            OnPropertyChanged(string.Empty);
        }
    }

    public bool IsOctalValid => TryParse(_octalText, out _);

    public bool HasChanges =>
        _mode != _initialMode ||
        !string.Equals(
            _octalText,
            Format(_mode),
            StringComparison.Ordinal);

    public bool IsSaving => _isSaving;

    public bool CanApply =>
        IsInputEnabled &&
        IsOctalValid &&
        _mode != _initialMode;

    public string? ErrorMessage =>
        _error ??
        (_canEdit && !IsOctalValid
            ? Strings.Get("SftpFilePermissionInvalid")
            : null);

    public bool HasError => ErrorMessage is not null;

    internal void SetSaving(bool value)
    {
        if (!SetProperty(ref _isSaving, value, nameof(IsSaving)))
        {
            return;
        }

        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(IsOctalReadOnly));
        OnPropertyChanged(nameof(CanApply));
    }

    internal void SetError(string? error)
    {
        if (string.Equals(_error, error, StringComparison.Ordinal))
        {
            return;
        }

        _error = error;
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    internal void LockEditing()
    {
        if (_editingLocked)
        {
            return;
        }

        _editingLocked = true;
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(IsOctalReadOnly));
        OnPropertyChanged(nameof(CanApply));
    }

    internal void MarkSaved(UnixFileMode mode)
    {
        PosixPermissionRules.Validate(mode);
        _initialMode = mode;
        _mode = mode;
        _octalText = Format(mode);
        _error = null;
        OnPropertyChanged(string.Empty);
    }

    private bool Has(UnixFileMode flag) => _mode.HasFlag(flag);

    private void SetFlag(UnixFileMode flag, bool value)
    {
        if (!IsInputEnabled)
        {
            return;
        }

        var mode = value ? _mode | flag : _mode & ~flag;
        if (mode == _mode)
        {
            return;
        }

        _mode = (UnixFileMode)((int)mode & PosixPermissionRules.ValidMask);
        _octalText = Format(_mode);
        _error = null;
        OnPropertyChanged(string.Empty);
    }

    private static bool TryParse(
        string? text,
        out UnixFileMode mode)
    {
        mode = 0;
        if (text is not { Length: 4 })
        {
            return false;
        }

        var value = 0;
        foreach (var character in text)
        {
            if (character is < '0' or > '7')
            {
                return false;
            }

            value = value * 8 + character - '0';
        }

        mode = (UnixFileMode)value;
        return true;
    }

    private static string Format(UnixFileMode mode) =>
        PosixPermissionRules
            .ToOctalDigits(mode)
            .ToString("0000", Strings.Culture);
}
