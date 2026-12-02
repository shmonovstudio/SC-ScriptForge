using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SC.ScriptForge.Services;

public sealed record PowerShellDependencies(string[] Errors, string[] Notes);

/// <summary>
/// Static preflight for AI-written code without executing it: literal module and command names, COM ProgIDs,
/// local CIM classes and the properties read from their results, broken comment help and [switch] defaults.
/// </summary>
public sealed class PowerShellDependencyService
{
    private const string Loader = "$ErrorActionPreference = 'Stop'; [Console]::InputEncoding = [Text.UTF8Encoding]::new($false); $payload = [Console]::In.ReadToEnd(); $split = $payload.IndexOf([char]0); . ([scriptblock]::Create($payload.Substring(0, $split))) -Source $payload.Substring($split + 1)";
    public async Task<PowerShellDependencies> InspectAsync(string source, CancellationToken cancellationToken = default)
    {
        var engine = PowerShellHost.InstalledEngines().FirstOrDefault() ?? throw new InvalidOperationException(L("PowerShell недоступен для проверки зависимостей.", "PowerShell is unavailable for dependency checks."));
        // The inspector is larger than the 32 767-character command line allows for -EncodedCommand,
        // so a short loader reads it from stdin, followed by a NUL separator and the submitted source.
        var info = PowerShellHost.StartInfo(engine, Loader);
        info.StandardInputEncoding = new UTF8Encoding(false);
        // Findings are fed back to the model and shown to the user, so they follow the interface language.
        info.Environment[LibraryLocalization.EnvironmentVariable] = LibraryLocalization.Language;
        using var process = Process.Start(info) ?? throw new IOException(L("Не удалось проверить зависимости PowerShell.", "Could not check PowerShell dependencies."));
        using var job = new ExecutionJob(process);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.WriteAsync((PowerShellHost.ReadRuntimeScript("InspectDependencies.ps1") + "\0" + source.Replace("\0", "")).AsMemory(), timeout.Token); process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var json = await output; _ = await errors;
            if (process.ExitCode != 0 || json.Length > 262144) throw new InvalidOperationException(L("Проверка зависимостей не завершилась. Код скрипта не выполнялся.", "The dependency check did not finish. The script code was not run."));
            return JsonSerializer.Deserialize<PowerShellDependencies>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException(L("Не удалось прочитать результат проверки зависимостей.", "Could not read the dependency check result."));
        }
        catch (OperationCanceledException)
        {
            job.Terminate();
            if (!cancellationToken.IsCancellationRequested) throw new TimeoutException(L("Проверка зависимостей превысила 20 секунд. Код скрипта не выполнялся.", "The dependency check exceeded 20 seconds. The script code was not run."));
            throw;
        }
    }
}
