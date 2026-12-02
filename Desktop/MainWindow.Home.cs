using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using SC.ScriptForge.Models;

namespace SC.ScriptForge;

public sealed partial class MainWindow
{
    private static CultureInfo DisplayCulture => Culture;
    private Control HomeView()
    {
        var root = new Grid { Name = "HomePage", MaxWidth = 1600, ColumnDefinitions = new(_compact ? "*" : "*,320") };
        var page = Ui.Stack(); page.Spacing = 25; page.Margin = new(32,34,28,28);
        page.Children.Add(ReferenceUi.Heading(L("Ваш центр управления", "Your control center"), L("Дашборд", "Dashboard"), L("Скрипты, автоматизация и результаты — в одном месте", "Scripts, automation and results in one place"),
            Ui.WithIcon(Command(L("Новый скрипт", "New script"), CreateAsync, "ink"), "plus")));
        page.Children.Add(HomeHero());
        var stats = new Grid { Name = "HomeStats", ColumnDefinitions = new(_compact ? "*,*" : "*,*,*,*"), RowDefinitions = new(_compact ? "Auto,Auto" : "Auto"), ColumnSpacing = 12, RowSpacing = 12 };
        var values = new[] { (L("Скриптов", "Scripts"), _library.Entries.Count, "document"), (L("Категорий", "Categories"), _library.Entries.Select(e => e.Category).Distinct().Count(), "layers"),
            (L("Успешных запусков", "Successful runs"), _history.Recent.Count(r => r.Outcome == RunOutcome.Success), "ok"), (L("В избранном", "Favorites"), _library.Entries.Count(e => e.Favorite), "star") };
        foreach (var (label,value,icon) in values)
        {
            var index = stats.Children.Count;
            var badge = Ui.IconBadge(icon,20); badge.Name = "HomeStatIcon_" + index; badge.Width = badge.Height = 42; badge.Classes.Add("featured");
            var number = Ui.Text(value.ToString("N0",DisplayCulture), "section", 26); number.Name = "HomeStatValue_" + index;
            var text = Ui.Stack(number,Ui.Text(label,"muted",11.5)); text.Spacing = 3;
            var content = new Grid { ColumnDefinitions = new("42,*"), ColumnSpacing = 14 }; content.Children.Add(badge); content.Children.Add(text.Place(0,1));
            var card = Ui.Card(content); card.Name = "HomeStat_" + index; card.MinHeight = 100;
            stats.Children.Add(card.Place(_compact ? index / 2 : 0,_compact ? index % 2 : index));
        }
        page.Children.Add(stats);
        if (_library.Entries.Count == 0) page.Children.Add(HomeEmpty());
        else { page.Children.Add(HomeCategories()); page.Children.Add(HomeScripts()); }
        root.Children.Add(Ui.Scroll(page));
        if (!_compact) root.Children.Add(ReferenceUi.Side(Ui.Scroll(HomeSidebar()),24).Place(0,1));
        return root;
    }
    private Control HomeHero()
    {
        var copy = Ui.Stack(Ui.Text(L("Больше времени для важного", "More time for what matters"), "eyebrow"), Ui.Text(L("Автоматизируйте рутину.\nУправляйте с уверенностью.", "Automate the routine.\nManage with confidence."), "heading", 27),
            Ui.Text(L("Готовые PowerShell-скрипты для системы,\nсети и ежедневных задач администратора.", "Ready-made PowerShell scripts for the system,\nnetwork and everyday admin tasks."), "soft", 12.5)); copy.Spacing = 13;
        var actions = Ui.Row(Ui.WithIcon(Ui.Action(L("Открыть каталог", "Open catalog"), () => Navigate("library"), "primary"),"grid"),
            Ui.WithIcon(Ui.Action(L("ИИ-помощник", "AI assistant"), () => Navigate("ai")),"ai")); actions.Margin = new(0,5,0,0); copy.Children.Add(actions);
        var grid = new Grid { ColumnDefinitions = new("*,150"), ColumnSpacing = 18 }; grid.Children.Add(copy);
        var graphic = new Grid { Width = 140, Height = 160, VerticalAlignment = VerticalAlignment.Center };
        graphic.Children.Add(new Border { Width = 104, Height = 132, CornerRadius = new(16), Background = Brush.Parse("#D8F3F5"), BorderBrush = Brush.Parse("#B6E9ED"), BorderThickness = new(1), RenderTransform = new RotateTransform(-12), Margin = new(-22,-8,0,0) });
        var terminal = Ui.Icon("terminal",68); terminal.Foreground = Brush.Parse("#5BE4E7");
        graphic.Children.Add(new Border { Child = terminal, Width = 116, Height = 116, CornerRadius = new(20), Background = Brush.Parse("#172C3A"), BorderBrush = Brush.Parse("#285467"), BorderThickness = new(1), Margin = new(16,22,0,0), BoxShadow = BoxShadows.Parse("0 12 30 -12 #403A6874") });
        grid.Children.Add(graphic.Place(0,1));
        return new Border { Name = "HomeHero", Child = grid, Classes = { "homeHero" }, Padding = new(25), MinHeight = 240 };
    }
    private Control HomeCategories()
    {
        var categories = _library.Entries.GroupBy(e => e.Category, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(4).ToArray();
        var tiles = new Grid { Name = "HomeCategoryTiles", ColumnDefinitions = new(_compact ? "*,*" : "*,*,*,*"), RowDefinitions = new(_compact ? "Auto,Auto" : "Auto"), ColumnSpacing = 12, RowSpacing = 12 };
        foreach (var group in categories)
        {
            var category = group.Key;
            var button = Ui.Action(category, () => { _library.Category = category; Navigate("library"); });
            button.Classes.Add("homeCategory"); button.MinHeight = 126; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.VerticalAlignment = VerticalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Center; button.VerticalContentAlignment = VerticalAlignment.Center; button.Padding = new(14,16);
            var icon = Ui.IconBadge(ReferenceUi.CategoryIcon(category),21); icon.Width = icon.Height = 40; icon.HorizontalAlignment = HorizontalAlignment.Center; icon.Classes.Add("featured");
            var label = ReferenceUi.Ellipsis(ReferenceUi.Category(category),"section",11.5); label.TextAlignment = TextAlignment.Center;
            var count = Ui.Text(Count(group.Count(),L("скрипт", "script"),L("скрипта", "scripts"),L("скриптов", "scripts")),"muted",10.5); count.TextAlignment = TextAlignment.Center;
            var content = Ui.Stack(icon,label,count); content.Spacing = 8; button.Content = content;
            var index = tiles.Children.Count; tiles.Children.Add(button.Place(_compact ? index / 2 : 0,_compact ? index % 2 : index));
        }
        var caption = new Grid { ColumnDefinitions = new("*,Auto") }; caption.Children.Add(Ui.Text(L("Категории", "Categories"),"section",16));
        caption.Children.Add(Ui.WithIcon(Ui.Action(L("Все категории", "All categories"),()=>Navigate("library"),"link"),"arrowright",true).Place(0,1));
        return Ui.Stack(caption,tiles);
    }
    private Control HomeScripts()
    {
        var caption = new Grid { ColumnDefinitions = new("*,Auto") }; caption.Children.Add(Ui.Text(L("Недавние скрипты", "Recent scripts"),"section",16));
        caption.Children.Add(Ui.Action(L("Открыть каталог →", "Open catalog →"),()=>Navigate("library"),"link").Place(0,1));
        var rows = Ui.Stack(); rows.Spacing = 0;
        foreach (var entry in _library.Entries.OrderByDescending(e => e.LastModified).Take(5))
        {
            var button = Ui.Action(entry.DisplayName, () => { Navigate("library"); _library.Select(entry.Id); }); button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Classes.Add("homeRecent"); button.Padding = new(14,12); button.Content = HomeScriptRow(entry); rows.Children.Add(button);
        }
        return Ui.Stack(caption,rows);
    }
    private Control HomeScriptRow(ScriptEntry entry)
    {
        var row = new Grid { ColumnDefinitions = new("42,*,106,16"), ColumnSpacing = 14 };
        var icon = Ui.IconBadge("terminal",20); icon.Width = icon.Height = 42; row.Children.Add(icon);
        var copy = Ui.Stack(ReferenceUi.Ellipsis(entry.DisplayName,"section",13.5),ReferenceUi.Ellipsis(entry.DisplayDescription,"muted",11.5),ReferenceUi.Tags(entry)); copy.Spacing = 4; row.Children.Add(copy.Place(0,1));
        var date = Ui.Text(L("Обновлен\n", "Updated\n") + entry.LastModified.ToString("dd MMM yyyy",DisplayCulture),"muted",10.5); date.TextAlignment = TextAlignment.Right; row.Children.Add(date.Place(0,2));
        var chevron = Ui.Icon("chevron",15); chevron.HorizontalAlignment = HorizontalAlignment.Center; row.Children.Add(chevron.Place(0,3)); row.ContextMenu = ScriptMenu(entry); return row;
    }
    private Control HomeSidebar()
    {
        var updates = Ui.Stack(ReferenceUi.SmallTitle(L("Последние обновления", "Recent updates"))); updates.Spacing = 22;
        foreach (var entry in _library.Entries.OrderByDescending(e=>e.LastModified).Take(5))
        {
            var row = new Grid { ColumnDefinitions = new("36,*"), ColumnSpacing = 12 };
            var icon = Ui.IconBadge(ReferenceUi.CategoryIcon(entry.Category),16); icon.Width = icon.Height = 36; row.Children.Add(icon);
            var copy = Ui.Stack(ReferenceUi.Ellipsis(entry.DisplayName,"section",12),Ui.Text(entry.LastModified.ToString("dd MMMM yyyy",DisplayCulture),"muted",10.5)); copy.Spacing = 4; row.Children.Add(copy.Place(0,1));
            var button = Ui.Action(entry.DisplayName,()=>{Navigate("library");_library.Select(entry.Id);},"ghost"); button.Content=row; button.Padding=new(0); button.HorizontalAlignment=HorizontalAlignment.Stretch; button.HorizontalContentAlignment=HorizontalAlignment.Stretch; updates.Children.Add(button);
        }
        if (_library.Entries.Count == 0) updates.Children.Add(Ui.Text(L("После добавления скриптов здесь появятся обновления.", "Updates will appear here after you add scripts."),"muted",12));
        var environment = Ui.Stack(Ui.Row(Ui.IconBadge("computer",18),Ui.Text(L("Рабочее окружение", "Environment"),"section",13)),
            ReferenceUi.Metadata("computer",L("Компьютер", "Computer"),Environment.MachineName), ReferenceUi.Metadata("terminal",L("Профиль", "Profile"),"PowerShell"),
            ReferenceUi.Metadata("shield",L("Выполнение", "Execution"),L("Локально", "Local")),Ui.WithIcon(Ui.Action(L("Сведения о системе", "System information"),()=>Navigate("computer")),"arrowright",true)); environment.Spacing=17;
        var shortcuts = Ui.Stack(ReferenceUi.SmallTitle(L("Быстрые действия", "Quick actions")),
            Ui.WithIcon(Command(L("Импортировать скрипты", "Import scripts"),ImportAsync),"import"), Ui.WithIcon(Ui.Action(L("История запусков", "Run history"),()=>Navigate("history")),"clock"), Ui.WithIcon(Ui.Action(L("Настройки приложения", "App settings"),()=>Navigate("settings")),"settings"));
        foreach(var button in shortcuts.Children.OfType<Button>()) {button.HorizontalAlignment=HorizontalAlignment.Stretch;button.HorizontalContentAlignment=HorizontalAlignment.Left;}
        var tip = Ui.Card(Ui.Stack(Ui.Row(Ui.Icon("ai",18),Ui.Text(L("Совет", "Tip"),"accent",12)),Ui.Text(L("Добавляйте часто используемые скрипты в избранное, чтобы находить их быстрее.", "Add frequently used scripts to favorites to find them faster."),"muted",12))); Ui.Resource(tip,Border.BackgroundProperty,"ScSelected");
        var root=Ui.Stack(updates,ReferenceUi.Line(),Ui.Card(environment),shortcuts,tip); root.Spacing=28; return root;
    }
    private Control HomeEmpty()
    {
        return Ui.Card(Ui.Stack(Ui.Text(L("Добавьте первый скрипт", "Add your first script"),"section",18),Ui.Text(L("Импортируйте готовый .ps1 или создайте скрипт с ИИ-помощником.", "Import a ready-made .ps1 or create a script with the AI assistant."),"muted",13),
            Ui.Row(Ui.WithIcon(Command(L("Импортировать .ps1", "Import .ps1"),ImportAsync,"primary"),"import"),Ui.WithIcon(Ui.Action(L("Написать скрипт", "Write a script"),()=>Navigate("ai")),"ai"))));
    }
    private static string Count(int value,string one,string few,string many)
    {
        if(IsEnglish)return value.ToString("N0",Culture)+" "+(Math.Abs(value)==1?one:many);
        var tens=Math.Abs(value)%100;var units=tens%10;
        return value.ToString("N0",DisplayCulture)+" "+(tens is >=11 and <=14?many:units==1?one:units is >=2 and <=4?few:many);
    }
}
