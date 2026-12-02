using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using SC.ScriptForge.Services;

namespace SC.ScriptForge;

public sealed partial class MainWindow
{
    private Control SettingsView()
    {
        Control Setting(string title,string detail,Control input)
        {
            var copy=Ui.Stack(Ui.Text(title,"section",12),Ui.Text(detail,"muted",11));copy.Spacing=3;
            var row=new Grid{ColumnDefinitions=new("*,Auto"),ColumnSpacing=16};row.Children.Add(copy);row.Children.Add(input.Place(0,1));return row;
        }
        Control Section(string icon,string title,string detail,params Control[] fields)
        {
            var body=Ui.Stack(Ui.Text(title,"section",13.5),Ui.Text(detail,"muted",11.5));body.Spacing=4;
            foreach(var field in fields){field.Margin=new(0,10,0,0);body.Children.Add(field);}
            var layout=new Grid{ColumnDefinitions=new("26,*"),ColumnSpacing=16};var glyph=Ui.Icon(icon,21);glyph.VerticalAlignment=VerticalAlignment.Top;glyph.Margin=new(0,2,0,0);layout.Children.Add(glyph);layout.Children.Add(body.Place(0,1));var card=Ui.Card(layout);card.Padding=new(16,13);return card;
        }
        var root=new Grid{Name="SettingsPage",ColumnDefinitions=new(_compact?"*,300":"*,380")};
        var page=Ui.Stack(ReferenceUi.Heading(L("Настройки приложения", "App settings"),L("Настройки и безопасность", "Settings and security"),L("Настройте внешний вид, выполнение скриптов и другие параметры", "Configure appearance, script execution and other options")));page.Margin=new(32,30,28,28);page.Spacing=13;
        page.Children[0].Margin=new(0,0,0,10);
        var theme=new ComboBox{Name="SettingsTheme",ItemsSource=new[]{L("Тёмная", "Dark"),L("Светлая (по умолчанию)", "Light (default)")},SelectedIndex=ActualThemeVariant==ThemeVariant.Light?1:0,MinWidth=_compact?125:190};AutomationProperties.SetName(theme,L("Тема интерфейса", "Interface theme"));
        theme.SelectionChanged+=(_,_)=>{_preferences.Theme=theme.SelectedIndex==1?"Light":"Dark";ApplyTheme();SavePreferences();};
        var language=new ComboBox{Name="SettingsLibraryLanguage",ItemsSource=new[]{"Русский", "English"},SelectedIndex=LibraryLocalization.IsEnglish?1:0,MinWidth=_compact?125:190};
        AutomationProperties.SetName(language,"Язык интерфейса / Interface language");
        language.SelectionChanged+=(_,_)=>
        {
            var selected=language.SelectedIndex==1?"en":"ru";if(selected==LibraryLocalization.Language)return;
            _preferences.LibraryLanguage=selected;SavePreferences();
            // Rebuilding the page replaces this ComboBox, so switch after the selection event completes.
            Dispatcher.UIThread.Post(async ()=>{LibraryLocalization.Language=selected;await _library.RefreshAsync();});
        };
        theme.HorizontalAlignment=HorizontalAlignment.Stretch;language.HorizontalAlignment=HorizontalAlignment.Stretch;var appearance=new Grid{ColumnDefinitions=new("*,*"),ColumnSpacing=24};appearance.Children.Add(Ui.Field(L("Тема интерфейса", "Interface theme"),theme));appearance.Children.Add(Ui.Field("Язык интерфейса / Language",language).Place(0,1));
        page.Children.Add(Section("theme",L("Внешний вид", "Appearance"),L("Настройки интерфейса приложения", "Application interface settings"),appearance));
        page.Children.Add(Ui.Text(L("Язык меняет интерфейс, карточки встроенных скриптов и новые отчёты. Уже открытые окна запуска сохраняют прежний язык.","Changes the interface, built-in script cards and new reports. Run windows that are already open keep their language."),"muted",11));
        var motion=new ToggleSwitch{IsChecked=_preferences.ReduceMotion};AutomationProperties.SetName(motion,L("Уменьшить анимацию", "Reduce motion"));motion.IsCheckedChanged+=(_,_)=>{_preferences.ReduceMotion=motion.IsChecked==true;Ui.ReduceMotion=_preferences.ReduceMotion;SavePreferences();};
        page.Children.Add(Section("shield",L("Политика выполнения", "Execution policy"),L("Правила запуска PowerShell-скриптов", "Rules for running PowerShell scripts"),
            PolicyFields()));
        Control PolicyFields()
        {
            var grid=new Grid{ColumnDefinitions=new("*,*"),ColumnSpacing=24};
            grid.Children.Add(Setting(L("Проверка перед запуском", "Pre-run check"),L("Параметры и политика выполнения", "Parameters and execution policy"),Feedback.Chip(L("Включена", "Enabled"),Tone.Success)));
            grid.Children.Add(Setting(L("Уменьшить анимацию", "Reduce motion"),L("Спокойные переходы", "Calmer transitions"),motion).Place(0,1));
            if(_compact){grid.ColumnDefinitions=new("*");grid.RowDefinitions=new("Auto,Auto");grid.RowSpacing=12;grid.Children[1].Place(1,0);}
            return grid;
        }
        page.Children.Add(Section("users",L("Разрешения", "Permissions"),L("Управление системными разрешениями", "Manage system permissions"),
            Setting(L("Уровень привилегий по умолчанию", "Default privilege level"),L("Запуск с правами текущего процесса", "Runs with the rights of the current process"),Ui.Pill(L("Текущий пользователь", "Current user")))));
        page.Children.Add(Section("key",L("Безопасное выполнение", "Safe execution"),L("Контроль команд перед запуском", "Command review before running"),
            Setting(L("Рабочее окружение", "Environment"),L("Системная информация и характеристики компьютера", "System information and computer specifications"),Ui.Action(L("Посмотреть", "View"),()=>Navigate("computer")))));
        page.Children.Add(Section("disk",L("Репозитории скриптов", "Script repositories"),L("Источники скриптов и обновлений", "Script and update sources"),
            Setting(L("Основной репозиторий", "Main repository"),L("Ваша локальная библиотека ScriptForge", "Your local ScriptForge library"),Command(L("Открыть папку", "Open folder"),()=>OpenFolderAsync(_repository.DataRoot))),
            Setting(L("Добавить скрипты", "Add scripts"),L("Импорт файлов PowerShell в библиотеку", "Import PowerShell files into the library"),Command(L("Импортировать…", "Import…"),ImportAsync))));
        page.Children.Add(Section("history",L("Данные и резервные копии", "Data and backups"),L("Версии, история запусков и восстановление", "Versions, run history and recovery"),
            Setting(L("Резервная копия библиотеки", "Library backup"),L("Скрипты и метаданные в ZIP-архиве", "Scripts and metadata in a ZIP archive"),Command(L("Создать копию…", "Create backup…"),BackupAsync)),
            Setting(L("Удалённые скрипты", "Deleted scripts"),L("Восстановление из локальной корзины", "Restore from the local trash"),Ui.Action(L("Открыть корзину", "Open trash"),()=>Navigate("trash")))));
        page.Children.Add(Section("refresh",L("Обновления", "Updates"),L("Новые версии с GitHub без повторной загрузки моделей ИИ", "New versions from GitHub without downloading AI models again"),
            Setting(L($"Версия {AppVersion}", $"Version {AppVersion}"),L("Обновляется только приложение; Data и модели ИИ остаются на месте", "Only the app is updated; Data and AI models stay in place"),Command(L("Проверить обновления", "Check for updates"),CheckUpdatesAsync))));
        page.Children.Add(Section("ai",L("Настройки ИИ-помощника", "AI assistant settings"),L("Параметры интеллектуального помощника", "Intelligent assistant options"),
            Setting(L("Модель помощника", "Assistant model"),_ai.ModelLabel,Command(L("Модель и настройки…", "Model and settings…"),ShowAiSettingsAsync)),
            Ui.Text(_ai.IsExternal?L("Запросы отправляются на настроенный вами сервер модели.", "Requests are sent to the model server you configured."):L("Встроенная модель обрабатывает запросы локально на компьютере.", "The built-in model processes requests locally on this computer."),"muted",11.5)));
        root.Children.Add(Ui.Scroll(page));
        var side=Ui.Stack();side.Spacing=26;
        side.Children.Add(Ui.Text(L("Рабочее пространство", "Workspace"),"section",15));
        var identity=new Grid{ColumnDefinitions=new("48,*"),ColumnSpacing=16};identity.Children.Add(new BrandMark{Width=48,Height=48,CornerRadius=new(13)});
        var identityCopy=Ui.Stack(Ui.Text("Shmonov Studio","section",13.5),Ui.Text("ScriptForge Desktop","muted",12));identityCopy.Spacing=4;identity.Children.Add(identityCopy.Place(0,1));
        var account=Ui.Stack(identity,ReferenceUi.Metadata("computer",L("Платформа", "Platform"),"Windows"),ReferenceUi.Metadata("folder",L("Библиотека", "Library"),L("Локальное хранение", "Local storage")),ReferenceUi.Metadata("refresh",L("Версия", "Version"),AppVersion),Command(L("Открыть данные приложения", "Open app data"),()=>OpenFolderAsync(_repository.DataRoot)));account.Spacing=20;
        var accountCard=Ui.Card(account);Ui.Resource(accountCard,Border.BackgroundProperty,"ScSelected");side.Children.Add(accountCard);
        side.Children.Add(Ui.Text(L("Безопасность", "Security"),"section",15));
        var security=Ui.Card(Ui.Stack(Ui.Row(Ui.Icon("shield",21),Ui.Text(L("Ваши данные под контролем", "Your data stays under your control"),"section",12.5)),Ui.Text(_ai.IsExternal?L("Скрипты хранятся на компьютере. Для ИИ используется сервер, указанный в настройках модели.", "Scripts are stored on this computer. AI uses the server specified in the model settings."):L("Скрипты и история хранятся на вашем компьютере. Встроенный ИИ работает локально.", "Scripts and history are stored on your computer. The built-in AI runs locally."),"muted",12)));Ui.Resource(security,Border.BackgroundProperty,"ScSelected");side.Children.Add(security);
        var checks=Ui.Stack();foreach(var line in new[]{L("Локальное выполнение скриптов", "Local script execution"),L("Проверка синтаксиса по запросу", "Syntax check on demand"),L("История версий при изменении", "Version history on every change"),L("Подтверждение применения правок ИИ", "Confirmation before applying AI edits")}){var icon=Ui.Icon("ok",16);Ui.Resource(icon,Lucide.Avalonia.LucideIcon.ForegroundProperty,"ScSuccess");checks.Children.Add(Ui.Row(icon,Ui.Text(line,"soft",12)));}checks.Spacing=16;side.Children.Add(checks);
        side.Children.Add(ReferenceUi.Line());side.Children.Add(Ui.Text(L("Системная информация", "System information"),"section",15));
        side.Children.Add(Ui.Stack(ReferenceUi.Metadata("computer",L("Версия приложения", "App version"),$"v{AppVersion}"),ReferenceUi.Metadata("disk",L("Скриптов в каталоге", "Scripts in catalog"),_library.Entries.Count.ToString()),ReferenceUi.Metadata("window",L("Платформа", "Platform"),Environment.OSVersion.VersionString),ReferenceUi.Metadata("cpu",L("Архитектура", "Architecture"),System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString())));
        side.Children.Add(Ui.WithIcon(Command(L("Журнал приложения", "Application log"),()=>OpenFolderAsync(Path.GetDirectoryName(_log.Path)!)),"document"));
        root.Children.Add(ReferenceUi.Side(Ui.Scroll(side),24).Place(0,1));return root;
    }
}
