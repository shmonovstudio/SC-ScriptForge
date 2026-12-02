using System.Diagnostics;
using System.Text.Json;
using SC.ScriptForge.Models;

namespace SC.ScriptForge.Services;

public sealed class ExecutionPolicyService
{
    private readonly Func<PowerShellEngine, string, CancellationToken, Task<string>> _execute;
    public ExecutionPolicyService(Func<PowerShellEngine, string, CancellationToken, Task<string>>? execute = null) => _execute = execute ?? ExecuteAsync;
    private const string SnapshotCommand = "[pscustomobject]@{Effective=[string](Get-ExecutionPolicy);MachinePolicy=[string](Get-ExecutionPolicy -Scope MachinePolicy);UserPolicy=[string](Get-ExecutionPolicy -Scope UserPolicy);Process=[string](Get-ExecutionPolicy -Scope Process);CurrentUser=[string](Get-ExecutionPolicy -Scope CurrentUser);LocalMachine=[string](Get-ExecutionPolicy -Scope LocalMachine)} | ConvertTo-Json -Compress";
    private static string SetLocalScriptsCommand => L("if ((Get-ExecutionPolicy -Scope MachinePolicy) -ne 'Undefined' -or (Get-ExecutionPolicy -Scope UserPolicy) -ne 'Undefined') { throw 'Политика управляется организацией. Обратитесь к администратору.' }; Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force -ErrorAction Stop; ", "if ((Get-ExecutionPolicy -Scope MachinePolicy) -ne 'Undefined' -or (Get-ExecutionPolicy -Scope UserPolicy) -ne 'Undefined') { throw 'The policy is managed by your organization. Contact your administrator.' }; Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force -ErrorAction Stop; ") + SnapshotCommand;
    private static ExecutionPolicySnapshot Parse(string json)
    {
        var snapshot = JsonSerializer.Deserialize<ExecutionPolicySnapshot>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (snapshot?.Effective is not ("Restricted" or "AllSigned" or "RemoteSigned" or "Unrestricted" or "Bypass")
            || string.IsNullOrWhiteSpace(snapshot.MachinePolicy) || string.IsNullOrWhiteSpace(snapshot.UserPolicy))
            throw new InvalidOperationException(L("Не удалось прочитать политику PowerShell.", "Could not read the PowerShell policy."));
        return snapshot;
    }
    public async Task<ExecutionPolicySnapshot> ReadAsync(PowerShellEngine engine, CancellationToken token = default) => Parse(await _execute(engine, SnapshotCommand, token));
    public async Task<ExecutionPolicySnapshot> AllowLocalScriptsAsync(PowerShellEngine engine, CancellationToken token = default)
    {
        var before = await ReadAsync(engine, token);
        if (before.IsManaged) throw new InvalidOperationException(L("Политика управляется организацией. Изменение CurrentUser не отменяет групповую политику.", "The policy is managed by your organization. Changing CurrentUser does not override Group Policy."));
        var after = Parse(await _execute(engine, SetLocalScriptsCommand, token));
        if (!after.CurrentUser.Equals("RemoteSigned", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(L("PowerShell не подтвердил установку RemoteSigned для текущего пользователя.", "PowerShell did not confirm RemoteSigned for the current user."));
        return after;
    }
    private static async Task<string> ExecuteAsync(PowerShellEngine engine, string command, CancellationToken token)
    {
        // Resolve this engine's own security module; PSModulePath may be inherited from another PowerShell edition.
        const string prelude = "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; Import-Module (Join-Path $PSHOME 'Modules\\Microsoft.PowerShell.Security\\Microsoft.PowerShell.Security.psd1') -ErrorAction Stop; ";
        using var process = Process.Start(PowerShellHost.StartInfo(engine, prelude + command)) ?? throw new IOException(L("Не удалось открыть PowerShell.", "Could not open PowerShell."));
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            if (!token.IsCancellationRequested) throw new TimeoutException(L("Проверка политики PowerShell заняла больше 15 секунд.", "Checking the PowerShell policy took more than 15 seconds."));
            throw;
        }
        var output = await stdout; var error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? L("PowerShell не вернул сведения о политике.", "PowerShell did not return policy information.") : error.Trim());
        return output.Trim();
    }
}
