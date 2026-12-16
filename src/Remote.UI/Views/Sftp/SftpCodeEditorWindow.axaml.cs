using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Remote.UI.Styles;
using TKCode.Arc;

namespace Remote.UI.Views.Sftp;

public partial class SftpCodeEditorWindow : ArcWindow
{
    private readonly string _localPath;
    private readonly string _displayName;
    private readonly CancellationToken _token;
    private readonly CancellationTokenRegistration _disconnected;
    private string _savedText = string.Empty;
    private string _lineEnding = "\n";
    private Encoding _encoding = new UTF8Encoding(false, true);
    private bool _loaded;
    private bool _saving;
    private bool _promptOpen;
    private bool _allowClose;
    private bool _closed;

    internal SftpCodeEditorWindow(string localPath, string displayName, CancellationToken token)
    {
        _localPath = localPath;
        _displayName = displayName;
        _token = token;
        InitializeComponent();
        Palette.AttachWindow(this);
        Editor.LanguageId = LanguageFor(displayName);
        Editor.IsReadOnly = true;
        FileNameText.Text = displayName;
        Editor.TextChanged += (_, _) => RefreshTitle();
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _disconnected.Dispose();
        };
        Opened += (_, _) => Editor.Focus();
        _disconnected = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
            {
                Editor.IsReadOnly = true;
                SetStatus($"{Strings.Get("SftpEditorDisconnected")}\n{_localPath}");
            }
        }));
        RefreshTitle();
    }

    internal bool HasChanges => Normalize(Editor.Text ?? string.Empty) != _savedText;

    internal async Task LoadAsync()
    {
        var bytes = await File.ReadAllBytesAsync(_localPath, _token);
        string text;
        try
        {
            var decoded = SftpTextEncoding.Decode(bytes);
            text = decoded.Text;
            _encoding = decoded.Encoding;
        }
        catch (Exception error) when (
            error is DecoderFallbackException or InvalidDataException)
        {
            throw new IOException(Strings.Get("SftpEditorEncodingInvalid"), error);
        }
        var firstNewline = text.IndexOf('\n');
        _lineEnding = firstNewline > 0 && text[firstNewline - 1] == '\r' ? "\r\n" : "\n";
        _savedText = Normalize(text);
        Editor.Text = _savedText;
        _loaded = true;
        Editor.IsReadOnly = _token.IsCancellationRequested;
        RefreshTitle();
    }

    internal async Task<bool> SaveAsync()
    {
        if (!_loaded || _closed || _saving)
        {
            return false;
        }
        _saving = true;
        SaveButton.IsEnabled = false;
        var temporary = Path.Combine(Path.GetDirectoryName(_localPath)!, $".{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        try
        {
            var text = Normalize(Editor.Text ?? string.Empty);
            var output = _lineEnding == "\n" ? text : text.Replace("\n", _lineEnding, StringComparison.Ordinal);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                temporaryCreated = true;
                await using var writer = new StreamWriter(stream, _encoding, leaveOpen: true);
                await writer.WriteAsync(output);
                await writer.FlushAsync();
                await stream.FlushAsync();
            }
            File.Move(temporary, _localPath, overwrite: true);
            temporaryCreated = false;
            _savedText = text;
            RefreshTitle();
            SetStatus(_token.IsCancellationRequested ? $"{Strings.Get("SftpEditorDisconnected")}\n{_localPath}"
                : Strings.Get("SftpEditorSaved"));
            return true;
        }
        catch (Exception error)
        {
            SetStatus($"{Strings.Get("SftpEditorSaveFailed")}\n{error.Message}");
            return false;
        }
        finally
        {
            if (temporaryCreated)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception error)
                {
                    SetStatus($"{Strings.Get("SftpEditorSaveFailed")}\n{error.Message}\n{temporary}");
                }
            }
            _saving = false;
            SaveButton.IsEnabled = true;
        }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs args) => await SaveAsync();

    private async void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (args.Key == Key.S && args.KeyModifiers == modifier)
        {
            args.Handled = true;
            await SaveAsync();
        }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_allowClose || !_saving && !HasChanges)
        {
            return;
        }
        args.Cancel = true;
        if (_promptOpen || _saving)
        {
            return;
        }
        _promptOpen = true;
        try
        {
            var result = await Dialog.ShowAsync(this, Strings.Get("SftpEditorUnsavedTitle"), _displayName, null,
                new DialogAction(Strings.Get("Cancel"), null, ButtonVariant.Secondary),
                new DialogAction(Strings.Get("SftpEditorDiscard"), false, ButtonVariant.Ghost),
                new DialogAction(Strings.Get("Save"), true, ButtonVariant.Primary));
            if (result is false || result is true && await SaveAsync() && !HasChanges)
            {
                _allowClose = true;
                Close();
            }
        }
        catch (Exception error)
        {
            SetStatus(error.Message);
        }
        finally
        {
            _promptOpen = false;
        }
    }

    private void RefreshTitle()
    {
        Title = $"{_displayName}{(HasChanges ? " *" : string.Empty)}";
        EditorTitleBar.Title = Title;
    }

    private void SetStatus(string text)
    {
        EditorStatus.Text = text;
        EditorStatus.IsVisible = true;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static string LanguageFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".cs" => "csharp",
        ".json" => "json",
        ".js" or ".mjs" or ".cjs" => "javascript",
        ".ts" => "typescript",
        ".tsx" => "typescriptreact",
        ".jsx" => "javascriptreact",
        ".py" => "python",
        ".sh" or ".bash" => "shell",
        ".ps1" => "powershell",
        ".xml" or ".axaml" or ".csproj" or ".props" => "xml",
        ".yaml" or ".yml" => "yaml",
        ".html" or ".htm" => "html",
        ".css" => "css",
        ".sql" => "sql",
        ".md" => "markdown",
        ".toml" => "ini",
        ".ini" or ".conf" or ".cfg" => "ini",
        ".go" => "go",
        ".rs" => "rust",
        ".java" => "java",
        ".c" or ".h" => "c",
        ".cpp" or ".hpp" => "cpp",
        _ when name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) => "dockerfile",
        _ => "plaintext",
    };
}
