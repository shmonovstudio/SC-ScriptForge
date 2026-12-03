using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SC.ScriptForge.Services;
using ShmonovStudio.AI;

internal static partial class Checks
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Request = request; return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }); }
    }

    private static string ReleaseJson(string tag, string? digest, bool withAsset = true, bool withChecksum = false)
    {
        TryParseTag(tag, out var version);
        var name = AppUpdateService.AssetNameFor(version);
        var assets = new List<object>();
        if (withAsset) assets.Add(new Dictionary<string, object?> { ["name"] = name, ["size"] = 1234, ["browser_download_url"] = "https://example.invalid/" + name, ["digest"] = digest });
        if (withChecksum) assets.Add(new Dictionary<string, object?> { ["name"] = name + ".sha256", ["size"] = 64, ["browser_download_url"] = "https://example.invalid/" + name + ".sha256" });
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["tag_name"] = tag, ["body"] = "notes", ["assets"] = assets });
    }
    private static void TryParseTag(string tag, out Version version) { if (!AppUpdateService.TryParseVersion(tag, out version)) version = new(0, 0, 0); }

    private static async Task AppUpdateAsync()
    {
        Check(AppUpdateService.TryParseVersion("v1.7.2", out var a) && a == new Version(1, 7, 2)
            && AppUpdateService.TryParseVersion("1.8.0-beta+abc", out var b) && b == new Version(1, 8, 0)
            && AppUpdateService.TryParseVersion("2.0", out var c) && c == new Version(2, 0, 0)
            && !AppUpdateService.TryParseVersion("latest", out _), "release tags with v prefix, suffixes and two components are parsed");

        var hash = new string('a', 64);
        var current = new Version(1, 7, 1);
        var newer = AppUpdateService.ParseRelease(JsonDocument.Parse(ReleaseJson("v1.7.2", "sha256:" + hash)).RootElement, current);
        Check(newer is { Sha256: var s, Size: 1234 } && s == hash && newer.AssetName == AppUpdateService.AssetNameFor(new(1, 7, 2)), "a newer release selects the ZIP for this architecture with its GitHub SHA256 digest");
        Check(AppUpdateService.ParseRelease(JsonDocument.Parse(ReleaseJson("v1.7.1", "sha256:" + hash)).RootElement, current) is null
            && AppUpdateService.ParseRelease(JsonDocument.Parse(ReleaseJson("v1.6.0", "sha256:" + hash)).RootElement, current) is null, "the same or an older release is not offered");
        var fallback = AppUpdateService.ParseRelease(JsonDocument.Parse(ReleaseJson("v1.8.0", null, withChecksum: true)).RootElement, current);
        Check(fallback is { Sha256.Length: 0, ChecksumUrl: not null }, "without a digest the separate .sha256 file is used");
        bool Refused(string json) { try { AppUpdateService.ParseRelease(JsonDocument.Parse(json).RootElement, current); return false; } catch (InvalidDataException) { return true; } }
        Check(Refused(ReleaseJson("v1.8.0", null)) && Refused(ReleaseJson("v1.8.0", "sha256:" + hash, withAsset: false)), "a release without the application ZIP or any checksum is refused");

        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v9.0.0", "sha256:" + hash));
        var found = await new AppUpdateService(new HttpClient(handler), current, "https://example.invalid/latest").CheckAsync();
        Check(found?.Version == new Version(9, 0, 0) && handler.Request?.Headers.UserAgent.ToString().Contains("SC-ScriptForge-Updater") == true, "update check reads the latest GitHub release with an updater User-Agent");
        var missing = false; try { await new AppUpdateService(new HttpClient(new StubHandler(HttpStatusCode.NotFound, "{}")), current, "https://example.invalid/latest").CheckAsync(); } catch (InvalidOperationException) { missing = true; }
        Check(missing, "a repository without releases reports a clear message");

        // Real download, SHA256 check and unpacking; Data and AI in an archive are never unpacked.
        byte[] zipBytes;
        using (var memory = new MemoryStream())
        {
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
                foreach (var (name, text) in new[] { ("SC.ScriptForge.exe", "new exe"), ("Licenses/app.txt", "license"), ("Data/Scripts/evil.ps1", "x"), ("AI/Models/Qwen3.5-4B-Q4_K_M.gguf", "fake") })
                { await using var entry = archive.CreateEntry(name).Open(); await entry.WriteAsync(Encoding.UTF8.GetBytes(text)); }
            zipBytes = memory.ToArray();
        }
        var version = new Version(99, 0, Random.Shared.Next(1, 100_000));
        var release = new AppRelease(version, "v" + version, AppUpdateService.AssetNameFor(version), "", zipBytes.Length, Convert.ToHexString(SHA256.HashData(zipBytes)), null, "");
        // A different package left by an earlier attempt is replaced instead of blocking the update.
        var stale = Path.Combine(AppUpdateService.StagingRoot, version.ToString(3), release.AssetName);
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!); File.WriteAllText(stale, "stale package from an earlier attempt");
        string staged;
        await using (var server = new DownloadServer(zipBytes))
            staged = await new AppUpdateService(new HttpClient(), current).PrepareAsync(release with { DownloadUrl = server.Url });
        Check(File.ReadAllText(Path.Combine(staged, "SC.ScriptForge.exe")) == "new exe" && File.Exists(Path.Combine(staged, "Licenses", "app.txt"))
            && !Directory.Exists(Path.Combine(staged, "Data")) && !Directory.Exists(Path.Combine(staged, "AI")), "the verified release is unpacked without Data and AI folders");
        Check(File.Exists(stale) && SHA256.HashData(File.ReadAllBytes(stale)).SequenceEqual(SHA256.HashData(zipBytes)), "a stale package from an earlier attempt is replaced by the verified download");

        // The applier receives folders exactly as given, including a trailing backslash and a drive root.
        string[] Parsed(string commandLine)
        {
            var pointer = CommandLineToArgvW("x.exe " + commandLine, out var count);
            try { return Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size))!).ToArray(); }
            finally { LocalFree(pointer); }
        }
        string[] arguments = [@"D:\", @"C:\Program Files\SC ScriptForge\", @"C:\Temp\SC ScriptForge Update\1.8.0\app", "plain"];
        Check(Parsed(string.Join(' ', arguments.Select(AppUpdateService.QuoteArgument))).SequenceEqual(arguments), "updater arguments keep drive roots and trailing backslashes");

        // Applying keeps the user's library and models and leaves unrelated files alone.
        var installation = Fixture("update-install");
        File.WriteAllText(Path.Combine(installation, "SC.ScriptForge.exe"), "old exe");
        Directory.CreateDirectory(Path.Combine(installation, "Data", "Scripts")); File.WriteAllText(Path.Combine(installation, "Data", "Scripts", "mine.ps1"), "user script");
        Directory.CreateDirectory(Path.Combine(installation, "AI", "Models")); File.WriteAllText(Path.Combine(installation, "AI", "Models", "Qwen3.5-4B-Q4_K_M.gguf"), "model");
        File.WriteAllText(Path.Combine(installation, "notes.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(staged, "Data")); File.WriteAllText(Path.Combine(staged, "Data", "injected.txt"), "x");
        AppUpdateService.Apply(staged, installation);
        Check(File.ReadAllText(Path.Combine(installation, "SC.ScriptForge.exe")) == "new exe" && File.Exists(Path.Combine(installation, "Licenses", "app.txt"))
            && File.ReadAllText(Path.Combine(installation, "Data", "Scripts", "mine.ps1")) == "user script" && !File.Exists(Path.Combine(installation, "Data", "injected.txt"))
            && File.ReadAllText(Path.Combine(installation, "AI", "Models", "Qwen3.5-4B-Q4_K_M.gguf")) == "model" && File.ReadAllText(Path.Combine(installation, "notes.txt")) == "keep",
            "applying an update replaces app files and keeps Data, AI models and other files");

        // A locked file aborts the update and restores everything already replaced.
        var rollback = Fixture("update-rollback"); var source = Path.Combine(Fixture("update-rollback-source"), "app");
        Directory.CreateDirectory(Path.Combine(source, "Licenses")); Directory.CreateDirectory(Path.Combine(rollback, "Licenses"));
        File.WriteAllText(Path.Combine(source, "SC.ScriptForge.exe"), "new"); File.WriteAllText(Path.Combine(source, "added.txt"), "new");
        File.WriteAllText(Path.Combine(source, "Licenses", "z-locked.txt"), "new");
        File.WriteAllText(Path.Combine(rollback, "SC.ScriptForge.exe"), "old"); File.WriteAllText(Path.Combine(rollback, "Licenses", "z-locked.txt"), "old");
        var failed = false;
        using (new FileStream(Path.Combine(rollback, "Licenses", "z-locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            try { AppUpdateService.Apply(source, rollback, attempts: 1); } catch (IOException) { failed = true; }
        Check(failed && File.ReadAllText(Path.Combine(rollback, "SC.ScriptForge.exe")) == "old" && !File.Exists(Path.Combine(rollback, "added.txt")), "a failed update restores replaced files and removes added ones");
        try { Directory.Delete(Path.GetDirectoryName(staged)!, true); } catch (IOException) { }

        // AI settings are shared between application copies, so a new copy finds the downloaded model.
        var shared = Fixture("ai-shared"); var aiFolder = Path.Combine(Fixture("ai-folder"), "AI");
        var model = Path.Combine(aiFolder, "Models", AiCatalog.Qwen4B.FileName); Directory.CreateDirectory(Path.GetDirectoryName(model)!); File.WriteAllText(model, "gguf");
        var first = new AiSettingsStore(Fixture("ai-copy-1"), shared);
        first.RememberInstallationFolder(aiFolder); first.Save(new() { ModelPath = model, RuntimePath = Path.Combine(aiFolder, "Runtime", "b11669-cpu", "llama-server.exe"), InstallationDirectory = aiFolder });
        var second = new AiSettingsStore(Fixture("ai-copy-2"), shared);
        Check(second.Load().ModelPath == model && second.InstallationFolder == aiFolder, "a fresh application copy reuses the model folder saved by another copy");
        var legacyData = Fixture("ai-legacy"); var legacyShared = Fixture("ai-legacy-shared");
        new AiSettingsStore(legacyData).Save(new() { ModelPath = model });
        _ = new AiSettingsStore(legacyData, legacyShared).Load();
        Check(new AiSettingsStore(Fixture("ai-copy-3"), legacyShared).Load().ModelPath == model, "settings from earlier versions are mirrored to the shared folder on first start");
        var isolated = new AiSettingsStore(Fixture("ai-isolated"));
        Check(!File.Exists(Path.Combine(shared, "unexpected")) && isolated.Load().ModelPath != model, "stores without a shared folder stay isolated");
        var runtimeOnly = Fixture("ai-runtime-layout"); Directory.CreateDirectory(Path.Combine(runtimeOnly, "Runtime", "b11669-vulkan")); File.WriteAllText(Path.Combine(runtimeOnly, "Runtime", "b11669-vulkan", "llama-server.exe"), "");
        Check(AiSettingsStore.HasComponents(runtimeOnly) && AiSettingsStore.HasComponents(aiFolder) && !AiSettingsStore.HasComponents(Fixture("ai-empty")), "installed components are detected in the versioned Runtime layout and in Models");
    }
}
