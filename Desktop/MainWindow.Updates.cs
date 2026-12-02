using Avalonia.Threading;
using SC.ScriptForge.Services;
using ShmonovStudio.AI;

namespace SC.ScriptForge;

public sealed partial class MainWindow
{
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    private async Task CheckUpdatesAsync()
    {
        if (!AppUpdateService.CanSelfUpdate)
        {
            Notify(L("Автообновление работает в опубликованной сборке SC.ScriptForge.exe. Для копии из Git выполните git pull и пересоберите — модели ИИ при этом не скачиваются заново.",
                "Auto-update works in the published SC.ScriptForge.exe build. For a Git copy, run git pull and rebuild — AI models are not downloaded again."));
            return;
        }
        Notify(L("Проверяем обновления на GitHub…", "Checking GitHub for updates…"));
        var service = new AppUpdateService(UpdateHttp, AppUpdateService.InstalledVersion);
        var release = await service.CheckAsync();
        if (release is null) { Notify(L($"Установлена последняя версия {service.CurrentVersion.ToString(3)}.", $"You have the latest version, {service.CurrentVersion.ToString(3)}.")); return; }
        var megabytes = release.Size / 1024d / 1024d;
        if (!await Dialogs.ConfirmAsync(this, L($"Обновить до версии {release.Version.ToString(3)}?", $"Update to version {release.Version.ToString(3)}?"),
            L($"Скачается только приложение ({megabytes:0} МБ). Библиотека Data и модели ИИ остаются на месте и повторно не скачиваются.\nПосле загрузки приложение закроется, обновится и запустится снова.",
              $"Only the application is downloaded ({megabytes:0} MB). The Data library and AI models stay in place and are not downloaded again.\nAfter the download the app closes, updates and starts again."))) return;
        var lastStep = -1;
        var progress = new Progress<AiInstallProgress>(p =>
        {
            var step = (int)(p.Percent / 10);
            if (step == lastStep) return; lastStep = step;
            Notify($"{p.Stage} · {p.Percent:0}%");
        });
        var staged = await service.PrepareAsync(release, progress);
        AppUpdateService.LaunchApplier(staged, AppContext.BaseDirectory);
        Notify(L("Обновление готово. Приложение перезапустится; если окно не закроется, обновление установится после его закрытия.",
            "The update is ready. The app will restart; if the window stays open, the update installs once you close it."));
        // Close after GuardAsync releases the busy flag, otherwise the Closing handler cancels the close.
        Dispatcher.UIThread.Post(Close);
    }
}
