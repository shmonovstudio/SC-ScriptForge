using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using SC.ScriptForge.ViewModels;

namespace SC.ScriptForge;

public sealed partial class AiAssistantView
{
    private static Control ContextSidebar(Window owner,AiAssistantViewModel model,Button modelButton,TextBox query)
    {
        var root=Ui.Stack();root.Spacing=14;root.Children.Add(ReferenceUi.SmallTitle(L("Контекст и среда", "Context and environment")));
        var environment=Ui.Stack(Ui.Row(Ui.IconBadge("computer",17),Ui.Text(L("Целевое окружение", "Target environment"),"section",12.5)),
            ReferenceUi.Metadata("computer",L("Компьютер", "Computer"),Environment.MachineName),ReferenceUi.Metadata("terminal",L("Профиль", "Profile"),"PowerShell · Windows"),ReferenceUi.Metadata("shield",L("Права", "Rights"),L("Текущий пользователь", "Current user")));environment.Spacing=17;
        var context=Ui.Bound(nameof(model.ContextStatus),"muted");context.FontSize=10.5;
        var contextButton=Ui.Button(L("Прикрепить скрипт", "Attach script"),()=>AiContextWindow.ShowAsync(owner,model));contextButton.Content=Ui.Row(Ui.Icon("attach",14),Ui.Text(L("Выбрать скрипт", "Choose script"),size:11.5));
        environment.Children.Add(Feedback.Chip(L("Локальное окружение", "Local environment"),Tone.Success));root.Children.Add(Ui.Card(environment));root.Children.Add(ReferenceUi.SmallTitle(L("Полезные запросы", "Useful requests")));
        foreach(var (icon,title,description,prompt) in new[]{
            ("terminal",L("Проверить статус служб", "Check service status"),L("Показать остановленные службы", "Show stopped services"),L("Как проверить остановленные службы Windows с помощью PowerShell?", "How do I check stopped Windows services with PowerShell?")),
            ("users",L("Работа с Active Directory", "Working with Active Directory"),L("Пользователи, компьютеры, группы", "Users, computers, groups"),L("Напиши скрипт, который найдёт компьютеры в Active Directory без входа более 90 дней", "Write a script that finds computers in Active Directory with no logon for more than 90 days")),
            ("computer",L("Диагностика системы", "System diagnostics"),L("Диски, память, производительность", "Disks, memory, performance"),L("Напиши скрипт диагностики системы: память, диски и время работы", "Write a system diagnostics script: memory, disks and uptime")),
            ("shield",L("Безопасность", "Security"),L("Аудит, права, политики", "Auditing, permissions, policies"),L("Как проверить локальные политики безопасности Windows через PowerShell?", "How do I check local Windows security policies with PowerShell?")),
            ("layers",L("Автоматизация", "Automation"),L("Планировщик, публикация, деплой", "Scheduler, publishing, deployment"),L("Объясни, как создать задачу в планировщике Windows для PowerShell-скрипта", "Explain how to create a Windows Task Scheduler task for a PowerShell script"))})
        {
            var button=Ui.Action(title,()=>{model.Instruction=prompt;query.Focus();query.CaretIndex=prompt.Length;});button.Classes.Add("motionItem");button.HorizontalAlignment=HorizontalAlignment.Stretch;button.HorizontalContentAlignment=HorizontalAlignment.Stretch;button.Padding=new(10,12);
            var row=new Grid{ColumnDefinitions=new("38,*"),ColumnSpacing=12};var badge=Ui.IconBadge(icon,17);badge.Width=badge.Height=38;row.Children.Add(badge);
            var copy=Ui.Stack(Ui.Text(title,"section",12),Ui.Text(description,"muted",11.5));copy.Spacing=4;row.Children.Add(copy.Place(0,1));button.Content=row;root.Children.Add(button);
        }
        var tip=Ui.Card(Ui.Stack(Ui.Row(Ui.Icon("ai",18),Ui.Text(L("Совет", "Tip"),"accent",12)),Ui.Text(L("Указывайте версию PowerShell и окружение, в котором будет выполняться скрипт — так ответы будут точнее.", "Mention the PowerShell version and the environment where the script will run — the answers will be more accurate."),"muted",12)));Ui.Resource(tip,Border.BackgroundProperty,"ScSelected");root.Children.Add(tip);

        var modelSection = Ui.Stack(ReferenceUi.SmallTitle(L("Модель помощника", "Assistant model")), modelButton, ReferenceUi.Line());
        modelSection.Spacing = 14;
        var sidebar = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 14 };
        sidebar.Children.Add(modelSection);
        sidebar.Children.Add(Ui.Scroll(root).Place(1,0));
        return ReferenceUi.Side(sidebar,26);
    }
}
