using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SC.ScriptForge.Models;

namespace SC.ScriptForge.Services;

public sealed class ScriptParameterService
{
    public static string Fingerprint(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public async Task<ScriptDefinition> InspectAsync(string path, PowerShellEngine engine, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException(L("Файл скрипта не найден.", "Script file not found."), path);
        if (new FileInfo(path).Length > 10_000_000) throw new InvalidOperationException(L("Форма запуска поддерживает скрипты размером до 10 МБ.", "The run form supports scripts up to 10 MB."));
        var fingerprint = await Task.Run(() => Fingerprint(path), cancellationToken);
        var info = PowerShellHost.StartInfo(engine, PowerShellHost.ReadRuntimeScript("InspectScript.ps1"));
        info.Environment["SC_INSPECT_PATH"] = path;
        info.Environment[LibraryLocalization.EnvironmentVariable] = LibraryLocalization.Language;
        using var process = Process.Start(info) ?? throw new IOException(L("Не удалось открыть PowerShell для чтения параметров.", "Could not open PowerShell to read parameters."));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (!cancellationToken.IsCancellationRequested) throw new TimeoutException(L("Чтение параметров заняло больше 15 секунд.", "Reading parameters took more than 15 seconds."));
            throw;
        }
        var json = await output;
        var message = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(message)
            ? L($"{engine.Name} не смог прочитать параметры скрипта (код завершения {process.ExitCode}).", $"{engine.Name} could not read the script parameters (exit code {process.ExitCode}).")
            : message.Trim());
        var definition = JsonSerializer.Deserialize<ScriptDefinition>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException(L("Не удалось прочитать параметры скрипта.", "Could not read the script parameters."));
        if (fingerprint != await Task.Run(() => Fingerprint(path), cancellationToken)) throw new IOException(L("Скрипт изменился во время чтения. Обновите параметры.", "The script changed while it was being read. Refresh the parameters."));
        definition.Fingerprint = fingerprint;
        return definition;
    }
}
