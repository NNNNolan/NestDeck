using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Remote.UI.ViewModels.Sessions;

/// <summary>
/// One remote directory in the SSH file dock. Children are loaded only when the
/// node is expanded and never include symbolic links.
/// </summary>
public sealed partial class SshDirectoryNodeViewModel : LocalizedObservableObject
{
    public SshDirectoryNodeViewModel(string name, string path, bool isRoot = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Name = name;
        Path = path;
        IsRoot = isRoot;
    }

    public string Name { get; }

    public string Path { get; }

    public bool IsRoot { get; }

    public ObservableCollection<SshDirectoryNodeViewModel> Children { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private string? _loadError;

    public bool HasLoadError => !string.IsNullOrWhiteSpace(LoadError);

    internal Task? LoadTask { get; set; }

    public void ReplaceChildren(IEnumerable<SshDirectoryNodeViewModel> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        Children.Clear();
        foreach (var child in children)
        {
            Children.Add(child);
        }

        LoadError = null;
        IsLoaded = true;
    }

    public void Fail(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        LoadError = message;
        IsLoaded = false;
    }

    public void Reset()
    {
        Children.Clear();
        LoadError = null;
        IsLoaded = false;
        IsLoading = false;
    }
}
