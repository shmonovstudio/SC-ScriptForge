using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SC.ScriptForge.Services;
using SC.ScriptForge.ViewModels;
using ShmonovStudio.AI;

namespace SC.ScriptForge;

/// <summary>
/// Настройки SC AI: источник модели (встроенная GGUF или свой сервер) и производительность.
/// Производительность задаётся ползунками в пределах возможностей ПК, а не числами.
/// </summary>
public static class AiSettingsWindow
{
    private sealed record Preset(string Name, string Endpoint, string Hint);
    private static readonly Preset[] Presets =
    [
        new("Ollama","http://127.0.0.1:11434/v1","ollama pull qwen2.5-coder:7b"),
        new("LM Studio","http://127.0.0.1:1234/v1","Developer → Start Server"),
        new("llama.cpp","http://127.0.0.1:8080/v1","llama-server -m model.gguf"),
        new("Jan","http://127.0.0.1:1337/v1","Settings → Local API Server")
    ];

    public static async Task ShowAsync(Window owner,AiAssistantViewModel model,AiSettingsStore store)
    {
        if (model.IsBusy) { await Dialogs.MessageAsync(owner,L("ИИ занят", "AI is busy"),L("Остановите генерацию перед изменением модели.", "Stop generation before changing the model.")); return; }
        var window = Dialogs.Window(L("Модель SC AI", "SC AI model"),840,800); window.MinWidth = 600; window.DataContext = model;
        var options = model.Options; var hardware = AiAssistantViewModel.Hardware;
        var external = options.IsExternal; var updating = false;
        var status = Ui.Text(L("Выберите модель и папку, затем нажмите «Скачать и подключить».", "Choose a model and a folder, then click “Download and connect”."),"muted",12);
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, IsVisible = false };
        CancellationTokenSource? installation = null; var closeRequested = false; Action modelChanged = () => { };
        Func<AiRuntimeOptions> readOptions = () => options;
        Action<bool> lockPerformance = _ => { };
        status.Name = "AiInstallStatus"; progress.Name = "AiInstallProgress";

        // ── Текущее состояние ──────────────────────────────────────────────
        var currentName = Ui.Bound(nameof(model.ModelLabel),"section"); currentName.FontSize = 15;
        var currentState = Ui.Bound(nameof(model.RuntimeLabel),"muted"); currentState.FontSize = 11;
        var unload = Ui.Button(L("Освободить память", "Free memory"),model.UnloadAsync,"ghost"); unload.Bind(Control.IsEnabledProperty,new Binding(nameof(model.IsModelLoaded)));
        var currentText = Ui.Stack(Ui.Text(L("Текущая модель", "Current model"),"muted",12),currentName,currentState); currentText.Spacing = 6;
        var currentContent = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 14 };
        currentContent.Children.Add(Ui.IconBadge("brain",18)); currentContent.Children.Add(currentText.Place(0,1)); currentContent.Children.Add(unload.Place(0,2));
        var currentCard = Ui.Card(currentContent);
        currentCard.Bind(Control.IsVisibleProperty,new Binding(nameof(model.HasModel)));

        // ── Источник ───────────────────────────────────────────────────────
        Button SourceCard(string icon,string title,string detail)
        {
            var content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
            var text = Ui.Stack(Ui.Text(title,"section",14),Ui.Text(detail,"muted",12)); text.Spacing = 4;
            content.Children.Add(Ui.IconBadge(icon,17)); content.Children.Add(text.Place(0,1));
            var button = Ui.Action(title,() => { },"sourceCard"); button.Content = content; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch; return button;
        }
        var builtinCard = SourceCard("cpu",L("Локальный ИИ", "Local AI"),L("Скачайте модель здесь. После установки работает без интернета, на CPU или видеокарте.", "Download a model here. After installation it works offline, on the CPU or a graphics card.")); builtinCard.Name = "AiSourceBuiltin";
        var externalCard = SourceCard("server",L("Своя ИИ на сервере", "Your own AI server"),L("Ollama, LM Studio, llama.cpp server, Jan — подключите модель мощнее.", "Ollama, LM Studio, llama.cpp server, Jan — connect a more powerful model.")); externalCard.Name = "AiSourceExternal";
        var sources = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 12 }; sources.Children.Add(builtinCard); sources.Children.Add(externalCard.Place(0,1));

        // ── Встроенная модель ──────────────────────────────────────────────
        var path = Ui.Input(options.ModelPath,L("Путь к файлу .gguf", "Path to the .gguf file")); path.Name = "AiModelPath";
        var runtime = Ui.Input(options.RuntimePath,L("Путь к llama-server.exe", "Path to llama-server.exe"));
        var modelInfo = Ui.Text("","muted",11);
        long ModelBytes() { try { return File.Exists(path.Text) ? new FileInfo(path.Text!).Length : AiHardwareProfile.DefaultModelBytes; } catch (IOException) { return AiHardwareProfile.DefaultModelBytes; } }
        async Task DescribeModel()
        {
            var file = path.Text?.Trim() ?? "";
            if (!File.Exists(file)) { modelInfo.Text = L("Файл модели не выбран. Скачайте Qwen ниже или выберите свой GGUF.", "No model file selected. Download Qwen below or choose your own GGUF."); return; }
            try
            {
                var metadata = await Task.Run(() => GgufMetadata.Read(file));
                var fits = hardware.CanRun(metadata.Bytes);
                modelInfo.Text = $"{metadata.Name} · {metadata.Architecture} · {AiHardwareProfile.FormatBytes(metadata.Bytes)}"
                    + (metadata.Verified ? L(" · проверенная архитектура", " · verified architecture") : L(" · архитектура не проверялась, но llama.cpp её может поддерживать", " · architecture not verified, but llama.cpp may support it"))
                    + (fits ? "" : L(" · ⚠ может не хватить памяти этого ПК", " · ⚠ this PC may not have enough memory"));
            }
            catch (Exception e) { modelInfo.Text = "⚠ " + e.Message; }
        }
        Grid PathRow(TextBox input,Button button) { var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 }; row.Children.Add(input); row.Children.Add(button.Place(0,1)); return row; }
        var chooseModel = Ui.Button(L("Выбрать…", "Choose…"),async () =>
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new() { Title = L("Модель в формате GGUF", "Model in GGUF format"), FileTypeFilter = [new("GGUF") { Patterns = ["*.gguf"] }] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { } selected) return;
            path.Text = selected; await DescribeModel(); modelChanged();
        });
        var chooseRuntime = Ui.Button(L("Выбрать…", "Choose…"),async () =>
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new() { Title = L("llama-server.exe с DLL той же сборки", "llama-server.exe with DLLs from the same build"), FileTypeFilter = [new("llama.cpp") { Patterns = ["llama-server.exe"] }] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } selected) runtime.Text = selected;
        });
        var folder = Ui.Input(store.InstallationFolder); folder.Name = "AiInstallFolder";
        var chooseFolder = Ui.Button(L("Выбрать…", "Choose…"),async () => { var folders = await window.StorageProvider.OpenFolderPickerAsync(new() { Title = L("Папка для движка и моделей", "Folder for the engine and models") }); if (folders.FirstOrDefault()?.TryGetLocalPath() is { } selected) folder.Text = selected; });
        var modelChoice = new ComboBox { Name = "AiInstallModel", ItemsSource = AiCatalog.Models.Select(m => m.Name).ToArray(), HorizontalAlignment = HorizontalAlignment.Stretch };
        modelChoice.SelectedIndex = options.ModelPath.Contains("9B",StringComparison.OrdinalIgnoreCase) ? 2 : options.ModelPath.Contains("2B",StringComparison.OrdinalIgnoreCase) || hardware.MemoryGigabytes < 12 ? 0 : 1;
        var compute = new ComboBox { Name = "AiComputeBackend", ItemsSource = new[] { L("Процессор · CPU", "Processor · CPU"), L("Видеокарта · GPU (Vulkan)", "Graphics card · GPU (Vulkan)") }, SelectedIndex = (int)options.ComputeBackend, HorizontalAlignment = HorizontalAlignment.Stretch };
        var choiceDescription = Ui.Text("","soft",12); var requirements = Ui.Text("","muted",11); var computeHint = Ui.Text("","muted",11);
        void DescribeChoice()
        {
            var selected = AiCatalog.Models[Math.Clamp(modelChoice.SelectedIndex,0,AiCatalog.Models.Count - 1)];
            choiceDescription.Text = selected.Description;
            requirements.Text = L($"Модель: {AiHardwareProfile.FormatBytes(selected.Bytes)} · рекомендуется ОЗУ от {selected.RecommendedRamGb} ГБ", $"Model: {AiHardwareProfile.FormatBytes(selected.Bytes)} · {selected.RecommendedRamGb} GB of RAM or more recommended")
                + (compute.SelectedIndex == 1 ? L($" и видеопамять от {selected.RecommendedVramGb} ГБ.", $" and {selected.RecommendedVramGb} GB of video memory or more.") : L(". Видеокарта не требуется.", ". No graphics card required."))
                + (hardware.MemoryGigabytes > 0 && hardware.MemoryGigabytes < selected.RecommendedRamGb - 0.5 ? L(" У этого ПК меньше рекомендуемой ОЗУ — лучше выбрать модель легче.", " This PC has less RAM than recommended — a lighter model is a better choice.") : "")
                + L(" Требования ориентировочные, для диалога 4–8 тыс. токенов.", " Requirements are approximate, for a 4–8K token conversation.");
            computeHint.Text = compute.SelectedIndex == 1
                ? L("NVIDIA / AMD / Intel с поддержкой Vulkan и актуальным драйвером. Движок скачивается автоматически; используется первая Vulkan-видеокарта. При нехватке видеопамяти выберите модель легче или CPU.", "NVIDIA / AMD / Intel with Vulkan support and an up-to-date driver. The engine is downloaded automatically; the first Vulkan graphics card is used. If video memory runs short, choose a lighter model or the CPU.")
                : L("Windows 10/11 x64, современный процессор. Для слабого ПК начните с 2B; для 9B рекомендуется GPU.", "Windows 10/11 x64, a modern processor. On a low-end PC start with 2B; a GPU is recommended for 9B.");
        }
        modelChoice.SelectionChanged += (_,_) => DescribeChoice(); compute.SelectionChanged += (_,_) => DescribeChoice(); DescribeChoice();
        var install = new Button(); Button? save = null;
        var cancelInstall = Ui.Action(L("Остановить · сохранить для докачивания", "Stop · keep for resuming"),() => installation?.Cancel(),"ghost"); cancelInstall.IsVisible = false; cancelInstall.Name = "AiCancelInstall";
        async Task Install()
        {
            if (installation is not null) return;
            var selected = AiCatalog.Models[Math.Clamp(modelChoice.SelectedIndex,0,AiCatalog.Models.Count - 1)];
            var backend = compute.SelectedIndex == 1 ? AiComputeBackend.Vulkan : AiComputeBackend.Cpu;
            installation = new(); var cancellation = installation; progress.IsVisible = true; progress.Value = 0; cancelInstall.IsVisible = true;
            var filesReady = false;
            var locked = new Control[] { chooseModel,chooseRuntime,chooseFolder,save!,install,modelChoice,compute,runtime,path,folder,builtinCard,externalCard,unload };
            foreach (var control in locked) control.IsEnabled = false;
            lockPerformance(true);
            try
            {
                store.RememberInstallationFolder(folder.Text ?? "");
                await model.UnloadAsync();
                status.Text = L("Готовим установку…", "Preparing installation…");
                var updates = new Progress<AiInstallProgress>(value =>
                {
                    if (filesReady || installation != cancellation) return;
                    status.Text = value.Stage + $" · {value.Percent:0}%" + (value.TotalBytes > 0 ? L($" · {AiHardwareProfile.FormatBytes(value.DownloadedBytes)} из {AiHardwareProfile.FormatBytes(value.TotalBytes)}", $" · {AiHardwareProfile.FormatBytes(value.DownloadedBytes)} of {AiHardwareProfile.FormatBytes(value.TotalBytes)}") : "");
                    progress.Value = value.Percent;
                });
                var result = await new AiInstaller().InstallAsync(folder.Text ?? store.InstallationFolder,selected,backend,updates,cancellation.Token);
                filesReady = true;
                runtime.Text = result.RuntimePath; path.Text = result.ModelPath; await DescribeModel(); modelChanged();
                status.Text = L("Проверяем запуск модели · ", "Checking that the model starts · ") + result.ComputeLabel + L("… Первый запуск может занять несколько минут.", "… The first start may take a few minutes.");
                progress.IsIndeterminate = true;
                var ready = readOptions() with { Provider = AiRuntimeOptions.BuiltinProvider, InstallationDirectory = result.InstallationDirectory };
                await model.ActivateInstalledAsync(ready,cancellation.Token);
                options = ready;
                status.Text = L("Готово · ", "Done · ") + selected.Name + " · " + ready.ComputeLabel + L(". Модель подключена, настройки сохранены. Закройте окно и задайте вопрос.", ". The model is connected and settings are saved. Close the window and ask a question.");
            }
            catch (OperationCanceledException) { status.Text = L("Остановлено. Скачанные данные сохранены. Выберите ту же модель и папку и нажмите «Скачать и подключить», чтобы продолжить.", "Stopped. Downloaded data is kept. Choose the same model and folder and click “Download and connect” to continue."); }
            catch (Exception e) { status.Text = e.Message + (filesReady ? L(" Файлы сохранены. Настройки прежней модели оставлены; выберите CPU или модель легче и повторите подключение.", " Files are kept. The previous model settings were left as is; choose CPU or a lighter model and connect again.") : L(" После обрыва повторите скачивание с той же моделью и папкой — сохранённая часть будет использована.", " After a connection drop, download again with the same model and folder — the saved part will be reused.")); }
            finally
            {
                installation = null; cancellation.Dispose(); progress.IsVisible = false; progress.IsIndeterminate = false; cancelInstall.IsVisible = false;
                foreach (var control in locked) control.IsEnabled = true;
                unload.ClearValue(Control.IsEnabledProperty); unload.Bind(Control.IsEnabledProperty,new Binding(nameof(model.IsModelLoaded)));
                lockPerformance(false);
                if (closeRequested) window.Close();
            }
        }
        install = Ui.Button(L("Скачать и подключить", "Download and connect"),Install,"primary"); install.Name = "AiDownloadInstall";
        var installBody = Ui.Stack(Ui.Field(L("Модель · три варианта", "Model · three options"),modelChoice),choiceDescription,requirements,Ui.Field(L("Где выполнять вычисления", "Where to compute"),compute),computeHint,Ui.Field(L("Куда скачать движок и модель", "Where to download the engine and model"),PathRow(folder,chooseFolder)),
            Ui.Text(L("Скачивание с GitHub и Hugging Face. Размер и SHA256 проверяются. После обрыва или остановки загрузка продолжается с сохранённого места. Готовые файлы используются повторно.", "Downloads from GitHub and Hugging Face. Size and SHA256 are verified. After an interruption or stop, the download resumes from where it left off. Existing files are reused."),"muted",11)); installBody.Margin = new(16);
        var installer = new Expander { Header = L("Скачать и подключить локальный ИИ", "Download and connect local AI"), Content = installBody, IsExpanded = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var engineBody = Ui.Stack(Ui.Field("llama-server.exe",PathRow(runtime,chooseRuntime)),Ui.Text(L("Обычно менять не нужно — движок ставится вместе с моделью.", "Usually no need to change — the engine is installed together with the model."),"muted",11)); engineBody.Margin = new(16);
        var engine = new Expander { Header = L("Движок llama.cpp", "llama.cpp engine"), Content = engineBody, HorizontalAlignment = HorizontalAlignment.Stretch };
        var manualBody = Ui.Stack(Ui.Field(L("Файл модели (GGUF)", "Model file (GGUF)"),PathRow(path,chooseModel)),modelInfo,engine); manualBody.Margin = new(16);
        var manual = new Expander { Header = L("Своя модель GGUF и движок", "Your own GGUF model and engine"), Content = manualBody, HorizontalAlignment = HorizontalAlignment.Stretch };
        var builtinPanel = Ui.Stack(installer,manual); builtinPanel.Spacing = 12;

        // ── Внешний сервер ─────────────────────────────────────────────────
        var endpoint = Ui.Input(options.Endpoint,"http://127.0.0.1:11434/v1"); endpoint.Name = "AiEndpoint";
        var externalModel = Ui.Input(options.ExternalModel,L("Например: qwen2.5-coder:14b", "For example: qwen2.5-coder:14b")); externalModel.Name = "AiExternalModel";
        var apiKey = Ui.Input(options.ApiKey,L("Не требуется для Ollama и LM Studio", "Not required for Ollama and LM Studio")); apiKey.PasswordChar = '•';
        var presetHint = Ui.Text("","muted",11); presetHint.IsVisible = false;
        var presets = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var preset in Presets)
        {
            var button = Ui.Action(preset.Name,() => { endpoint.Text = preset.Endpoint; presetHint.Text = L("Запустите ", "Start ") + preset.Name + ": " + preset.Hint; presetHint.IsVisible = true; },"chip"); button.Margin = new(0,0,6,6); presets.Children.Add(button);
        }
        var models = new ListBox { MaxHeight = 160, IsVisible = false, Classes = { "catalog" } };
        models.SelectionChanged += (_,_) => { if (models.SelectedItem is string selected) externalModel.Text = selected; };
        var remoteWarning = Ui.Text("","muted",11);
        void CheckRemote() => remoteWarning.Text = OpenAiCompatibleRuntime.IsLocal(endpoint.Text ?? "") ? L("🔒 Локальный адрес — код скриптов не покидает вашу сеть.", "🔒 Local address — script code does not leave your network.") : L("⚠ Адрес не локальный: код и вопросы будут отправляться на этот сервер.", "⚠ The address is not local: code and questions will be sent to this server.");
        endpoint.TextChanged += (_,_) => CheckRemote(); CheckRemote();
        var discover = Ui.Button(L("Найти модели", "Find models"),async () =>
        {
            status.Text = L("Подключаемся к серверу…", "Connecting to the server…");
            try
            {
                var found = await OpenAiCompatibleRuntime.ListModelsAsync(endpoint.Text ?? "",apiKey.Text ?? "");
                models.ItemsSource = found; models.IsVisible = found.Count > 0;
                if (found.Count > 0 && string.IsNullOrWhiteSpace(externalModel.Text)) externalModel.Text = found[0];
                status.Text = found.Count > 0 ? L($"Сервер доступен · моделей: {found.Count}. Выберите модель из списка.", $"Server available · models: {found.Count}. Choose a model from the list.") : L("Сервер доступен, но моделей нет. Загрузите модель в Ollama / LM Studio.", "The server is available but has no models. Load a model in Ollama / LM Studio.");
            }
            catch (Exception e) { models.IsVisible = false; status.Text = e.Message; }
        });
        discover.Content = Ui.Row(Ui.Icon("refresh",14),Ui.Text(L("Найти модели", "Find models"))); discover.Name = "AiDiscoverModels";
        var externalPanel = Ui.Stack(Ui.Text(L("Готовые адреса", "Presets"),"muted",11),presets,presetHint,Ui.Field(L("Адрес сервера (OpenAI API)", "Server address (OpenAI API)"),endpoint),remoteWarning,
            Ui.Field(L("Модель", "Model"),PathRow(externalModel,discover)),models,Ui.Field(L("Ключ доступа", "Access key"),apiKey),
            Ui.Text(L("SC AI не устанавливает и не запускает сервер — модель и её память под управлением выбранной программы.", "SC AI does not install or start the server — the model and its memory are managed by the chosen program."),"muted",11)); externalPanel.Spacing = 10;

        // ── Производительность ─────────────────────────────────────────────
        var machine = Ui.Text(L($"Ваш ПК: {hardware.LogicalCores} потоков CPU · {hardware.MemoryGigabytes:0.#} ГБ оперативной памяти", $"Your PC: {hardware.LogicalCores} CPU threads · {hardware.MemoryGigabytes:0.#} GB of RAM"),"soft",12);
        Slider StepSlider(int maximum,string name) => new() { Name = name, Minimum = 0, Maximum = Math.Max(1,maximum), TickFrequency = 1, IsSnapToTickEnabled = true, TickPlacement = TickPlacement.BottomRight, HorizontalAlignment = HorizontalAlignment.Stretch };
        Control Scale(Slider slider,string minimum,string maximum,TextBlock value,string title,string icon)
        {
            var ends = new Grid { ColumnDefinitions = new("*,*") }; var left = Ui.Text(minimum,"muted",10); var right = Ui.Text(maximum,"muted",10); right.HorizontalAlignment = HorizontalAlignment.Right; ends.Children.Add(left); ends.Children.Add(right.Place(0,1));
            var head = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 }; head.Children.Add(Ui.Icon(icon,15)); head.Children.Add(Ui.Text(title,"section",13).Place(0,1)); head.Children.Add(value.Place(0,2));
            value.HorizontalAlignment = HorizontalAlignment.Right; value.TextAlignment = TextAlignment.Right;
            var stack = Ui.Stack(head,slider,ends); stack.Spacing = 2; return stack;
        }
        var profile = StepSlider(2,"AiProfile"); var profileValue = Ui.Text("","accent",12); profileValue.FontWeight = FontWeight.Medium;
        var profileDetail = Ui.Text("","muted",11);
        var contextSlider = StepSlider(0,"AiContextSlider"); var contextValue = Ui.Text("","soft",11);
        var threadSlider = new Slider { Name = "AiThreadsSlider", Minimum = 1, Maximum = hardware.MaxThreads, TickFrequency = 1, IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch }; var threadValue = Ui.Text("","soft",11);
        var outputSlider = StepSlider(AiHardwareProfile.OutputSteps.Count - 1,"AiOutputSlider"); var outputValue = Ui.Text("","soft",11);
        IReadOnlyList<int> contextSteps = [];
        int Context() => contextSteps.Count == 0 ? 4096 : contextSteps[Math.Clamp((int)Math.Round(contextSlider.Value),0,contextSteps.Count - 1)];
        int Output() => AiHardwareProfile.OutputSteps[Math.Clamp((int)Math.Round(outputSlider.Value),0,AiHardwareProfile.OutputSteps.Count - 1)];
        void SetContext(int value) => contextSlider.Value = Math.Max(0,contextSteps.Select((s,i) => (s,i)).Where(x => x.s <= value).Select(x => x.i).DefaultIfEmpty(0).Max());
        void SetOutput(int value) => outputSlider.Value = Math.Max(0,AiHardwareProfile.OutputSteps.Select((s,i) => (s,i)).Where(x => x.s <= value).Select(x => x.i).DefaultIfEmpty(0).Max());
        void Describe()
        {
            var bytes = ModelBytes(); var context = Context(); var output = Output(); var threads = (int)threadSlider.Value;
            var memory = AiHardwareProfile.EstimateMemory(bytes,context); var heavy = hardware.MemoryBytes > 0 && memory > hardware.MemoryBytes * 0.7;
            contextValue.Text = L($"≈ {context / 12} строк кода · ОЗУ ≈ {AiHardwareProfile.FormatBytes(memory)}", $"≈ {context / 12} lines of code · RAM ≈ {AiHardwareProfile.FormatBytes(memory)}") + (heavy ? " ⚠" : "");
            threadValue.Text = L($"{threads} из {hardware.MaxThreads}", $"{threads} of {hardware.MaxThreads}");
            outputValue.Text = external ? L($"до ≈ {output / 12} строк", $"up to ≈ {output / 12} lines") : output > context / 2 ? L("больше половины памяти — уменьшится", "more than half of memory — will be reduced") : L($"до ≈ {output / 12} строк", $"up to ≈ {output / 12} lines");
        }
        void ApplyProfile()
        {
            var level = (AiPerformanceLevel)(int)Math.Round(profile.Value);
            var preset = hardware.Apply(new AiRuntimeOptions(),level,ModelBytes());
            updating = true; SetContext(preset.ContextTokens); threadSlider.Value = preset.Threads; SetOutput(preset.MaximumOutputTokens); updating = false;
            profileValue.Text = level switch { AiPerformanceLevel.Economy => L("Экономно", "Economy"), AiPerformanceLevel.Balanced => L("Сбалансированно", "Balanced"), _ => L("Максимум", "Maximum") };
            profileDetail.Text = level switch
            {
                AiPerformanceLevel.Economy => L("Меньше памяти и нагрузки на процессор. Подходит для коротких вопросов и небольших скриптов.", "Less memory and CPU load. Suitable for short questions and small scripts."),
                AiPerformanceLevel.Balanced => L("Оптимально для этого ПК: хватает на большие скрипты, компьютер остаётся отзывчивым.", "Optimal for this PC: enough for large scripts while the computer stays responsive."),
                _ => L("Самые длинные скрипты и ответы. Модель займёт больше памяти, остальные программы могут притормаживать.", "The longest scripts and answers. The model takes more memory; other programs may slow down.")
            } + (level == hardware.Recommended(ModelBytes()) ? L("  ·  Рекомендуется", "  ·  Recommended") : "");
            Describe();
        }
        void Recalculate(bool keepProfile)
        {
            var maximum = hardware.MaxContext(ModelBytes()); var current = Context();
            contextSteps = AiHardwareProfile.ContextSteps.Where(s => s <= maximum).ToArray();
            updating = true; contextSlider.Maximum = Math.Max(1,contextSteps.Count - 1); SetContext(contextSteps.Count > 0 && current > 0 ? current : 4096); updating = false;
            if (keepProfile) ApplyProfile(); else Describe();
        }
        profile.ValueChanged += (_,_) => { if (!updating) ApplyProfile(); };
        foreach (var slider in new[] { contextSlider,threadSlider,outputSlider })
            slider.ValueChanged += (_,_) => { if (updating) return; profileValue.Text = L("Своя настройка", "Custom"); profileDetail.Text = L("Значения подобраны вручную. Передвиньте общий ползунок, чтобы вернуться к готовому профилю.", "Values were set manually. Move the main slider to return to a preset profile."); Describe(); };
        var profileEnds = new Grid { ColumnDefinitions = new("*,*,*") };
        foreach (var (label,index) in new[] { (L("Экономно", "Economy"),0),(L("Баланс", "Balance"),1),(L("Максимум", "Maximum"),2) })
        {
            var text = Ui.Text(label,"muted",10); text.HorizontalAlignment = index switch { 0 => HorizontalAlignment.Left, 1 => HorizontalAlignment.Center, _ => HorizontalAlignment.Right }; profileEnds.Children.Add(text.Place(0,index));
        }
        var profileHead = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 }; profileHead.Children.Add(Ui.Icon("speed",16)); profileHead.Children.Add(Ui.Text(L("Режим работы", "Mode"),"section",14).Place(0,1)); profileHead.Children.Add(profileValue.Place(0,2));
        var profileBlock = Ui.Stack(profileHead,profile,profileEnds,profileDetail); profileBlock.Spacing = 4;
        var contextScale = Scale(contextSlider,L("Короче", "Shorter"),L("Длиннее", "Longer"),contextValue,L("Память диалога", "Conversation memory"),"memory");
        var threadScale = Scale(threadSlider,L("Тише", "Quieter"),L("Быстрее", "Faster"),threadValue,L("Ядра процессора", "CPU cores"),"cpu");
        var outputScale = Scale(outputSlider,L("Кратко", "Brief"),L("Подробно", "Detailed"),outputValue,L("Длина ответа", "Response length"),"document");
        var fineBody = Ui.Stack(contextScale,threadScale,outputScale,Ui.Text(L("Память диалога включает ваш скрипт, вопрос и ответ. Пределы ползунков рассчитаны по объёму ОЗУ и числу ядер этого ПК.", "Conversation memory includes your script, question and answer. Slider limits are based on this PC's RAM and core count."),"muted",11)); fineBody.Spacing = 16; fineBody.Margin = new(16);
        var fine = new Expander { Header = L("Тонкая настройка", "Fine-tuning"), Content = fineBody, HorizontalAlignment = HorizontalAlignment.Stretch };
        var performanceBody = Ui.Stack(machine,profileBlock,fine); performanceBody.Spacing = 14;
        var performance = new Border { Child = performanceBody, Padding = new(18), Classes = { "libraryPane" } };
        lockPerformance = value => performance.IsEnabled = !value;

        modelChanged = () => Recalculate(keepProfile: true);
        // Начальные значения: текущие настройки пользователя внутри пределов ПК.
        Recalculate(keepProfile: false);
        updating = true;
        profile.Value = (int)hardware.Recommended(ModelBytes());
        SetContext(options.ContextTokens); threadSlider.Value = Math.Clamp(options.Threads,1,hardware.MaxThreads); SetOutput(options.MaximumOutputTokens);
        updating = false;
        var matches = Enumerable.Range(0,3).FirstOrDefault(i => hardware.Apply(new(),(AiPerformanceLevel)i,ModelBytes()) is var p && p.ContextTokens == Context() && p.Threads == (int)threadSlider.Value && p.MaximumOutputTokens == Output(),-1);
        if (matches >= 0) { updating = true; profile.Value = matches; updating = false; ApplyProfile(); }
        else { profileValue.Text = L("Своя настройка", "Custom"); profileDetail.Text = L("Сохранены ваши значения. Передвиньте ползунок, чтобы выбрать готовый режим.", "Your values are saved. Move the slider to choose a preset mode."); Describe(); }
        _ = DescribeModel();

        // ── Переключение источника ─────────────────────────────────────────
        var sourceBody = new ContentControl();
        void Source(bool value)
        {
            external = value; builtinCard.Classes.Set("active",!value); externalCard.Classes.Set("active",value);
            sourceBody.Content = value ? externalPanel : builtinPanel;
            install.IsVisible = !value;
            contextScale.IsVisible = threadScale.IsVisible = !value; machine.IsVisible = !value;
            profileBlock.IsVisible = !value; fine.IsExpanded = value || fine.IsExpanded; fine.Header = value ? L("Длина ответа", "Response length") : L("Тонкая настройка", "Fine-tuning");
            Describe();
        }
        builtinCard.Click += (_,_) => Source(false); externalCard.Click += (_,_) => Source(true); Source(external);

        readOptions = () =>
        {
            var context = Context(); var output = external ? Output() : Math.Min(Output(),AiHardwareProfile.MaxOutput(context));
            return options with
            {
                Provider = external ? AiRuntimeOptions.ExternalProvider : AiRuntimeOptions.BuiltinProvider,
                RuntimePath = runtime.Text?.Trim() ?? "", ModelPath = path.Text?.Trim() ?? "",
                ComputeBackend = compute.SelectedIndex == 1 ? AiComputeBackend.Vulkan : AiComputeBackend.Cpu,
                Endpoint = endpoint.Text?.Trim() ?? "", ExternalModel = externalModel.Text?.Trim() ?? "", ApiKey = apiKey.Text?.Trim() ?? "",
                ContextTokens = context, Threads = (int)threadSlider.Value, MaximumOutputTokens = output
            };
        };
        save = Ui.Action(L("Сохранить", "Save"),() =>
        {
            try
            {
                var chosen = readOptions();
                if (chosen != model.Options) model.SaveOptions(chosen);
                window.Close();
            }
            catch (Exception e) { status.Text = e.Message; }
        },"primary");
        save.Name = "AiSettingsSave";

        Control Section(string title,Control content) { var stack = Ui.Stack(Ui.Text(title,"section",15),content); stack.Spacing = 10; return stack; }
        var body = Ui.Stack(Ui.Text(L("Модель SC AI", "SC AI model"),"heading",26),Ui.Text(L("Выберите, где работает ИИ, и сколько ресурсов ему можно взять.", "Choose where the AI runs and how many resources it may use."),"muted",12),currentCard,
            Section(L("Источник", "Source"),Ui.Stack(sources,sourceBody)),Section(L("Производительность", "Performance"),performance)); body.Spacing = 18;
        var footer = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        install.HorizontalAlignment = HorizontalAlignment.Left; footer.Children.Add(install);
        footer.Children.Add(Ui.Row(Ui.Action(L("Закрыть", "Close"),() => window.Close(),"ghost"),save).Place(0,1));
        var feedback = Ui.Stack(status,progress,cancelInstall); feedback.Spacing = 6;
        var root = new Grid { RowDefinitions = new("*,Auto,Auto"), Margin = new(24), RowSpacing = 12 }; root.Children.Add(Ui.Scroll(body)); root.Children.Add(feedback.Place(1,0)); root.Children.Add(footer.Place(2,0)); window.Content = root;
        window.Closing += (_,e) => { if (installation is not null) { e.Cancel = true; closeRequested = true; installation.Cancel(); } };
        await window.ShowDialog(owner);
    }
}
