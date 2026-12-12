using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Remote.UI.Models.Settings;

namespace Remote.UI.Platform;

public interface IAppearanceSettingsStore
{
    AppearancePreferences Load(AppearanceTheme fallbackTheme);

    Task SaveAsync(
        AppearancePreferences preferences,
        CancellationToken cancellationToken = default);
}

public sealed class AppearanceSettingsStore : IAppearanceSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<AppearanceTheme>(
                JsonNamingPolicy.CamelCase,
                allowIntegerValues: false)
        }
    };
    private static readonly PlatformJsonContext JsonContext = new(JsonOptions);

    public AppearanceSettingsStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(
                "An appearance settings path is required.",
                nameof(filePath));
        }

        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    public AppearancePreferences Load(AppearanceTheme fallbackTheme)
    {
        try
        {
            using var stream = new FileStream(
                FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            var preferences =
                JsonSerializer.Deserialize(
                    stream,
                    JsonContext.AppearancePreferences)
                ?? throw new InvalidDataException(
                    "The appearance settings file is empty.");
            return preferences.Validate();
        }
        catch (FileNotFoundException)
        {
            return AppearancePreferences.Default(fallbackTheme);
        }
        catch (DirectoryNotFoundException)
        {
            return AppearancePreferences.Default(fallbackTheme);
        }
    }

    public async Task SaveAsync(
        AppearancePreferences preferences,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        preferences = preferences.Validate();

        var directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException(
                "The appearance settings directory is unavailable.");
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        Exception? failure = null;
        try
        {
            var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            temporaryCreated = true;
            await using (stream)
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    preferences,
                    JsonContext.AppearancePreferences,
                    cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, FilePath, overwrite: true);
            temporaryCreated = false;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (temporaryCreated)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupFailure)
            {
                if (failure is null)
                {
                    throw;
                }

                throw new AggregateException(
                    "Appearance settings could not be saved or cleaned up.",
                    failure,
                    cleanupFailure);
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
