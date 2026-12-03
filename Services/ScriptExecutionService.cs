using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using SC.ScriptForge.Models;
using SC.ScriptForge.Core;

namespace SC.ScriptForge.Services;

/// <summary>Explicit local execution. Values travel through a JSON file and a fixed splatting wrapper.</summary>
public sealed class ScriptExecutionService(string dataRoot)
{
    private static readonly TimeSpan OutputDrainGrace = TimeSpan.FromSeconds(5);

    public async Task<ScriptRunResult> RunAsync(ScriptExecutionRequest request, IProgress<ScriptOutput>? output = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > TimeSpan.FromHours(24)) throw new ArgumentOutOfRangeException(nameof(request.Timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Timeout);
        if (request.BypassOnce && (await new ExecutionPolicyService().ReadAsync(request.Engine, cancellationToken).ConfigureAwait(false)).IsManaged)
            throw new InvalidOperationException(L("Политика PowerShell управляется организацией. Bypass для процесса не отменяет это ограничение.", "The PowerShell policy is managed by your organization. A process-level Bypass does not lift this restriction."));
        var actualFingerprint = await Task.Run(() => ScriptParameterService.Fingerprint(request.ScriptPath), cancellationToken).ConfigureAwait(false);
        if (actualFingerprint != request.Fingerprint) throw new ScriptSourceChangedException(L("Скрипт изменился. Обновите параметры перед запуском.", "The script has changed. Refresh the parameters before running."));
        var runDirectory = Path.Combine(dataRoot, "Runs", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDirectory);
        var payloadPath = Path.Combine(runDirectory, "parameters.json");
        var logPath = Path.Combine(runDirectory, "output.log");
        var policyStatusPath = Path.Combine(runDirectory, "policy-blocked.flag");
        var stopwatch = Stopwatch.StartNew();
        Process? process = null;
        ExecutionJob? job = null;
        var cancelled = false;
        var timedOut = false;
        try
        {
            foreach (var directory in request.OutputDirectories.Distinct(StringComparer.OrdinalIgnoreCase)) Directory.CreateDirectory(directory);
            // Restrict the transient payload before writing any values, including secret strings.
            using (File.Create(payloadPath)) { }
            var security = new FileSecurity(); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(payloadPath).SetAccessControl(security);
            await File.WriteAllTextAsync(payloadPath, JsonSerializer.Serialize(new { request.ScriptPath, request.Parameters }), new UTF8Encoding(false), deadline.Token).ConfigureAwait(false);
            var info = PowerShellHost.StartInfo(request.Engine, PowerShellHost.ReadRuntimeScript("InvokeScript.ps1"), request.BypassOnce);
            info.WorkingDirectory = Path.GetDirectoryName(request.ScriptPath)!;
            info.Environment["SC_RUN_PAYLOAD"] = payloadPath;
            info.Environment["SC_POLICY_BLOCKED"] = policyStatusPath;
            info.Environment["SC_SCRIPTFORGE_LANGUAGE"] = LibraryLocalization.Normalize(request.Language);
            var eventPrefix = "SCFORGE:" + Guid.NewGuid().ToString("N") + ":";
            info.Environment["SC_EVENT_PREFIX"] = eventPrefix;
            process = Process.Start(info) ?? throw new IOException(L("Не удалось запустить PowerShell.", "Could not start PowerShell."));
            job = new ExecutionJob(process);
            process.StandardInput.Close();
            await using var log = new StreamWriter(logPath, false, new UTF8Encoding(false));
            using var outputGate = new SemaphoreSlim(1);
            var loggedCharacters = 0;
            const int maximumLogCharacters = 5_000_000;
            var truncated = false;
            async Task ReadAsync(StreamReader reader, bool isError)
            {
                await foreach (var line in ReadBoundedLinesAsync(reader, deadline.Token))
                {
                    await outputGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (loggedCharacters < maximumLogCharacters)
                        {
                            var item = DecodeOutput(line, isError, eventPrefix);
                            var prefix = isError ? L("[ошибка] ", "[error] ") : item.Kind == ScriptOutputKind.Warning ? L("[предупреждение] ", "[warning] ") : "";
                            var bounded = item.Text.Length > 16_000 ? item.Text[..16_000] + " …" : item.Text;
                            await log.WriteLineAsync(prefix + bounded).ConfigureAwait(false);
                            loggedCharacters += bounded.Length + prefix.Length;
                            output?.Report(item with { Text = bounded });
                        }
                        else if (!truncated)
                        {
                            truncated = true;
                            var message = L("Журнал достиг ограничения объёма; дальнейший вывод пропускается. Скрипт продолжает работу.", "The log reached its size limit; further output is skipped. The script keeps running.");
                            await log.WriteLineAsync(message).ConfigureAwait(false); output?.Report(new ScriptOutput(message) { Kind = ScriptOutputKind.Warning });
                        }
                    }
                    finally { outputGate.Release(); }
                }
            }
            var stdout = ReadAsync(process.StandardOutput, false);
            var stderr = ReadAsync(process.StandardError, true);
            var readers = Task.WhenAll(stdout, stderr);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                // A descendant that inherited the output pipes keeps them open after the script has finished.
                // Descendants never outlive a run (the job kills them on close), so end them now instead of
                // waiting for the deadline and reporting a finished script as timed out.
                if (await Task.WhenAny(readers, Task.Delay(OutputDrainGrace, deadline.Token)).ConfigureAwait(false) != readers) job.Terminate();
                await readers.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = cancellationToken.IsCancellationRequested;
                timedOut = !cancelled;
                job.Terminate();
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                // The readers still hold the log and the gate: let them stop before both are disposed.
                try { await readers.WaitAsync(OutputDrainGrace).ConfigureAwait(false); }
                catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException) { }
            }
            await log.FlushAsync().ConfigureAwait(false);
            stopwatch.Stop();
            return new ScriptRunResult(process.ExitCode, cancelled, stopwatch.Elapsed, logPath)
            {
                ExecutionPolicyBlocked = File.Exists(policyStatusPath), TimedOut = timedOut,
                Error = timedOut ? OperationError.From(new TimeoutException()) : cancelled ? OperationError.From(new OperationCanceledException())
                    : process.ExitCode != 0 ? new(ErrorKind.PowerShellRuntime, L("PowerShell завершил сценарий с ошибкой.", "PowerShell finished the script with an error."), L("Проверьте входные данные и диагностику запуска.", "Check the input data and the run diagnostics.")) : null
            };
        }
        finally
        {
            job?.Dispose();
            if (process is not null) { try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync().ConfigureAwait(false); } } catch (InvalidOperationException) { } }
            process?.Dispose();
            // Parameter values, including transient secret values, are not retained in run history.
            if (File.Exists(payloadPath)) File.Delete(payloadPath);
            if (File.Exists(policyStatusPath)) File.Delete(policyStatusPath);
        }
    }

    // Keep draining even a newline-free hostile stream while bounding each allocation.
    private static async IAsyncEnumerable<string> ReadBoundedLinesAsync(StreamReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[4096]; var line = new StringBuilder(); var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is var count && count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                var ch = buffer[i];
                if (ch == '\n') { yield return line.ToString().TrimEnd('\r') + (truncated ? L(" … [строка сокращена]", " … [line truncated]") : ""); line.Clear(); truncated = false; }
                else if (line.Length < 512_000) line.Append(ch);
                else truncated = true;
            }
        }
        if (line.Length > 0 || truncated) yield return line.ToString() + (truncated ? L(" … [строка сокращена]", " … [line truncated]") : "");
    }

    private static ScriptOutput DecodeOutput(string line, bool isError, string prefix)
    {
        if (!isError && line.StartsWith(prefix, StringComparison.Ordinal) && line.Length <= 512_000)
        {
            try
            {
                using var json = JsonDocument.Parse(line[prefix.Length..]);
                var root = json.RootElement;
                var kind = root.GetProperty("kind").GetString() switch
                {
                    "data" => ScriptOutputKind.Data, "warning" => ScriptOutputKind.Warning,
                    "information" => ScriptOutputKind.Information, "diagnostic" => ScriptOutputKind.Diagnostic,
                    _ => ScriptOutputKind.Message
                };
                var fields = root.GetProperty("fields").EnumerateArray().Take(24)
                    .Select(f => new ScriptResultField(f.GetProperty("name").GetString() ?? "", f.GetProperty("value").GetString() ?? "")).ToArray();
                return new(root.GetProperty("text").GetString() ?? "") { Kind = kind, Fields = fields, FilePath = root.GetProperty("filePath").GetString(), PreviewLimited = root.TryGetProperty("limited", out var limited) && limited.ValueKind == JsonValueKind.True };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        return new(line.Length > 16_000 ? line[..16_000] + " …" : line, isError) { PreviewLimited = line.Length > 16_000 };
    }
}

public sealed class ScriptSourceChangedException(string message) : InvalidOperationException(message);
