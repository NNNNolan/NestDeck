using System.Text.Json;

namespace Remote.UI.Platform;

public interface ICloseBehaviorStore
{
    bool? Load();

    void Save(bool hideToTray);
}

public sealed class CloseBehaviorStore : ICloseBehaviorStore
{
    public CloseBehaviorStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(
                "A close behavior path is required.",
                nameof(filePath));
        }

        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    public bool? Load()
    {
        string json;
        try
        {
            json = File.ReadAllText(FilePath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        return JsonSerializer.Deserialize(json, PlatformJsonContext.Default.NullableBoolean)
            ?? throw new InvalidDataException(
                "The close behavior must be true or false.");
    }

    public void Save(bool hideToTray)
    {
        var directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException(
                "The close behavior path has no directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(hideToTray, PlatformJsonContext.Default.Boolean));
            File.Move(
                temporaryPath,
                FilePath,
                overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
