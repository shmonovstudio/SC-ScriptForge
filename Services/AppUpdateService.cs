using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using ShmonovStudio.AI;

namespace SC.ScriptForge.Services;

public sealed record AppRelease(Version Version, string Tag, string AssetName, string DownloadUrl, long Size, string Sha256, string? ChecksumUrl, string Notes);

/// <summary>
/// Updates a published (single-file) copy from GitHub Releases. Only the application files are downloaded:
/// the release ZIP never contains Data or AI, and applying an update never touches those folders,
/// so the library and already downloaded models stay in place.
/// </summary>
public sealed class AppUpdateService(HttpClient http, Version currentVersion, string? latestReleaseUrl = null)
{
    public const string Repository = "shmonovstudio/SC-ScriptForge";
    public const string ExecutableName = "SC.ScriptForge.exe";
    public const string ApplyArgument = "--apply-update";
    /// <summary>Top-level folders of an installation that belong to the user and are never replaced.</summary>
    public static readonly IReadOnlyList<string> PreservedFolders = ["Data", "AI"];
    private readonly string _latestUrl = latestReleaseUrl ?? $"https://api.github.com/repos/{Repository}/releases/latest";

    public Version CurrentVersion { get; } = Normalize(currentVersion);
    public static string RuntimeId => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
    public static string AssetNameFor(Version version) => $"SC.ScriptForge-{Normalize(version).ToString(3)}-{RuntimeId}.zip";
    public static string StagingRoot => Path.Combine(Path.GetTempPath(), "SC ScriptForge Update");

    public static Version InstalledVersion
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
            var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return TryParseVersion(text, out var version) ? version : Normalize(assembly.GetName().Version ?? new Version(0, 0, 0));
        }
    }

    /// <summary>A published single-file build: development builds run from bin with loose assemblies and are updated with git.</summary>
    public static bool CanSelfUpdate =>
        string.IsNullOrEmpty(typeof(AppUpdateService).Assembly.Location)
        && Environment.ProcessPath is { } path && Path.GetFileName(path).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var core = text.Trim().TrimStart('v', 'V').Split('+', '-', ' ')[0];
        if (!Version.TryParse(core, out var parsed)) return false;
        version = Normalize(parsed); return true;
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <summary>Returns the latest release when it is newer than the running copy, otherwise null.</summary>
    public async Task<AppRelease?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _latestUrl);
        request.Headers.UserAgent.Add(new("SC-ScriptForge-Updater", CurrentVersion.ToString(3)));
        request.Headers.Accept.Add(new("application/vnd.github+json"));
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException(L("На GitHub нет опубликованных выпусков, или репозиторий закрыт.", "There are no published releases on GitHub, or the repository is private."));
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        return ParseRelease(document.RootElement, CurrentVersion);
    }

    public static AppRelease? ParseRelease(JsonElement release, Version current)
    {
        var tag = release.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (!TryParseVersion(tag, out var version)) throw new InvalidDataException(L("Не удалось определить версию выпуска.", "Could not read the release version."));
        if (version <= Normalize(current)) return null;
        var expected = AssetNameFor(version);
        JsonElement? asset = null, checksum = null;
        if (release.TryGetProperty("assets", out var assets))
            foreach (var item in assets.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.Equals(name, expected, StringComparison.OrdinalIgnoreCase)) asset = item;
                else if (string.Equals(name, expected + ".sha256", StringComparison.OrdinalIgnoreCase)) checksum = item;
            }
        if (asset is not { } found) throw new InvalidDataException(L($"В выпуске {tag} нет файла {expected}.", $"Release {tag} has no {expected} file."));
        var url = found.GetProperty("browser_download_url").GetString() ?? "";
        var size = found.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
        var digest = found.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        var sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : "";
        var checksumUrl = checksum is { } c ? c.GetProperty("browser_download_url").GetString() : null;
        if (sha256.Length == 0 && checksumUrl is null) throw new InvalidDataException(L("Выпуск не содержит контрольной суммы SHA256; обновление не будет установлено.", "The release has no SHA256 checksum; the update will not be installed."));
        var notes = release.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
        return new(version, tag!, expected, url, size, sha256, checksumUrl, notes);
    }

    /// <summary>Downloads and verifies the release, then unpacks it into a staging folder. Returns that folder.</summary>
    public async Task<string> PrepareAsync(AppRelease release, IProgress<AiInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(StagingRoot, release.Version.ToString(3)); Directory.CreateDirectory(root);
        var sha256 = release.Sha256;
        if (sha256.Length == 0 && release.ChecksumUrl is { } checksumUrl)
        {
            var text = await http.GetStringAsync(checksumUrl, cancellationToken);
            sha256 = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        }
        var zip = Path.Combine(root, release.AssetName);
        // A package left by an earlier attempt is reused only if it is the published one; DownloadAsync never
        // overwrites an existing file and would otherwise ask to choose another folder, which the user cannot do here.
        if (File.Exists(zip) && !await HasHashAsync(zip, sha256, cancellationToken)) File.Delete(zip);
        await AiInstaller.DownloadAsync(release.DownloadUrl, zip, release.Size, sha256, release.AssetName, progress, cancellationToken);
        var app = Path.Combine(root, "app");
        await Task.Run(() => Extract(zip, app), cancellationToken);
        return app;
    }

    private static async Task<bool> HasHashAsync(string file, string sha256, CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(file);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input, cancellationToken)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static void Extract(string zip, string destination)
    {
        if (Directory.Exists(destination)) Directory.Delete(destination, true);
        Directory.CreateDirectory(destination);
        var full = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zip);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L("Архив обновления содержит недопустимый путь.", "The update archive contains an invalid path."));
            if (IsPreserved(Path.GetRelativePath(destination, target))) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
        if (!File.Exists(Path.Combine(destination, ExecutableName))) throw new InvalidDataException(L($"В архиве обновления нет {ExecutableName}.", $"The update archive does not contain {ExecutableName}."));
    }

    private static bool IsPreserved(string relative)
    {
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return PreservedFolders.Any(f => f.Equals(first, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Starts a temporary copy of the running executable that waits for this process to exit, copies the staged files
    /// over the installation and starts the new version. Asks for elevation only when the installation folder is read-only.
    /// </summary>
    public static void LaunchApplier(string stagedApp, string installation)
    {
        var current = Environment.ProcessPath ?? throw new InvalidOperationException(L("Не удалось определить путь приложения.", "Could not determine the application path."));
        var updaterFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stagedApp))!, "updater");
        try { if (Directory.Exists(updaterFolder)) Directory.Delete(updaterFolder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Directory.CreateDirectory(updaterFolder);
        var updater = Path.Combine(updaterFolder, "SC.ScriptForge.Updater.exe");
        File.Copy(current, updater, true);
        var elevate = !CanWrite(installation);
        var info = new ProcessStartInfo(updater)
        {
            Arguments = string.Join(' ', new[] { ApplyArgument, Environment.ProcessId.ToString(), stagedApp, installation }.Select(QuoteArgument)),
            UseShellExecute = elevate, Verb = elevate ? "runas" : "", WorkingDirectory = updaterFolder, CreateNoWindow = true
        };
        try { Process.Start(info); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new OperationCanceledException(L("Обновление отменено: не получены права администратора.", "Update cancelled: administrator rights were not granted.")); }
    }

    /// <summary>
    /// Quotes one command-line argument for CommandLineToArgvW. Backslashes before the closing quote are doubled,
    /// so a folder such as AppContext.BaseDirectory or a drive root "D:\" keeps its meaning (trimming them turned "D:\" into the relative "D:").
    /// </summary>
    public static string QuoteArgument(string value)
    {
        var trailing = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value.Replace("\"", "\\\"") + new string('\\', trailing) + "\"";
    }

    private static bool CanWrite(string folder)
    {
        try { var probe = Path.Combine(folder, $".update-{Guid.NewGuid():N}"); File.WriteAllText(probe, ""); File.Delete(probe); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Entry point of the temporary updater process: <c>--apply-update &lt;pid&gt; &lt;staged&gt; &lt;installation&gt;</c>.</summary>
    public static int RunApplier(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[1], out var pid)) return 64;
        var staged = args[2]; var installation = args[3];
        var log = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(staged))!, "update.log");
        try
        {
            try { using var process = Process.GetProcessById(pid); process.WaitForExit(); } catch (ArgumentException) { }
            Apply(staged, installation);
            File.AppendAllText(log, $"{DateTime.Now:O} updated {installation}{Environment.NewLine}");
            try { Directory.Delete(staged, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // The applied package (tens of megabytes) is not needed any more; keep only the log.
            foreach (var package in Directory.EnumerateFiles(Path.GetDirectoryName(log)!, "*.zip*"))
                try { File.Delete(package); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e)
        {
            try { File.AppendAllText(log, $"{DateTime.Now:O} failed: {e}{Environment.NewLine}"); } catch (Exception) { }
        }
        // Start whatever version is installed now: the new one, or the restored previous one after a failure.
        var executable = Path.Combine(installation, ExecutableName);
        if (File.Exists(executable))
        {
            // An elevated updater starts the app through Explorer so it runs with the user's normal rights.
            if (Environment.IsPrivilegedProcess) Process.Start(new ProcessStartInfo("explorer.exe", QuoteArgument(executable)) { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = installation });
        }
        return 0;
    }

    /// <summary>Copies staged files over the installation, skipping Data and AI. On failure restores every replaced file.</summary>
    public static void Apply(string staged, string installation, int attempts = 60)
    {
        staged = Path.GetFullPath(staged); installation = Path.GetFullPath(installation);
        var backup = Path.Combine(Path.GetDirectoryName(staged)!, "backup");
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        var replaced = new List<(string Target, string Saved)>(); var created = new List<string>();
        try
        {
            foreach (var source in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(staged, source);
                if (IsPreserved(relative)) continue;
                var target = Path.Combine(installation, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    var saved = Path.Combine(backup, relative); Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Copy(target, saved, true); replaced.Add((target, saved));
                }
                else created.Add(target);
                Retry(() => File.Copy(source, target, true), attempts);
            }
        }
        catch
        {
            foreach (var (target, saved) in replaced) try { Retry(() => File.Copy(saved, target, true), attempts); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            foreach (var file in created) try { if (File.Exists(file)) File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        try { Directory.Delete(backup, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
    }

    // The old executable can stay locked for a moment after its process exits (antivirus scans, handle release).
    private static void Retry(Action action, int attempts)
    {
        for (var i = 1; ; i++)
        {
            try { action(); return; }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && i < attempts) { Thread.Sleep(500); }
        }
    }
}
