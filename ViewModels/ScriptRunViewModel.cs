using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using SC.ScriptForge.Infrastructure;
using SC.ScriptForge.Models;
using SC.ScriptForge.Presentation;
using SC.ScriptForge.Services;
using SC.ScriptForge.Core;

namespace SC.ScriptForge.ViewModels;

public sealed class ScriptRunViewModel : ObservableObject, IDisposable
{
    private readonly ScriptEntry _entry;
    private readonly string _language = LibraryLocalization.Language;
    private readonly ScriptParameterService _parameters = new();
    private readonly ScriptExecutionService _execution;
    private readonly RunProfileStore _profiles;
    private readonly RunHistoryStore _history;
    private readonly ExecutionPolicyService _policyService;
    private readonly DiagnosticLog? _logService;
    private ExecutionPolicySnapshot? _policy;
    private bool _policyBlocked;
    private bool _blockedDuringOneTimeRun;
    private bool _needsParameterRefresh;
    private bool _changingPolicy;
    private ScriptRunRecord? _lastRun;
    private bool _showOptional;
    private bool _showTechnical;
    private readonly DispatcherTimer _timer;
    private readonly ConcurrentQueue<ScriptOutput> _output = new();
    private int _droppedOutput;
    private readonly StringBuilder _console = new();
    private List<ScriptParameterViewModel> _allFields = new();
    private IReadOnlyList<ScriptParameterViewModel> _fields = Array.Empty<ScriptParameterViewModel>();
    private ScriptRunProfile _profile = new();
    private ScriptDefinition? _definition;
    private PowerShellEngine? _engine;
    private CancellationTokenSource? _inspectCancellation;
    private CancellationTokenSource? _runCancellation;
    private Task? _initialization;
    private bool _disposed;
    private bool _loading = true;
    private bool _running;
    private string _error = "";
    private string _notice = "";
    private string _status = "";
    private string _set = "";
    private string _log = "";
    private string _logPath = "";
    private bool _remember = true;
    private readonly Stopwatch _elapsed = new();
    public RunResultPresentation Result { get; } = new();
    private sealed class QueueProgress(ConcurrentQueue<ScriptOutput> queue, Action dropped) : IProgress<ScriptOutput>
    {
        public void Report(ScriptOutput value)
        {
            queue.Enqueue(value);
            while (queue.Count > 2_048 && queue.TryDequeue(out _)) dropped();
        }
    }

    public ScriptRunViewModel(ScriptEntry entry, string dataRoot, RunHistoryStore? history = null, ExecutionPolicyService? policyService = null, DiagnosticLog? log = null)
    {
        _entry = entry; ScriptName = entry.DisplayName; _execution = new(dataRoot); _profiles = new(dataRoot);
        _logService = log;
        _history = history ?? new RunHistoryStore(dataRoot);
        _policyService = policyService ?? new ExecutionPolicyService();
        _lastRun = _history.LatestFor(entry.Id);
        Engines = PowerShellHost.InstalledEngines();
        _engine = Engines.FirstOrDefault();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => { DrainOutput(); Raise(nameof(Elapsed)); };
    }
    public string ScriptName { get; }
    public string ScriptPath => _entry.FilePath;
    public string WorkingDirectory => Path.GetDirectoryName(ScriptPath)!;
    public IReadOnlyList<PowerShellEngine> Engines { get; }
    public IReadOnlyList<ScriptParameterViewModel> Parameters => _fields;
    public IReadOnlyList<ScriptParameterViewModel> PrimaryParameters => _fields.Where(x => x.IsPrimary).ToArray();
    public IReadOnlyList<ScriptParameterViewModel> OptionalParameters => _fields.Where(x => !x.IsPrimary).ToArray();
    public bool HasOptionalParameters => OptionalParameters.Count > 0;
    public string OptionalHeader => L($"Дополнительные · {OptionalParameters.Count}", $"Optional · {OptionalParameters.Count}");
    public bool ShowOptionalParameters { get => _showOptional; set => Set(ref _showOptional, value); }
    public bool ShowTechnicalDetails { get => _showTechnical; set => Set(ref _showTechnical, value); }
    public ScriptParameterViewModel? FirstInvalidParameter => _fields.FirstOrDefault(x => x.HasError);
    public ScriptRunRecord? LastRun { get => _lastRun; private set { if (Set(ref _lastRun, value)) { Raise(nameof(RunButtonText)); Raise(nameof(OutcomeText)); Raise(nameof(StatusColor)); Raise(nameof(OutcomeColor)); } } }
    public string RunButtonText => LastRun is null ? L("Запустить скрипт", "Run script") : L("Запустить ещё раз", "Run again");
    public string OutcomeText => IsRunning ? L("Скрипт выполняется…", "Script is running…") : LastRun?.Summary ?? L("Запуск ещё не выполнялся", "Not run yet");
    public string StatusColor => IsRunning ? "#087EFF" : HasError ? "#C4485D" : LastRun?.Color ?? "#52749A";
    public string OutcomeColor => IsRunning ? "#087EFF" : LastRun?.Color ?? "#52749A";
    public bool HasLog => LogText.Length > 0;
    public bool HasOutputLocation => Parameters.Any(p => !p.UseDefault && p.Role is ParameterRole.OutputFile or ParameterRole.OutputDirectory && !string.IsNullOrWhiteSpace(p.Value));
    public IReadOnlyList<string> ParameterSets => _definition?.ParameterSets ?? Array.Empty<string>();
    public bool HasParameterSets => ParameterSets.Count > 1;
    public bool HasPreparedScript => _definition is not null;
    public bool HasNoParameters => HasPreparedScript && Parameters.Count == 0;
    public bool HasPreparationError => !IsLoading && !HasPreparedScript && HasError;
    public string ParameterCount => Parameters.Count + L(" параметров", " parameters");
    public bool CanEdit => !IsRunning && !IsLoading && !IsChangingPolicy;
    public bool CanRun => CanEdit && HasPreparedScript && !_needsParameterRefresh && !IsLaunchBlocked;
    public bool IsChangingPolicy { get => _changingPolicy; private set { if (Set(ref _changingPolicy, value)) StateChanged(); } }
    public bool IsLaunchBlocked => Policy?.DisallowsScripts == true || PolicyBlocked;
    public bool CanBypassOnce => CanEdit && HasPreparedScript && !_needsParameterRefresh && !_blockedDuringOneTimeRun
        && Policy is { IsManaged: false } && (Policy.DisallowsScripts || PolicyBlocked && Policy.RequiresSignature);
    public bool CanAllowLocalScripts => CanBypassOnce && Policy is { HasProcessPolicy: false }
        && !string.Equals(Policy.CurrentUser, "RemoteSigned", StringComparison.OrdinalIgnoreCase);
    public bool CanRecheck => CanEdit && SelectedEngine is not null && (HasPreparationError || _needsParameterRefresh || IsLaunchBlocked && !CanBypassOnce);
    public bool CanRefreshFromSettings => CanEdit && SelectedEngine is not null && !CanRecheck;
    public bool ShowPolicyHint => HasPreparedScript && CanEdit && (IsLaunchBlocked || Policy is null);
    public bool ShowPolicyError => ShowPolicyHint && PolicyBlocked && HasError;
    public bool ShowErrorCard => HasError && !ShowPolicyError;
    public bool PolicyBlocked { get => _policyBlocked; private set { if (Set(ref _policyBlocked, value)) LaunchStateChanged(); } }
    public ExecutionPolicySnapshot? Policy
    {
        get => _policy;
        private set
        {
            if (Set(ref _policy, value)) LaunchStateChanged();
        }
    }
    public string PolicySummary => Policy?.Summary ?? (IsLoading ? L("Проверяем политику…", "Checking the policy…")
        : L("Не удалось проверить политику PowerShell", "Could not check the PowerShell policy"));
    public string PolicyHeading => PolicyBlocked ? L("PowerShell заблокировал запуск", "PowerShell blocked the run")
        : IsLaunchBlocked ? L("Обычный запуск ограничен", "Script execution is restricted") : PolicySummary;
    public string PolicyDetails
    {
        get
        {
            if (!IsLaunchBlocked)
                return L("Можно попробовать обычный запуск. PowerShell применит действующие правила.", "You can try running the script normally. PowerShell will enforce the current rules.");
            if (Policy is { IsManaged: true, DisallowsScripts: true })
                return L("Организация запретила запуск скриптов. Обратитесь к администратору и после разрешения нажмите «Проверить снова».",
                    "Your organization disabled script execution. Contact your administrator and click “Check again” after approval.");
            if (Policy is { IsManaged: true })
                return L("Действуют правила организации. Запросите у администратора разрешённую или подписанную копию скрипта.",
                    "Your organization's rules apply. Ask your administrator for an approved or signed copy of the script.");
            if (CanBypassOnce)
                return L("Если вы доверяете этому скрипту, разрешите запуск только на этот раз.", "If you trust this script, you can allow this run once.");
            if (Policy is { Effective: "RemoteSigned" or "AllSigned" })
                return L("Уточните, можно ли использовать подписанную копию скрипта, и нажмите «Проверить снова».",
                    "Ask whether you can use a signed copy of the script, then click “Check again”.");
            return L("Передайте сведения администратору. После исправления нажмите «Проверить снова».",
                "Share the details with your administrator. After resolving the issue, click “Check again”.");
        }
    }
    public string PolicyDiagnostic => $"{SelectedEngine?.Name}\n{Path.GetFileName(ScriptPath)}\n{PolicySummary}"
        + (Policy is { } policy ? $"\nMachinePolicy: {policy.MachinePolicy}\nUserPolicy: {policy.UserPolicy}\nProcess: {policy.Process}\nCurrentUser: {policy.CurrentUser}\nLocalMachine: {policy.LocalMachine}" : "")
        + (ShowPolicyError ? "\n\n" + Error : "");
    public string RecheckText => HasPreparationError || _needsParameterRefresh ? L("Обновить параметры", "Refresh parameters") : L("Проверить снова", "Check again");
    public string LaunchStatus => IsLoading ? L("Проверяем скрипт и разрешения…", "Checking script and permissions…")
        : IsChangingPolicy ? L("Сохраняем настройку PowerShell…", "Saving the PowerShell setting…")
        : HasPreparationError ? L("Ошибка подготовки скрипта", "Script preparation failed")
        : IsRunning ? Status
        : _needsParameterRefresh ? L("Скрипт изменился", "The script has changed")
        : IsLaunchBlocked ? L("Запуск ограничен", "Script execution is restricted")
        : FirstInvalidParameter is not null ? L("Проверьте выделенные поля", "Check the highlighted fields")
        : Status;
    public bool HasError => Error.Length > 0;
    public bool HasNotice => Notice.Length > 0;
    public string Notice { get => _notice; private set { if (Set(ref _notice, value)) Raise(nameof(HasNotice)); } }
    public string Elapsed => ScriptRunRecord.FormatDuration(_elapsed.Elapsed);
    public string OutputLocation => Parameters.FirstOrDefault(p => !p.UseDefault && p.Role is ParameterRole.OutputFile or ParameterRole.OutputDirectory)?.Value is { Length: > 0 } value ? value : L("Путь результата задаётся параметрами скрипта", "The output path is set by the script parameters");
    public string Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(LaunchStatus)); } }
    public string Error { get => _error; private set { if (Set(ref _error, value)) { Raise(nameof(HasError)); Raise(nameof(StatusColor)); LaunchStateChanged(); } } }
    public string LogText { get => _log; private set { if (Set(ref _log, value)) Raise(nameof(HasLog)); } }
    public string LogPath { get => _logPath; private set => Set(ref _logPath, value); }
    public bool RememberParameters { get => _remember; set => Set(ref _remember, value); }
    public bool IsLoading { get => _loading; private set { if (Set(ref _loading, value)) StateChanged(); } }
    public bool IsRunning { get => _running; private set { if (Set(ref _running, value)) StateChanged(); } }
    public PowerShellEngine? SelectedEngine
    {
        get => _engine;
        set
        {
            if (value is null || IsRunning || IsChangingPolicy || !Set(ref _engine, value)) return;
            if (_initialization is not null) _ = ReloadAsync();
        }
    }
    public string SelectedParameterSet
    {
        get => _set;
        set { if (Set(ref _set, value ?? "")) UpdateFields(); }
    }

    public Task InitializeAsync() => _initialization ??= InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        _profile = await Task.Run(() => _profiles.Load(_entry.Id));
        _engine = Engines.FirstOrDefault(x => x.Id == _profile.EngineId) ?? Engines.FirstOrDefault();
        Raise(nameof(SelectedEngine));
        await ReloadAsync();
    }
    public async Task ReloadAsync()
    {
        if (_disposed || IsRunning || IsChangingPolicy) return;
        if (HasPreparedScript)
        {
            _profile.ParameterSet = SelectedParameterSet;
            _profile.Parameters = _allFields.Where(x => !x.IsSecret).ToDictionary(x => x.Name, x => x.Capture(), StringComparer.OrdinalIgnoreCase);
        }
        _inspectCancellation?.Cancel(); _inspectCancellation?.Dispose();
        var cancellation = _inspectCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        IsLoading = true;
        _needsParameterRefresh = false;
        _blockedDuringOneTimeRun = false;
        PolicyBlocked = false;
        Policy = null;
        Error = "";
        Notice = "";
        try
        {
            if (SelectedEngine is { } engine)
                await Task.WhenAll(InspectScriptAsync(engine, token), CheckPolicyAsync(engine, token));
            else
                Error = L("PowerShell не найден. Установите доступную вам версию PowerShell и откройте окно запуска снова.",
                    "PowerShell was not found. Install an available version of PowerShell and reopen the run window.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (!_disposed && !token.IsCancellationRequested) IsLoading = false; }
    }

    private async Task CheckPolicyAsync(PowerShellEngine engine, CancellationToken token)
    {
        var policy = await ReadPolicySafelyAsync(engine, token);
        token.ThrowIfCancellationRequested();
        Policy = policy;
    }

    private async Task InspectScriptAsync(PowerShellEngine engine, CancellationToken token)
    {
        try
        {
            var definition = await _parameters.InspectAsync(ScriptPath, engine, token);
            token.ThrowIfCancellationRequested();
            foreach (var old in _allFields) old.PropertyChanged -= FieldChanged;
            _definition = definition;
            _allFields = definition.Parameters.Select(x => new ScriptParameterViewModel(x, _language)).ToList();
            _set = definition.ParameterSets.Contains(_profile.ParameterSet) ? _profile.ParameterSet
                : definition.ParameterSets.Contains(definition.DefaultSet) ? definition.DefaultSet : definition.ParameterSets.FirstOrDefault() ?? "";
            foreach (var field in _allFields)
            {
                field.SetParameterSet(_set);
                if (_profile.Parameters.TryGetValue(field.Name, out var preset)) field.Restore(preset);
                field.PropertyChanged += FieldChanged;
            }
            UpdateFields();
            Raise(nameof(ParameterSets)); Raise(nameof(HasParameterSets)); Raise(nameof(SelectedParameterSet));
            Status = L("Готов к запуску", "Ready to run");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception or System.Text.Json.JsonException)
        {
            token.ThrowIfCancellationRequested();
            _logService?.Failure("script.inspect", ex);
            _definition = null;
            foreach (var field in _allFields) field.PropertyChanged -= FieldChanged;
            _allFields.Clear(); _set = ""; UpdateFields();
            Raise(nameof(ParameterSets)); Raise(nameof(HasParameterSets)); Raise(nameof(SelectedParameterSet));
            Error = DescribePowerShellError(ex);
            Status = "";
        }
    }

    private static string DescribePowerShellError(Exception ex) => ex is Win32Exception { NativeErrorCode: 5 or 577 or 1260 } denied
        ? L($"Windows отклонила запуск PowerShell (код {denied.NativeErrorCode}). Передайте эту ошибку администратору.\n",
            $"Windows denied access to PowerShell (code {denied.NativeErrorCode}). Share this error with your administrator.\n") + ex.Message.Trim()
        : ex.Message.Trim();

    private void UpdateFields()
    {
        foreach (var field in _allFields) field.SetParameterSet(_set);
        _fields = _allFields.Where(x => x.Definition.Sets.Contains("*") || x.Definition.Sets.Contains(_set)).ToArray();
        Raise(nameof(Parameters)); Raise(nameof(ParameterCount)); Raise(nameof(HasPreparedScript)); Raise(nameof(HasNoParameters)); Raise(nameof(OutputLocation));
        Raise(nameof(PrimaryParameters)); Raise(nameof(OptionalParameters)); Raise(nameof(HasOptionalParameters)); Raise(nameof(OptionalHeader)); Raise(nameof(HasOutputLocation));
        if (PrimaryParameters.Count == 0 && HasOptionalParameters) ShowOptionalParameters = true;
        Raise(nameof(LaunchStatus));
    }
    private void FieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScriptParameterViewModel.Value) or nameof(ScriptParameterViewModel.UseDefault) or nameof(ScriptParameterViewModel.Role)) { Raise(nameof(OutputLocation)); Raise(nameof(HasOutputLocation)); }
        if (e.PropertyName == nameof(ScriptParameterViewModel.HasError)) Raise(nameof(LaunchStatus));
    }
    private void StateChanged()
    {
        Raise(nameof(CanEdit));
        Raise(nameof(OutcomeText)); Raise(nameof(StatusColor));
        Raise(nameof(OutcomeColor));
        LaunchStateChanged();
    }
    private void LaunchStateChanged()
    {
        Raise(nameof(HasPreparationError)); Raise(nameof(CanRun)); Raise(nameof(CanRecheck)); Raise(nameof(RecheckText));
        Raise(nameof(CanBypassOnce)); Raise(nameof(CanAllowLocalScripts)); Raise(nameof(CanRefreshFromSettings));
        Raise(nameof(ShowPolicyHint)); Raise(nameof(ShowPolicyError)); Raise(nameof(ShowErrorCard));
        Raise(nameof(PolicySummary)); Raise(nameof(PolicyHeading)); Raise(nameof(PolicyDetails));
        Raise(nameof(IsLaunchBlocked)); Raise(nameof(LaunchStatus));
    }

    public ScriptExecutionRequest? PrepareRequest()
    {
        if (_definition is null || SelectedEngine is null) return null;
        var bound = new List<BoundScriptParameter>(); var output = new List<string>(); var valid = true;
        foreach (var field in Parameters)
        {
            if (!field.TryBind(WorkingDirectory, out var parameter, out var directory)) { valid = false; continue; }
            if (parameter is not null) bound.Add(parameter);
            if (directory is not null) output.Add(directory);
        }
        if (!valid)
        {
            if (OptionalParameters.Any(x => x.HasError)) ShowOptionalParameters = true;
            Error = "";
            Raise(nameof(FirstInvalidParameter));
            return null;
        }
        Error = "";
        var reportLanguage = bound.FirstOrDefault(p => p.Name.Equals("Language", StringComparison.OrdinalIgnoreCase))?.Value as string ?? _language;
        return new(ScriptPath, _definition.Fingerprint, SelectedEngine, bound, output) { Language = LibraryLocalization.Normalize(reportLanguage) };
    }
    public async Task SaveProfileAsync()
    {
        _profile = new ScriptRunProfile
        {
            EngineId = SelectedEngine?.Id ?? "windows", ParameterSet = SelectedParameterSet,
            Parameters = _allFields.Where(x => !x.IsSecret).ToDictionary(x => x.Name, x => x.Capture(), StringComparer.OrdinalIgnoreCase)
        };
        await Task.Run(() => _profiles.Save(_entry.Id, _profile));
    }

    private async Task<ExecutionPolicySnapshot?> ReadPolicySafelyAsync(PowerShellEngine engine, CancellationToken token = default)
    {
        try { return await _policyService.ReadAsync(engine, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception or System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested) _logService?.Failure("script.policy.read", ex);
            return null;
        }
    }
    public async Task AllowLocalScriptsAsync()
    {
        if (!CanAllowLocalScripts || SelectedEngine is null) return;
        IsChangingPolicy = true; Error = ""; Notice = "";
        try
        {
            Policy = await _policyService.AllowLocalScriptsAsync(SelectedEngine);
            Error = "";
            PolicyBlocked = false;
            Notice = string.Equals(Policy.Effective, "RemoteSigned", StringComparison.OrdinalIgnoreCase)
                ? L("Локальные скрипты разрешены для вашей учётной записи. Можно запустить скрипт.", "Local scripts are allowed for your account. You can run the script.")
                : L($"Настройка сохранена для вашей учётной записи. Действующая политика — {Policy.Effective}.", $"The setting was saved for your account. The effective policy is {Policy.Effective}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception or System.Text.Json.JsonException)
        {
            Policy = await ReadPolicySafelyAsync(SelectedEngine);
            _logService?.Failure("script.policy", ex);
            Error = DescribePowerShellError(ex);
        }
        finally { IsChangingPolicy = false; }
    }
    public async Task RunAsync(bool bypassOnce = false)
    {
        if (bypassOnce ? !CanBypassOnce : !CanRun) return;
        var request = PrepareRequest();
        if (request is null) return;
        request = request with { BypassOnce = bypassOnce };
        PolicyBlocked = false;
        Result.Reset(WorkingDirectory, request.Language);
        IsRunning = true; Error = ""; Notice = ""; Status = L("Выполняется…", "Running…"); _console.Clear(); LogText = ""; LogPath = "";
        while (_output.TryDequeue(out _)) { }
        _droppedOutput = 0;
        _runCancellation = new CancellationTokenSource();
        _elapsed.Restart(); _timer.Start();
        var outcome = RunOutcome.Failed;
        int? exitCode = null;
        _output.Enqueue(new ScriptOutput("▶ " + ScriptName + " · " + SelectedEngine!.Name) { Kind = ScriptOutputKind.Diagnostic });
        if (bypassOnce) _output.Enqueue(new ScriptOutput(L("Режим: Bypass только для этого процесса. Следующий запуск использует обычную политику.", "Mode: Bypass for this process only. The next run uses the regular policy.")) { Kind = ScriptOutputKind.Diagnostic });
        try
        {
            if (RememberParameters)
            {
                try { await SaveProfileAsync(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice = L("Не удалось запомнить параметры. Запуск продолжается с введёнными значениями.", "Could not remember the parameters. The run continues with the entered values."); }
            }
            var result = await _execution.RunAsync(request, new QueueProgress(_output, () => Interlocked.Increment(ref _droppedOutput)), _runCancellation.Token);
            LogPath = result.LogPath;
            Error = result.TimedOut ? L("Превышено время выполнения (10 минут). Дочерний процесс остановлен; уже выполненные действия сохраняются.", "Run time exceeded (10 minutes). The child process was stopped; actions already performed are kept.") : "";
            _blockedDuringOneTimeRun = result.ExecutionPolicyBlocked && bypassOnce;
            PolicyBlocked = result.ExecutionPolicyBlocked;
            if (PolicyBlocked)
            {
                Policy = await ReadPolicySafelyAsync(request.Engine);
            }
            outcome = result.Cancelled ? RunOutcome.Stopped : result.ExitCode == 0 ? RunOutcome.Success : RunOutcome.Failed;
            exitCode = result.ExitCode;
            Status = result.TimedOut ? L("Превышено время выполнения", "Run time exceeded") : result.Cancelled ? L("Остановлен", "Stopped") : result.ExitCode == 0 ? L("Выполнен успешно", "Completed successfully") : L("Не удалось завершить задачу", "Could not complete the task");
            _output.Enqueue(new ScriptOutput("\n" + Status + L(" · код ", " · code ") + result.ExitCode + " · " + ScriptRunRecord.FormatDuration(result.Duration)) { Kind = ScriptOutputKind.Diagnostic });
        }
        catch (OperationCanceledException) { Status = L("Остановлен", "Stopped"); outcome = RunOutcome.Stopped; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or TimeoutException or System.Text.Json.JsonException)
        {
            if (ex is ScriptSourceChangedException) _needsParameterRefresh = true;
            else if (bypassOnce) Policy = await ReadPolicySafelyAsync(request.Engine);
            _logService?.Failure("script.run", ex);
            Error = DescribePowerShellError(ex);
            Status = L("Не удалось выполнить", "Could not run");
            _output.Enqueue(new ScriptOutput(ex.Message, true));
        }
        finally
        {
            _elapsed.Stop(); _timer.Stop(); DrainOutput(drainAll: true);
            if (outcome == RunOutcome.Failed && !HasError)
                Error = Result.Errors.FirstOrDefault()?.Text ?? L($"Скрипт завершился с ошибкой (код {exitCode}). Подробности доступны в диагностике запуска.", $"The script finished with an error (code {exitCode}). Details are available in the run diagnostics.");
            Result.Complete(outcome, Error);
            if (outcome == RunOutcome.Success && Result.HasWarnings) Status = L("Выполнено с замечаниями", "Completed with warnings");
            var record = new ScriptRunRecord(_entry.Id, DateTimeOffset.UtcNow, _elapsed.Elapsed, outcome, exitCode) { UsedBypass = bypassOnce };
            LastRun = record;
            try { await _history.RecordAsync(record); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice = L("Результат готов. Не удалось сохранить историю запусков.", "The result is ready. Could not save the run history."); }
            _runCancellation.Dispose(); _runCancellation = null;
            IsRunning = false; Raise(nameof(Elapsed));
        }
    }
    public void Stop() { if (IsRunning) { Status = L("Останавливаем…", "Stopping…"); _runCancellation?.Cancel(); } }
    public void ShowMessage(string message) => Error = message;
    public void ShowNotice(string message) { Error = ""; Notice = message; }
    private void DrainOutput(bool drainAll = false)
    {
        var changed = false;
        for (var i = 0; i < (drainAll ? 2_049 : 300) && _output.TryDequeue(out var line); i++)
        {
            _console.AppendLine((line.IsError ? "! " : line.Kind == ScriptOutputKind.Warning ? "⚠ " : "") + line.Text);
            Result.Accept(line, notify: false); changed = true;
        }
        if (_console.Length > 120_000) _console.Remove(0, _console.Length - 100_000);
        var dropped = Interlocked.Exchange(ref _droppedOutput, 0);
        if (dropped > 0) Result.MarkOmitted(dropped);
        if (changed) { LogText = _console.ToString(); Result.Refresh(); }
    }
    public void Dispose()
    {
        _disposed = true; _inspectCancellation?.Cancel(); _inspectCancellation?.Dispose();
        _runCancellation?.Cancel(); _timer.Stop();
        foreach (var field in _allFields) field.PropertyChanged -= FieldChanged;
    }
}
