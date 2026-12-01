using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using SC.ScriptForge.Models;
using SC.ScriptForge.Services;
using SC.ScriptForge.ViewModels;

namespace SC.ScriptForge;

public static class AiContextWindow
{
    public static async Task ShowAsync(Window owner, AiAssistantViewModel model)
    {
        if (!model.CanEditContext) return;
        var window = Dialogs.Window(L("Прикрепить скрипт", "Attach script"), 640, 620); window.DataContext = model;
        var entry = new ComboBox { Name = "AiContextScript", HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = L("Выберите скрипт из библиотеки", "Choose a script from the library"), ItemTemplate = new FuncDataTemplate<ScriptEntry>((x,_) =>
            { var text = Ui.Text(x?.Name ?? "",size:13); text.TextWrapping = TextWrapping.NoWrap; text.TextTrimming = TextTrimming.CharacterEllipsis; return text; }) };
        // Фоновое обновление библиотеки заменяет список, и ComboBox может сам выбрать другой элемент по позиции.
        // Поэтому выбор синхронизируется по Id, а контекст меняется только явным выбором пользователя.
        var syncing = false;
        void Sync()
        {
            syncing = true;
            try { entry.ItemsSource = model.Library.Entries; entry.SelectedItem = model.SelectedEntry is { } current ? model.Library.Entries.FirstOrDefault(e => e.Id == current.Id) : null; }
            finally { syncing = false; }
        }
        entry.SelectionChanged += (_,_) => { if (!syncing && entry.SelectedItem is ScriptEntry selected && (entry.IsDropDownOpen || entry.IsKeyboardFocusWithin)) model.SelectedEntry = selected; };
        entry.DropDownClosed += (_,_) => { if (!syncing && entry.SelectedItem is ScriptEntry selected && selected.Id != model.SelectedEntry?.Id) model.SelectedEntry = selected; };
        void LibraryChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs args) { if (args.PropertyName == nameof(model.Library.Entries)) Avalonia.Threading.Dispatcher.UIThread.Post(Sync); }
        void ModelChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs args) { if (args.PropertyName == nameof(model.SelectedEntry)) Sync(); }
        model.Library.PropertyChanged += LibraryChanged; model.PropertyChanged += ModelChanged; Sync();
        var scope = new ComboBox { Name = "AiContextScope", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<AiContextChoice>((x,_) => Ui.Text(x?.Name ?? "",size:12)) };
        scope.Bind(ItemsControl.ItemsSourceProperty,new Binding(nameof(model.Scopes)));
        scope.Bind(ComboBox.SelectedItemProperty,new Binding(nameof(model.SelectedScope)) { Mode = BindingMode.TwoWay });
        scope.Bind(Control.IsEnabledProperty,new Binding(nameof(model.CanGenerate)));
        var first = new NumericUpDown { Minimum = 0, Maximum = 100000, HorizontalAlignment = HorizontalAlignment.Stretch };
        var last = new NumericUpDown { Minimum = 0, Maximum = 100000, HorizontalAlignment = HorizontalAlignment.Stretch };
        first.Bind(NumericUpDown.ValueProperty,new Binding(nameof(model.FirstLine)) { Mode = BindingMode.TwoWay });
        last.Bind(NumericUpDown.ValueProperty,new Binding(nameof(model.LastLine)) { Mode = BindingMode.TwoWay });
        var rangeGrid = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 12 };
        rangeGrid.Children.Add(Ui.Field(L("От строки", "From line"),first)); rangeGrid.Children.Add(Ui.Field(L("До строки", "To line"),last).Place(0,1));
        var rangeBody = Ui.Stack(rangeGrid,Ui.Text(L("Оставьте 0 / 0, чтобы передать выбранную функцию или весь скрипт.", "Leave 0 / 0 to send the selected function or the whole script."),"muted",11)); rangeBody.Margin = new(14);
        var range = new Expander { Header = L("Выбрать диапазон строк", "Choose a line range"), Content = rangeBody, HorizontalAlignment = HorizontalAlignment.Stretch };
        var versions = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<ScriptVersion>((x,_) => Ui.Text(x?.Description ?? "",size:12)) };
        versions.Bind(ItemsControl.ItemsSourceProperty,new Binding(nameof(model.Versions)));
        versions.Bind(ComboBox.SelectedItemProperty,new Binding(nameof(model.SelectedVersion)) { Mode = BindingMode.TwoWay });
        var versionField = Ui.Field(L("Предыдущая версия для сравнения", "Previous version to compare"),versions); versionField.Bind(Control.IsVisibleProperty,new Binding(nameof(model.IsVersionTask)));
        var fields = Ui.Stack(Ui.Field(L("Скрипт", "Script"),entry),Ui.Bound(nameof(model.ContextStatus),"muted"),Ui.Field(L("Фрагмент", "Excerpt"),scope),range,versionField);
        fields.Margin = new(20); var panel = new Border { Child = fields, Classes = { "libraryPane" } };
        var remove = Ui.Action(L("Открепить скрипт", "Detach script"),() => { model.SelectedEntry = null; window.Close(); },"ghost"); remove.Name = "AiRemoveContext";
        var refresh = Ui.Button(L("Перечитать файл", "Reload file"),model.PrepareAsync,"ghost"); refresh.Bind(Control.IsEnabledProperty,new Binding(nameof(model.CanGenerate)));
        var footer = new Grid { ColumnDefinitions = new("*,Auto") }; footer.Children.Add(remove);
        footer.Children.Add(Ui.Action(L("Готово", "Done"),() => window.Close(),"primary").Place(0,1));
        var body = Ui.Stack(Ui.Text(L("Прикрепить скрипт", "Attach script"), "heading",24),Ui.Text(L("SC AI увидит только выбранный скрипт или его часть.", "SC AI will see only the selected script or part of it."),"muted",13),panel,refresh,
            Ui.Text(L("Читается только выбранный фрагмент. Открытие контекста не запускает скрипт и не загружает модель в память.", "Only the selected excerpt is read. Opening the context does not run the script or load the model into memory."),"muted",11));
        var root = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 20, Margin = new(24) };
        root.Children.Add(Ui.Scroll(body)); root.Children.Add(footer.Place(1,0)); window.Content = root;
        window.Closed += (_,_) => { model.Library.PropertyChanged -= LibraryChanged; model.PropertyChanged -= ModelChanged; };
        await window.ShowDialog(owner);
    }
}
