using System.Text.Json;

namespace NestDeck.Mobile.Services;

public sealed class MobilePreferences
{
    public string Theme { get; set; } = "System";

    public double TerminalFontSize { get; set; } = 12.5;

    public double TerminalLineHeight { get; set; } = 1.55;

    public bool ShowKeyboardToolbar { get; set; } = true;

    public bool KeepAwake { get; set; } = true;

    public bool Haptics { get; set; } = true;

    public bool BackgroundKeepAlive { get; set; } = true;

    public bool BiometricLock { get; set; }
}

public sealed class MobilePreferencesService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public MobilePreferencesService()
    {
        var directory = Platform.MobileHost.Platform.AppDataDirectory;
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "mobile-preferences.json");
        Current = Load();
    }

    public MobilePreferences Current { get; private set; }

    public event EventHandler? Changed;

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            await using (var stream = new FileStream(
                temporary,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                8192,
                FileOptions.Asynchronous))
            {
                await JsonSerializer
                    .SerializeAsync(stream, Current, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            _saveGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private MobilePreferences Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new MobilePreferences();
            }

            return JsonSerializer.Deserialize<MobilePreferences>(
                       File.ReadAllText(_path),
                       JsonOptions)
                   ?? new MobilePreferences();
        }
        catch (JsonException)
        {
            return new MobilePreferences();
        }
    }
}
