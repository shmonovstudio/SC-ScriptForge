using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SC.ScriptForge.Core;
using SC.ScriptForge.Models;
using SC.ScriptForge.Presentation;
using SC.ScriptForge.Services;
using SC.ScriptForge.ViewModels;

namespace SC.ScriptForge;

public sealed class ScriptRunWindow : Window
{
    public ScriptRunViewModel ViewModel { get; }
    private readonly StackPanel _fields = Ui.Stack();
    private readonly ContentControl _results = new() { Name = "RunResults", HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly DiagnosticLog _log;
    private readonly Button? _askAi;
    private bool _initializing;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _previewCount;
    private static readonly FontFamily Mono = new("avares://SC.ScriptForge/Assets/Fonts/JetBrainsMono#JetBrains Mono, Consolas");
    private readonly SelectableTextBlock _console = new() { FontFamily = Mono, FontSize = 11.5, LineHeight = 19, TextWrapping = TextWrapping.Wrap, Margin = new(14, 10), Inlines = new() };
    private readonly ScrollViewer _consoleScroll;
    private readonly Expander _diagnostics;
    private bool _consoleDirty = true;
    public ScriptRunWindow(ScriptEntry entry, string dataRoot, RunHistoryStore history, DiagnosticLog log, Func<ScriptEntry,string,bool>? explainError = null)
    {
        _log = log; ViewModel = new(entry, dataRoot, history, log: log); DataContext = ViewModel;
        _consoleScroll = new ScrollViewer { Content = _console, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Title = entry.DisplayName + " · SC ScriptForge"; Width = 1180; Height = 840; MinWidth = 900; MinHeight = 640; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var engine = new ComboBox { ItemsSource = ViewModel.Engines, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<PowerShellEngine>((e, _) => Ui.Text(e?.Name ?? "")) };
        engine.Bind(ComboBox.SelectedItemProperty, new Binding("SelectedEngine") { Mode = BindingMode.TwoWay }); engine.Bind(IsEnabledProperty, new Binding("CanEdit"));
        var sets = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        sets.Bind(ItemsControl.ItemsSourceProperty, new Binding("ParameterSets")); sets.Bind(ComboBox.SelectedItemProperty, new Binding("SelectedParameterSet") { Mode = BindingMode.TwoWay });
        sets.Bind(IsVisibleProperty, new Binding("HasParameterSets")); sets.Bind(IsEnabledProperty, new Binding("CanEdit"));
        var remember = new CheckBox { Content = Ui.Text(L("Запоминать параметры", "Remember parameters"), size: 12), Margin = new(2, 0) };
        ToolTip.SetTip(remember, L("Пароли, токены и другие секретные значения не сохраняются.", "Passwords, tokens and other secret values are not saved."));
        remember.Bind(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("RememberParameters") { Mode = BindingMode.TwoWay });
        var run = Ui.Button(L("Запустить скрипт", "Run script"), () => StartAsync(), "primary");
        run.Name = "RunStart";
        run.Content = Ui.Row(Ui.Icon("play", 16), Ui.Bound("RunButtonText"));
        run.Bind(AutomationProperties.NameProperty, new Binding("RunButtonText"));
        run.Bind(IsVisibleProperty, new Binding("CanRun"));
        ToolTip.SetTip(run, "Ctrl+Enter");
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Control || !ViewModel.CanRun) return;
            e.Handled = true;
            await StartAsync();
        }, RoutingStrategies.Tunnel);
        var stop = Ui.WithIcon(Ui.Action(L("Остановить", "Stop"), ViewModel.Stop, "ghost"), "stop"); stop.Name = "RunStop";
        stop.Bind(IsVisibleProperty, new Binding("IsRunning"));
        var reload = Ui.Button(L("Обновить параметры", "Refresh parameters"), () => SafeAsync(ViewModel.ReloadAsync)); reload.Bind(IsEnabledProperty, new Binding("CanEdit"));
        reload.Bind(IsVisibleProperty, new Binding("CanRefreshFromSettings"));
        var retry = Ui.Button(L("Проверить снова", "Check again"), () => SafeAsync(ViewModel.ReloadAsync));
        retry.Name = "RunRecheck";
        retry.Bind(ContentControl.ContentProperty, new Binding("RecheckText"));
        retry.Bind(AutomationProperties.NameProperty, new Binding("RecheckText"));
        retry.Bind(IsVisibleProperty, new Binding("CanRecheck"));
        var bypass = Ui.WithIcon(Ui.Button(L("Запустить один раз…", "Run once…"), () => SafeAsync(async () =>
        {
            if (await Dialogs.ConfirmAsync(this, L("Разрешить один запуск?", "Allow this run once?"),
                L($"Скрипт «{entry.DisplayName}» выполнится с вашими правами. Этот процесс PowerShell использует режим Bypass. Продолжайте, только если доверяете скрипту.",
                    $"“{entry.DisplayName}” will run with your permissions. This PowerShell process will use Bypass. Continue only if you trust the script.")))
                await StartAsync(bypassOnce: true);
        }), "primary"), "play");
        bypass.Name = "RunOnce"; bypass.Bind(IsVisibleProperty, new Binding("CanBypassOnce"));
        var allow = Ui.Button(L("Разрешить локальные скрипты…", "Allow local scripts…"), () => SafeAsync(async () =>
        {
            if (await Dialogs.ConfirmAsync(this, L("Разрешить локальные скрипты для вашей учётной записи?", "Allow local scripts for your account?"),
                L("Для выбранного PowerShell будет сохранена политика RemoteSigned. Она действует и вне SC ScriptForge. Скачанным скриптам может понадобиться подпись.",
                    "The selected PowerShell will use RemoteSigned for your account, including outside SC ScriptForge. Downloaded scripts may require a signature.")))
                await ViewModel.AllowLocalScriptsAsync();
        }));
        allow.Name = "RunAllowLocal"; allow.Bind(IsVisibleProperty, new Binding("CanAllowLocalScripts"));
        var policySummary = Ui.Bound("PolicySummary", "muted"); policySummary.FontSize = 12;
        var engineField = Ui.Field(L("Версия PowerShell", "PowerShell version"), engine);
        engineField.IsVisible = ViewModel.Engines.Count > 1;
        var policyBody = Ui.Stack(engineField, policySummary, reload, allow);
        var policy = SectionExpander(L("Настройки PowerShell", "PowerShell settings"), policyBody); policy.Name = "RunEngineSettings";
        policy.IsVisible = ViewModel.Engines.Count > 0;
        _fields.Spacing = 12;
        var parameterHeading = Ui.Row(Ui.Icon("settings", 16), Ui.Text(L("Параметры запуска", "Run parameters"), "section", 14)); parameterHeading.Spacing = 9;
        var parameterBody = Ui.Stack(sets, _fields); parameterBody.Spacing = 16;
        var parameterCard = Feedback.Panel(parameterBody, 16); parameterCard.Name = "RunParameters";
        remember.Bind(IsEnabledProperty, new Binding("CanEdit"));
        remember.Bind(IsVisibleProperty, new Binding("HasPreparedScript"));
        var left = Ui.Stack(parameterCard, remember, policy); left.Spacing = 14;
        var errorText = new SelectableTextBlock { Name = "RunErrorText", TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 19 };
        errorText.Bind(SelectableTextBlock.TextProperty, new Binding("Error"));
        Ui.Resource(errorText, TextBlock.ForegroundProperty, "ScDanger");
        var copyError = Ui.WithIcon(Ui.Button(L("Копировать ошибку", "Copy error"), () => SafeAsync(async () =>
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(ViewModel.Error);
        }), "ghost"), "copy"); copyError.Name = "RunCopyError";
        copyError.FontSize = 11; copyError.MinHeight = 28; copyError.Padding = new(8, 4);
        var errorHeading = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var errorTitle = Ui.Text(L("Ошибка запуска", "Run error"), "section", 13);
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModel.HasPreparationError))
                errorTitle.Text = ViewModel.HasPreparationError ? L("Ошибка подготовки скрипта", "Script preparation failed") : L("Ошибка запуска", "Run error");
        };
        errorHeading.Children.Add(errorTitle); errorHeading.Children.Add(copyError.Place(0, 1));
        var error = Feedback.Callout(Tone.Danger, "failed", Ui.Stack(errorHeading, errorText));
        error.Name = "RunError"; error.Bind(IsVisibleProperty, new Binding("ShowErrorCard"));
        var policyTitle = Ui.Bound("PolicyHeading", "section"); policyTitle.FontSize = 14;
        var policyDetails = Ui.Bound("PolicyDetails", "soft"); policyDetails.FontSize = 12; policyDetails.LineHeight = 19;
        var policyError = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        policyError.Bind(SelectableTextBlock.TextProperty, new Binding("Error"));
        policyError.Bind(IsVisibleProperty, new Binding("ShowPolicyError"));
        var copyPolicy = Ui.WithIcon(Ui.Button(L("Копировать сведения", "Copy details"), () => SafeAsync(async () =>
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(ViewModel.PolicyDiagnostic);
        }), "ghost"), "copy");
        copyPolicy.Bind(IsVisibleProperty, new Binding("CanRecheck"));
        var policyHint = Feedback.Callout(Tone.Warning, "warning", Ui.Stack(policyTitle, policyDetails, policyError, copyPolicy));
        policyHint.Name = "RunPolicyHint"; policyHint.Bind(IsVisibleProperty, new Binding("ShowPolicyHint"));
        var notice = Ui.Bound("Notice", "muted"); notice.Bind(IsVisibleProperty, new Binding("HasNotice"));
        var consoleFrame = new Border { Child = _consoleScroll, Height = 240, CornerRadius = new(10), BorderThickness = new(1), ClipToBounds = true };
        Ui.Resource(consoleFrame, Border.BackgroundProperty, "ScCodeBackground"); Ui.Resource(consoleFrame, Border.BorderBrushProperty, "ScBorder");
        var copyLog = Ui.WithIcon(Ui.Button(L("Копировать журнал", "Copy log"), () => SafeAsync(async () => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(ViewModel.LogText); }), "ghost"), "copy");
        var copy = Ui.WithIcon(Ui.Button(L("Копировать отчёт", "Copy report"), () => SafeAsync(async () => { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(ViewModel.Result.Report()); })), "copy");
        copy.Name = "RunCopyReport"; copy.Classes.Add("ghost"); copy.FontSize = 12; copy.MinHeight = 32; copy.Padding = new(10, 6);
        void UpdateCopy() => copy.IsVisible = ViewModel.Result.State is not RunState.Idle and not RunState.Running && !ViewModel.IsRunning;
        ViewModel.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(ViewModel.LastRun) or nameof(ViewModel.IsRunning)) UpdateCopy(); }; UpdateCopy();
        var folder = Ui.WithIcon(Ui.Button(L("Папка журнала", "Log folder"), () => SafeAsync(() => { if (File.Exists(ViewModel.LogPath)) Process.Start(new ProcessStartInfo(Path.GetDirectoryName(ViewModel.LogPath)!) { UseShellExecute = true }); return Task.CompletedTask; }), "ghost"), "folderopen");
        var logPath = Ui.Bound("LogPath", "muted"); logPath.FontSize = 11;
        var logActions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 }; logActions.Children.Add(folder); logActions.Children.Add(copyLog);
        _diagnostics = SectionExpander(L("Расширенная диагностика", "Advanced diagnostics"), Ui.Stack(consoleFrame, logPath, logActions)); _diagnostics.Name = "RunDiagnostics";
        _diagnostics.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty && _diagnostics.IsExpanded) RenderConsole(); };
        var right = Ui.Stack(policyHint, error, notice, _results, _diagnostics); right.Spacing = 16;
        if (explainError is not null)
        {
            _askAi = Ui.Action(L("Исправить ошибку в SC AI", "Fix the error with SC AI"),() =>
            {
                var text = ViewModel.Error + "\n" + string.Join('\n',ViewModel.LogText.Split('\n').Where(line => line.StartsWith("! ")));
                if (text.Length > 12000) text = text[..12000];
                if (explainError(entry,text.Trim())) Close();
            });
            _askAi.IsVisible = false; _askAi.Bind(IsEnabledProperty,new Binding("CanEdit")); right.Children.Add(_askAi);
        }
        var root = new Grid { Name = "RunWorkspace", RowDefinitions = new("Auto,*,Auto"), RowSpacing = 18, Margin = new(28, 24) };
        var title = Ui.Text(entry.DisplayName, "heading", 24); title.Name = "RunTitle"; title.LineHeight = 32;
        var file = Ui.Text(Path.GetFileName(entry.FilePath), "muted", 12);
        ToolTip.SetTip(file, entry.FilePath);
        var engineName = Ui.Bound("SelectedEngine.Name", "muted"); engineName.FontSize = 12; engineName.Margin = new(0, 0, 14, 0);
        var metadata = new WrapPanel { Children = { engineName, file } };
        var headingCopy = Ui.Stack(title, metadata); headingCopy.Spacing = 5;
        var header = new Grid { ColumnDefinitions = new("46,*"), ColumnSpacing = 14 };
        var badge = Ui.IconBadge("script", 21); badge.Width = badge.Height = 46; badge.VerticalAlignment = VerticalAlignment.Top; badge.Margin = new(0, 5, 0, 0);
        header.Children.Add(badge); header.Children.Add(headingCopy.Place(0, 1)); root.Children.Add(header);
        var body = new Grid { Name = "RunBody", ColumnDefinitions = new("320,*"), ColumnSpacing = 24 };
        var parameterColumn = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 12 };
        parameterHeading.VerticalAlignment = VerticalAlignment.Center;
        parameterColumn.Children.Add(new Border { Name = "RunParametersHeading", Child = parameterHeading, MinHeight = 32 });
        var parameterScroll = Ui.Scroll(left); parameterScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        parameterColumn.Children.Add(parameterScroll.Place(1, 0)); body.Children.Add(parameterColumn);
        var resultColumn = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 12 };
        var resultHeading = new Grid { Name = "RunResultsHeading", ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, MinHeight = 32 };
        resultHeading.Children.Add(Ui.Row(Ui.Icon("list", 16), Ui.Text(L("Результат выполнения", "Run result"), "section", 14)));
        resultHeading.Children.Add(copy.Place(0, 1)); resultColumn.Children.Add(resultHeading);
        var resultScroll = Ui.Scroll(right);
        resultScroll.Name = "RunResultScroll";
        resultScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        resultColumn.Children.Add(resultScroll.Place(1, 0));
        body.Children.Add(resultColumn.Place(0, 1)); root.Children.Add(body.Place(1, 0));
        foreach (var button in new[] { run, bypass, retry, stop })
        {
            button.MinWidth = 154;
            button.MinHeight = 42;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
        }
        var actions = Ui.Row(run, bypass, retry, stop);
        var status = Ui.Bound("LaunchStatus", "section"); status.FontSize = 13;
        var elapsed = Ui.Bound("Elapsed", "mono"); elapsed.FontSize = 11; Ui.Resource(elapsed, TextBlock.ForegroundProperty, "ScMuted");
        elapsed.Bind(IsVisibleProperty, new Binding("IsRunning"));
        var state = Ui.Stack(status, elapsed); state.Spacing = 3; state.VerticalAlignment = VerticalAlignment.Center;
        var footer = new Grid { Name = "RunFooter", ColumnDefinitions = new("*,Auto"), ColumnSpacing = 20, MinHeight = 42 };
        footer.Children.Add(state); footer.Children.Add(actions.Place(0, 1));
        var footerFrame = new Border { Child = footer, Padding = new(0, 16, 0, 0), BorderThickness = new(0, 1, 0, 0) };
        Ui.Resource(footerFrame, Border.BorderBrushProperty, "ScLine"); root.Children.Add(footerFrame.Place(2, 0)); Content = root;
        SizeChanged += (_, e) => body.ColumnDefinitions[0].Width = new GridLength(e.NewSize.Width < 1040 ? 300 : 320);
        ViewModel.PropertyChanged += VmChanged;
        _previewTimer.Tick += (_, _) => { var count = ViewModel.Result.Tables.Sum(t => t.Count) + ViewModel.Result.Messages.Count + ViewModel.Result.Files.Count + ViewModel.Result.ErrorCount; if (count != _previewCount) { _previewCount = count; RenderResults(); } };
        Opened += async (_, _) => { if (_initializing) return; _initializing = true; await SafeAsync(ViewModel.InitializeAsync); RebuildParameters(); };
        Closing += (_, e) => { if (ViewModel.IsRunning || ViewModel.IsChangingPolicy) { e.Cancel = true; ViewModel.ShowNotice(L("Остановите скрипт или дождитесь завершения операции перед закрытием.", "Stop the script or wait for the operation to finish before closing.")); } };
        Closed += (_, _) => { _previewTimer.Stop(); ViewModel.PropertyChanged -= VmChanged; ViewModel.Dispose(); };
        RebuildParameters();
        RenderResults();
        Motion.RevealOnOpen(this);
    }
    private Task StartAsync(bool bypassOnce = false) => SafeAsync(async () =>
    {
        var previous = ViewModel.LastRun;
        await ViewModel.RunAsync(bypassOnce);
        if (!ReferenceEquals(previous, ViewModel.LastRun)) _log.Event("script.completed");
    });

    private async Task SafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { _log.Failure("script.operation", e); var error = OperationError.From(e); ViewModel.ShowMessage(error.Message + " " + error.Action); }
    }
    private void VmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_askAi is not null && e.PropertyName is nameof(ScriptRunViewModel.Error) or nameof(ScriptRunViewModel.LastRun)) _askAi.IsVisible = ViewModel.HasError || ViewModel.LastRun?.Outcome == RunOutcome.Failed;
        if (e.PropertyName is nameof(ScriptRunViewModel.Parameters) or nameof(ScriptRunViewModel.IsLoading)) RebuildParameters();
        if (e.PropertyName == nameof(ScriptRunViewModel.IsRunning)) { if (ViewModel.IsRunning) { _previewCount = -1; _previewTimer.Start(); } else _previewTimer.Stop(); }
        if (e.PropertyName is nameof(ScriptRunViewModel.IsRunning) or nameof(ScriptRunViewModel.LastRun) or nameof(ScriptRunViewModel.ShowPolicyHint)) RenderResults();
        if (e.PropertyName == nameof(ScriptRunViewModel.FirstInvalidParameter) && ViewModel.FirstInvalidParameter is { } invalid)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var field = _fields.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "RunParameter" && b.Tag as string == invalid.Name);
                var input = field?.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.IsEffectivelyVisible && c is TextBox or ComboBox or CheckBox);
                input?.Focus();
                field?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
        if (e.PropertyName == nameof(ScriptRunViewModel.LogText)) { _consoleDirty = true; if (_diagnostics.IsExpanded) RenderConsole(); }
    }
    /// <summary>Colour-coded diagnostic log: errors, warnings, the run header and the exit summary stand out from plain output.</summary>
    private void RenderConsole()
    {
        if (!_consoleDirty) return; _consoleDirty = false;
        var lines = ViewModel.LogText.Replace("\r", "").TrimEnd('\n').Split('\n');
        var inlines = _console.Inlines!; inlines.Clear();
        if (lines.Length == 1 && lines[0].Length == 0) { inlines.Add(ConsoleRun(L("Журнал появится после запуска задачи.", "The log will appear after the task runs."), "ScMuted")); return; }
        var skipped = Math.Max(0, lines.Length - 600);
        if (skipped > 0) inlines.Add(ConsoleRun(L("… ранние строки скрыты (", "… earlier lines hidden (") + skipped + L("), полный журнал — в папке журнала\n", "), full log is in the log folder\n"), "ScMuted"));
        foreach (var line in lines.Skip(skipped))
        {
            var summary = System.Text.RegularExpressions.Regex.Match(line, @" · (?:код|code) (-?\d+) · ");
            var run = line.StartsWith("! ") ? ConsoleRun("✕ " + line[2..], "ScDanger")
                : line.StartsWith("⚠ ") ? ConsoleRun(line, "ScWarning")
                : line.StartsWith('▶') ? ConsoleRun(line, "ScAccentText", FontWeight.SemiBold)
                : summary.Success ? ConsoleRun(line, summary.Groups[1].Value == "0" ? "ScSuccess" : "ScDanger", FontWeight.SemiBold)
                : line.StartsWith(L("Режим:", "Mode:")) ? ConsoleRun(line, "ScMuted")
                : ConsoleRun(line, "ScSoft");
            inlines.Add(run); inlines.Add(new Avalonia.Controls.Documents.LineBreak());
        }
        Dispatcher.UIThread.Post(() => _consoleScroll.ScrollToEnd(), DispatcherPriority.Background);
    }
    private static Avalonia.Controls.Documents.Run ConsoleRun(string text, string resource, FontWeight? weight = null)
    {
        var run = new Avalonia.Controls.Documents.Run(text); Ui.Resource(run, Avalonia.Controls.Documents.TextElement.ForegroundProperty, resource);
        if (weight.HasValue) run.FontWeight = weight.Value; return run;
    }
    private static Expander SectionExpander(string title, Control content)
    {
        var expander = new Expander
        {
            Header = Ui.Text(title, "section", 12.5),
            Content = new Border { Child = content, Padding = new(14, 12) },
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new(0), CornerRadius = new(10), BorderThickness = new(1)
        };
        Ui.Resource(expander, Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, "ScSurface");
        Ui.Resource(expander, Avalonia.Controls.Primitives.TemplatedControl.BorderBrushProperty, "ScLine");
        return expander;
    }
    private void RebuildParameters()
    {
        _fields.Children.Clear();
        if (ViewModel.IsLoading) { _fields.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, MinHeight = 3 }); return; }
        var optional = Ui.Stack(); optional.Spacing = 16;
        foreach (var field in ViewModel.Parameters)
        {
            var control = ParameterEditor(field); if (field.IsPrimary) _fields.Children.Add(control); else optional.Children.Add(control);
        }
        if (optional.Children.Count > 0)
        {
            var expander = SectionExpander(ViewModel.OptionalHeader, optional); expander.Name = "RunOptionalParameters";
            expander.Bind(Expander.IsExpandedProperty, new Binding("ShowOptionalParameters") { Mode = BindingMode.TwoWay }); _fields.Children.Add(expander);
        }
        if (ViewModel.HasNoParameters) _fields.Children.Add(Ui.Text(L("У скрипта нет параметров.", "This script has no parameters."), "muted", 12));
        else if (ViewModel.HasPreparationError) _fields.Children.Add(Ui.Text(L("Не удалось прочитать параметры.", "Could not read the parameters."), "muted", 12));
    }
    private Control ParameterEditor(ScriptParameterViewModel field)
    {
        var label = Ui.Text(field.Label + (field.IsRequired ? " *" : ""), "section", 12.5); label.FontWeight = FontWeight.SemiBold;
        ToolTip.SetTip(label, field.Caption + (field.DefaultTooltip.Length > 0 ? "\n" + field.DefaultTooltip : ""));
        var customize = Ui.Action("", field.ToggleDefault, "ghost"); customize.Name = "ParameterCustomize"; customize.Tag = field.Name;
        customize.FontSize = 11; customize.MinHeight = 26; customize.Padding = new(7, 4); customize.Bind(ContentControl.ContentProperty, new Binding("DefaultActionText")); customize.Bind(IsVisibleProperty, new Binding("HasOptionalDefault"));
        AutomationProperties.SetName(customize, L("Изменить значение: ", "Change value: ") + field.Label);
        var heading = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 }; heading.Children.Add(label); heading.Children.Add(customize.Place(0, 1));
        var body = Ui.Stack(heading); body.DataContext = field; body.Spacing = 9;
        if (!string.IsNullOrWhiteSpace(field.Description)) { var help = Ui.Text(field.Description, "muted", 11); help.LineHeight = 17; body.Children.Add(help); }
        var presetValue = Ui.Bound("DefaultSummary", "soft"); presetValue.FontSize = 12; presetValue.LineHeight = 18;
        var preset = new Border
        {
            Name = "ParameterDefaultSummary", Child = Ui.Stack(Ui.Text(L("По умолчанию", "Default"), "muted", 10), presetValue).Also(s => s.Spacing = 3),
            Padding = new(10, 8), CornerRadius = new(7)
        };
        Ui.Resource(preset, Border.BackgroundProperty, "ScQuiet"); preset.Bind(IsVisibleProperty, new Binding("UseDefault")); body.Children.Add(preset);
        var editors = Ui.Stack(); editors.Name = "ParameterCustomEditors"; editors.Spacing = 9; editors.Bind(IsVisibleProperty, new Binding("IsEditable"));
        var text = Ui.Input(multiline: field.IsMultiline); if (field.IsSecret) text.PasswordChar = '●';
        AutomationProperties.SetName(text, field.Label);
        text.Bind(TextBox.TextProperty, new Binding("Value") { Mode = BindingMode.TwoWay }); text.Bind(IsVisibleProperty, new Binding(field.IsSecret ? "IsSecretEditor" : "IsTextEditor")); editors.Children.Add(text);
        var boolean = new CheckBox { Content = L("Включено", "Enabled") }; boolean.Bind(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("BooleanValue") { Mode = BindingMode.TwoWay }); boolean.Bind(IsVisibleProperty, new Binding("IsBooleanEditor")); editors.Children.Add(boolean);
        var choice = new ComboBox { ItemsSource = field.Choices, HorizontalAlignment = HorizontalAlignment.Stretch }; choice.Bind(ComboBox.SelectedItemProperty, new Binding("Value") { Mode = BindingMode.TwoWay }); choice.Bind(IsVisibleProperty, new Binding("IsChoiceEditor")); editors.Children.Add(choice);
        var role = new ComboBox { ItemsSource = field.PathRoles, ItemTemplate = new FuncDataTemplate<FilterOption<ParameterRole>>((r, _) => Ui.Text(r?.Name ?? "")), SelectedItem = field.PathRoles.FirstOrDefault(r => r.Value == field.Role), HorizontalAlignment = HorizontalAlignment.Stretch };
        role.SelectionChanged += (_, _) => { if (role.SelectedItem is FilterOption<ParameterRole> value) field.Role = value.Value; };
        var inputSettings = SectionExpander(L("Тип ввода", "Input type"), Ui.Stack(Ui.Text(field.Caption, "muted", 10), role)); inputSettings.Bind(IsVisibleProperty, new Binding("CanChooseRole"));
        var browse = Ui.WithIcon(Ui.Button(L("Выбрать путь…", "Choose path…"), () => SafeAsync(() => BrowseAsync(field)), "ghost"), "folderopen"); browse.MinHeight = 32; browse.HorizontalAlignment = HorizontalAlignment.Left;
        browse.Bind(IsVisibleProperty, new Binding("CanBrowse")); editors.Children.Add(browse); editors.Children.Add(inputSettings); body.Children.Add(editors);
        var error = Ui.Bound("ValidationError"); error.FontSize = 11; Ui.Resource(error, TextBlock.ForegroundProperty, "ScDanger"); error.Bind(IsVisibleProperty, new Binding("HasError")); body.Children.Add(error);
        var container = new Border { Name = "RunParameter", Tag = field.Name, Child = body };
        container.Bind(IsEnabledProperty, new Binding("CanEdit") { Source = ViewModel }); return container;
    }
    private async Task BrowseAsync(ScriptParameterViewModel field)
    {
        if (field.Role is ParameterRole.InputDirectory or ParameterRole.OutputDirectory)
        { var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = field.Label }); if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) field.Value = path; }
        else if (field.Role == ParameterRole.OutputFile)
        { var file = await StorageProvider.SaveFilePickerAsync(new() { Title = field.Label }); if (file?.TryGetLocalPath() is { } path) field.Value = path; }
        else
        { var files = await StorageProvider.OpenFilePickerAsync(new() { Title = field.Label }); if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) field.Value = path; }
    }
    /// <summary>
    /// Result layout: status banner with counters, then errors, highlighted messages (success / warning / failure wording),
    /// data tables, a key-value summary for "Ключ: значение" output, remaining messages and produced files.
    /// </summary>
    private void RenderResults()
    {
        var result = ViewModel.Result; var root = Ui.Stack(); root.Spacing = 14;
        _results.IsVisible = result.State != RunState.Idle || !(ViewModel.HasError || ViewModel.ShowPolicyHint || ViewModel.IsLoading);
        if (!_results.IsVisible) return;
        if (!ViewModel.ShowPolicyError) root.Children.Add(Banner(result));
        if (ViewModel.IsRunning) root.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, MinHeight = 3 });
        if (result.Errors.Count > 0 && !ViewModel.ShowPolicyError) root.Children.Add(ErrorsPanel(result));

        // "Сохранено: путь" is already shown as a file card.
        var visible = result.Messages.Where(m => !result.Files.Any(f => f.Path.Equals(m.Text, StringComparison.OrdinalIgnoreCase)
            || m.IsLabeled && Path.GetFileName(m.Text.Trim().Trim('"')).Equals(f.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach (var tone in new[] { MessageTone.Danger, MessageTone.Warning, MessageTone.Success })
            if (visible.Where(m => m.Tone == tone).ToArray() is { Length: > 0 } group) root.Children.Add(HighlightPanel(tone, group));

        foreach (var table in result.Tables) root.Children.Add(TablePanel(table));
        if (visible.Where(m => m.Tone == MessageTone.Neutral && m.IsLabeled).ToArray() is { Length: > 0 } facts) root.Children.Add(FactsPanel(facts));
        if (visible.Where(m => m.Tone == MessageTone.Neutral && !m.IsLabeled).ToArray() is { Length: > 0 } notes) root.Children.Add(NotesPanel(notes));
        if (result.Files.Count > 0) root.Children.Add(FilesPanel(result.Files));
        if (result.HasOmitted) root.Children.Add(Feedback.Callout(Tone.Neutral, "info", Ui.Text(result.OmittedText, "muted", 12), 12));
        _results.Content = root;
    }
    private Control Banner(RunResultPresentation result)
    {
        var (tone, icon) = result.State switch
        {
            RunState.Running => (Tone.Info, "clock"), RunState.Success => (Tone.Success, "ok"), RunState.Warnings => (Tone.Warning, "warning"),
            RunState.Failed => (Tone.Danger, "failed"), RunState.Stopped => (Tone.Neutral, "stopped"), _ => (Tone.Neutral, "play")
        };
        var title = Ui.Text(result.Title, "heading", 18);
        var description = Ui.Text(result.Description, "soft", 12); description.LineHeight = 18;
        var text = Ui.Stack(title, description); text.Spacing = 5;
        var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        if (result.State != RunState.Idle)
        {
            if (result.ReceivedCount > 0) chips.Children.Add(Feedback.Chip(Feedback.Plural(result.ReceivedCount, L("запись", "record"), L("записи", "records"), L("записей", "records")) + L(" в результате", " in the result"), Tone.Info, "grid"));
            else if (result.RecordCount != "—") chips.Children.Add(Feedback.Chip(result.RecordCount + " " + result.RecordLabel, Tone.Info, "grid"));
            if (result.ErrorCount > 0) chips.Children.Add(Feedback.Chip(Feedback.Plural(result.ErrorCount, L("ошибка", "error"), L("ошибки", "errors"), L("ошибок", "errors")), Tone.Danger, "failed"));
            if (result.HasWarnings) chips.Children.Add(Feedback.Chip(Feedback.Plural(int.Parse(result.WarningCount), L("замечание", "warning"), L("замечания", "warnings"), L("замечаний", "warnings")), Tone.Warning, "warning"));
            if (result.Files.Count > 0) chips.Children.Add(Feedback.Chip(Feedback.Plural(result.Files.Count, L("файл", "file"), L("файла", "files"), L("файлов", "files")), Tone.Success, "document"));
            if (result.Messages.Count > 0) chips.Children.Add(Feedback.Chip(Feedback.Plural(result.Messages.Count, L("сообщение", "message"), L("сообщения", "messages"), L("сообщений", "messages")), Tone.Neutral, "comment"));
            if (!ViewModel.IsRunning && ViewModel.LastRun is not null) chips.Children.Add(Feedback.Chip(ViewModel.Elapsed, Tone.Neutral, "clock"));
            if (chips.Children.Count > 0) text.Children.Add(chips.Also(c => c.Margin = new(0, 6, 0, 0)));
        }
        var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        grid.Children.Add(Feedback.Badge(icon, tone, 16)); grid.Children.Add(text.Place(0, 1));
        var keys = Feedback.Keys(tone);
        var banner = new Border { Child = grid, CornerRadius = new(12), Padding = new(16), BorderThickness = new(1) };
        Ui.Resource(banner, Border.BackgroundProperty, result.State == RunState.Idle ? "ScSurface" : keys.Back);
        Ui.Resource(banner, Border.BorderBrushProperty, result.State == RunState.Idle ? "ScBorder" : keys.Line);
        return banner;
    }
    private static Control PanelHeader(string icon, string title, string? count = null, Tone tone = Tone.Neutral)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(Feedback.Icon(icon, tone == Tone.Neutral ? Tone.Info : tone, 16));
        var label = Ui.Text(title, "section", 14); label.FontWeight = FontWeight.SemiBold; row.Children.Add(label.Place(0, 1));
        if (count is not null) row.Children.Add(Ui.Text(count, "muted", 11).Place(0, 2));
        return row;
    }
    private static Control ErrorsPanel(RunResultPresentation result)
    {
        var body = Ui.Stack(Feedback.Toned(L("Ошибки выполнения", "Run errors"), Tone.Danger, 14, FontWeight.SemiBold)); body.Spacing = 10;
        foreach (var error in result.Errors.Take(6))
        {
            var item = Ui.Stack(new SelectableTextBlock { Text = error.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 }); item.Spacing = 4;
            if (error.Details.Length > 0)
            {
                var details = new SelectableTextBlock { Text = error.Details, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 11, Opacity = .85 };
                Ui.Resource(details, TextBlock.ForegroundProperty, "ScMuted"); item.Children.Add(details);
            }
            body.Children.Add(item);
        }
        if (result.ErrorCount > 6) body.Children.Add(Ui.Text(L("Показаны первые 6 из ", "Showing the first 6 of ") + result.ErrorCount + L(". Остальные — в расширенной диагностике.", ". The rest are in the advanced diagnostics."), "muted", 11));
        return Feedback.Callout(Tone.Danger, "bug", body);
    }
    private static Control HighlightPanel(MessageTone tone, IReadOnlyList<ResultMessage> messages)
    {
        var (uiTone, icon) = tone switch { MessageTone.Danger => (Tone.Danger, "failed"), MessageTone.Warning => (Tone.Warning, "warning"), _ => (Tone.Success, "ok") };
        var body = Ui.Stack(); body.Spacing = 6;
        foreach (var message in messages.Take(10))
        {
            var line = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Inlines = new() };
            // "Успех: текст" reads better with the label in the tone colour and the rest as normal text.
            if (message.IsLabeled)
            {
                var label = new Avalonia.Controls.Documents.Run(message.Title + "  ") { FontWeight = FontWeight.SemiBold };
                Ui.Resource(label, Avalonia.Controls.Documents.TextElement.ForegroundProperty, Feedback.Keys(uiTone).Fore); line.Inlines!.Add(label);
            }
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run(message.Text)); body.Children.Add(line);
        }
        if (messages.Count > 10) body.Children.Add(Ui.Text(L("и ещё ", "and ") + (messages.Count - 10) + L("", " more"), "muted", 11));
        return Feedback.Callout(uiTone, icon, body, 14);
    }
    private static Control TablePanel(ResultTable table) => new ResultDataView(table);
    private static Control FactsPanel(IReadOnlyList<ResultMessage> facts)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 18, RowSpacing = 8 };
        var row = 0;
        foreach (var fact in facts.Take(40))
        {
            grid.RowDefinitions.Add(new(GridLength.Auto));
            var key = Ui.Text(fact.Title, "muted", 12); key.MaxWidth = 240; key.VerticalAlignment = VerticalAlignment.Top;
            var value = new SelectableTextBlock { Text = fact.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            grid.Children.Add(key.Place(row, 0)); grid.Children.Add(value.Place(row, 1)); row++;
        }
        var body = Ui.Stack(PanelHeader("list", L("Сводка", "Summary"), facts.Count > 40 ? L("показано 40 из ", "showing 40 of ") + facts.Count : null), grid);
        return Feedback.Panel(body, 16);
    }
    private static Control NotesPanel(IReadOnlyList<ResultMessage> notes)
    {
        var list = Ui.Stack(); list.Spacing = 8;
        foreach (var note in notes.Take(40))
        {
            if (note.Text.Contains('\n'))
            {
                // Multi-line output is usually Format-Table text: keep its alignment.
                var block = new SelectableTextBlock { Text = note.Text, FontFamily = Mono, FontSize = 11.5, TextWrapping = TextWrapping.NoWrap, Margin = new(12, 10) };
                var frame = new Border { Child = new ScrollViewer { Content = block, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, CornerRadius = new(10) };
                Ui.Resource(frame, Border.BackgroundProperty, "ScCodeBackground"); list.Children.Add(frame); continue;
            }
            var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
            var dot = new Border { Width = 5, Height = 5, CornerRadius = new(3), Margin = new(1, 8, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            Ui.Resource(dot, Border.BackgroundProperty, "ScAccentText");
            row.Children.Add(dot); row.Children.Add(new SelectableTextBlock { Text = note.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 }.Place(0, 1));
            list.Children.Add(row);
        }
        if (notes.Count > 40) list.Children.Add(Ui.Text(L("и ещё ", "and ") + (notes.Count - 40) + L(" — в расширенной диагностике", " more — in the advanced diagnostics"), "muted", 11));
        return Feedback.Panel(Ui.Stack(PanelHeader("comment", L("Сообщения задачи", "Task messages"), notes.Count > 1 ? notes.Count.ToString() : null), list), 16);
    }
    private Control FilesPanel(IEnumerable<ResultFile> files)
    {
        var list = Ui.Stack(); list.Spacing = 8;
        foreach (var file in files)
        {
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(Feedback.Badge("document", Tone.Success, 15));
            var name = Ui.Text(file.Name, null, 13); name.FontWeight = FontWeight.SemiBold;
            var folder = Ui.Text(file.Folder, "muted", 11); folder.TextTrimming = TextTrimming.CharacterEllipsis; folder.TextWrapping = TextWrapping.NoWrap;
            row.Children.Add(Ui.Stack(name, folder).Also(s => s.Spacing = 2).Place(0, 1));
            row.Children.Add(Ui.WithIcon(Ui.Button(L("Показать в папке", "Show in folder"), () => SafeAsync(() =>
            {
                var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; info.ArgumentList.Add("/select,"); info.ArgumentList.Add(file.Path); Process.Start(info); return Task.CompletedTask;
            }), "ghost"), "folderopen").Place(0, 2));
            list.Children.Add(row);
        }
        return Feedback.Panel(Ui.Stack(PanelHeader("folder", L("Готовые файлы", "Output files"), null, Tone.Success), list), 16);
    }
}
