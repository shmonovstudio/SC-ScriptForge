using System.Text.Json;
using ShmonovStudio.AI;

namespace SC.ScriptForge.Services;

/// <summary>
/// Stores the local AI configuration. <paramref name="sharedRoot"/> is a version-independent folder
/// (normally %LOCALAPPDATA%\Shmonov Studio\SC ScriptForge): the AI folder and a copy of the settings live there,
/// so a new or updated application copy finds already downloaded models instead of downloading them again.
/// </summary>
public sealed class AiSettingsStore(string dataRoot, string? sharedRoot = null)
{
    private const string SettingsFile = "ai-settings.json";
    private const string FolderFile = "ai-installation-folder.json";
    private readonly string _path = Path.Combine(dataRoot, SettingsFile);
    private readonly string _folderPath = Path.Combine(dataRoot, FolderFile);
    private readonly string? _sharedPath = sharedRoot is null ? null : Path.Combine(sharedRoot, SettingsFile);
    private readonly string? _sharedFolderPath = sharedRoot is null ? null : Path.Combine(sharedRoot, FolderFile);

    public static string DefaultSharedRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shmonov Studio", "SC ScriptForge");

    public string InstallationFolder
    {
        get
        {
            foreach (var (folderFile, settingsFile) in new[] { (_folderPath, _path), (_sharedFolderPath, _sharedPath) })
            {
                if (ReadJson<string>(folderFile) is { Length: > 0 } saved) try { return Path.GetFullPath(saved); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
                if (ReadJson<AiRuntimeOptions>(settingsFile) is { InstallationDirectory.Length: > 0 } options) return options.InstallationDirectory;
            }
            // Copies of earlier versions kept AI next to the executable or in a parent folder.
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; directory is not null && i < 6; i++, directory = directory.Parent)
                if (HasComponents(Path.Combine(directory.FullName, "AI"))) return Path.Combine(directory.FullName, "AI");
            if (sharedRoot is not null) return Path.Combine(sharedRoot, "AI");
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataRoot)) ?? AppContext.BaseDirectory, "AI");
        }
    }

    /// <summary>True when the folder already holds an engine or a catalog model, in the current or the legacy layout.</summary>
    public static bool HasComponents(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            if (AiCatalog.Models.Any(m => File.Exists(Path.Combine(folder, "Models", m.FileName)))) return true;
            if (File.Exists(Path.Combine(folder, "Runtime", "llama-server.exe"))) return true;
            var runtime = Path.Combine(folder, "Runtime");
            return Directory.Exists(runtime) && Directory.EnumerateDirectories(runtime).Any(d => File.Exists(Path.Combine(d, "llama-server.exe")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void RememberInstallationFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException(L("Выберите папку установки.", "Choose an installation folder."));
        var json = JsonSerializer.Serialize(Path.GetFullPath(folder));
        WriteAtomic(_folderPath, json);
        TryWriteShared(_sharedFolderPath, json);
    }

    public AiRuntimeOptions Load()
    {
        if (ReadJson<AiRuntimeOptions>(_path) is { } local)
        {
            // Settings written by earlier versions exist only in Data. Mirror them once so future copies find the model.
            if (_sharedPath is not null && !File.Exists(_sharedPath) && File.Exists(local.ModelPath)) TryWriteShared(_sharedPath, Serialize(local));
            return local;
        }
        if (ReadJson<AiRuntimeOptions>(_sharedPath) is { } shared && File.Exists(shared.ModelPath)) return shared;
        var folder = InstallationFolder;
        string FindModel()
        {
            var directory = new DirectoryInfo(folder);
            for (var i = 0; directory is not null && i < 4; i++, directory = directory.Parent)
                foreach (var relative in new[] { AiCatalog.Qwen4B, AiCatalog.Qwen2B, AiCatalog.Qwen9B }.SelectMany(m => new[] { Path.Combine("Models", m.FileName), Path.Combine("AI", "Models", m.FileName) }))
                    if (File.Exists(Path.Combine(directory.FullName, relative))) return Path.Combine(directory.FullName, relative);
            return "";
        }
        var cpu = Path.Combine(folder, "Runtime", AiCatalog.RuntimeVersion + "-cpu", "llama-server.exe");
        return new() { RuntimePath = File.Exists(cpu) ? cpu : Path.Combine(folder, "Runtime", "llama-server.exe"), ModelPath = FindModel() };
    }

    public void Save(AiRuntimeOptions options)
    {
        var json = Serialize(options);
        WriteAtomic(_path, json);
        TryWriteShared(_sharedPath, json);
    }

    private static string Serialize(AiRuntimeOptions options) => JsonSerializer.Serialize(options, new JsonSerializerOptions { WriteIndented = true });

    private static T? ReadJson<T>(string? path) where T : class
    {
        try { return path is not null && File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, content); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // The shared copy is a convenience for future installations; failing to write it never blocks the user.
    private static void TryWriteShared(string? path, string content)
    {
        if (path is null) return;
        try { WriteAtomic(path, content); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
