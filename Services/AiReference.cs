using System.Text.RegularExpressions;

namespace SC.ScriptForge.Services;

/// <summary>
/// Короткая справка с проверенными фактами о типовых задачах администрирования.
/// Небольшие локальные модели часто не знают таких деталей (например, что «Критический» — это Level=1,
/// а не список EventID) и выдумывают их. Справка подставляется в запрос только по ключевым словам.
/// </summary>
public static class AiReference
{
    private const int MaximumTopics = 3;
    private static Regex R(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private sealed record Topic(Regex Trigger, string Russian, string English);

    private static readonly Topic[] Topics =
    [
        new(R(@"журнал\w*\s+событ|событи|event\s*log|eventlog|winevent|eventid|event\s*id|evtx|event\s*viewer|просмотр\w*\s+событ|критическ\w+\s+(запис|событ|ошиб)"),
            "Журналы событий: Get-WinEvent -FilterHashtable @{LogName='System'; Level=1; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 50 (несколько уровней — Level=1,2). Уровни Level: 1 — Критический, 2 — Ошибка, 3 — Предупреждение, 4 — Сведения, 5 — Подробно. «Критические записи» — это фильтр Level=1, а не список EventID. Если событий нет, Get-WinEvent выдаёт ошибку NoMatchingEventsFound — обработай её (-ErrorAction SilentlyContinue или try/catch). Журнал Security читается только от администратора. Get-EventLog устарел и отсутствует в PowerShell 7.",
            "Event logs: Get-WinEvent -FilterHashtable @{LogName='System'; Level=1; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 50 (several levels: Level=1,2). Level values: 1 — Critical, 2 — Error, 3 — Warning, 4 — Information, 5 — Verbose. \"Critical entries\" means the Level=1 filter, not a list of EventIDs. When nothing matches, Get-WinEvent raises NoMatchingEventsFound — handle it (-ErrorAction SilentlyContinue or try/catch). The Security log requires administrator rights. Get-EventLog is legacy and absent in PowerShell 7."),
        new(R(@"служб|\bservices?\b|get-service|set-service"),
            "Службы: Get-Service -Name X (Status, StartType); Start-Service, Stop-Service, Restart-Service. Тип запуска: Set-Service -StartupType Automatic|Manual|Disabled; значение AutomaticDelayedStart появилось только в PowerShell 6+. Путь к файлу и учётная запись службы — Get-CimInstance Win32_Service (PathName, StartName, StartMode).",
            "Services: Get-Service -Name X (Status, StartType); Start-Service, Stop-Service, Restart-Service. Startup type: Set-Service -StartupType Automatic|Manual|Disabled; AutomaticDelayedStart exists only in PowerShell 6+. Executable path and service account: Get-CimInstance Win32_Service (PathName, StartName, StartMode)."),
        new(R(@"\bдиск|\bтом(а|ов)?\b|свободн\w+\s+мест|место\s+на|\bdisks?\b|\bvolumes?\b|\bdrives?\b|free\s+space"),
            "Диски: Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' (DriveType 3 — локальный диск; DeviceID, Size и FreeSpace в байтах; перевод — [math]::Round($_.FreeSpace / 1GB, 2)). Альтернатива — Get-Volume (модуль Storage).",
            "Disks: Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' (DriveType 3 — local disk; DeviceID, Size and FreeSpace in bytes; convert with [math]::Round($_.FreeSpace / 1GB, 2)). Alternative: Get-Volume (Storage module)."),
        new(R(@"процесс|\bprocess|\bcpu\b|процессор|загрузк\w+\s+(цп|процессора)|\bозу\b|оперативн\w+\s+памят|\bmemory\b|\bram\b"),
            "Процессы и нагрузка: у Get-Process свойство CPU — суммарное процессорное время в секундах, а не процент; WorkingSet64 — в байтах. Процент загрузки ЦП — Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter \"Name='_Total'\" (PercentProcessorTime); имена счётчиков Get-Counter на русской Windows локализованы. Память ОС — Get-CimInstance Win32_OperatingSystem: TotalVisibleMemorySize и FreePhysicalMemory в КБ.",
            "Processes and load: Get-Process CPU is total processor time in seconds, not a percentage; WorkingSet64 is in bytes. CPU load percentage: Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter \"Name='_Total'\" (PercentProcessorTime); Get-Counter counter names are localized on non-English Windows. OS memory: Get-CimInstance Win32_OperatingSystem — TotalVisibleMemorySize and FreePhysicalMemory are in KB."),
        new(R(@"пользовател|учётн\w+\s+запис|учетн\w+\s+запис|локальн\w+\s+групп|администратор\w*\s+(компьютер|групп)|\blocal\s*(users?|groups?)|\baccounts?\b|get-localuser|get-aduser"),
            "Учётные записи: Get-LocalUser, Get-LocalGroup, Get-LocalGroupMember (модуль Microsoft.PowerShell.LocalAccounts, в Windows PowerShell 5.1 только 64-разрядный). На русской Windows группа администраторов называется «Администраторы» — надёжнее SID: Get-LocalGroupMember -SID 'S-1-5-32-544'. Get-ADUser требует модуль ActiveDirectory (RSAT).",
            "Accounts: Get-LocalUser, Get-LocalGroup, Get-LocalGroupMember (Microsoft.PowerShell.LocalAccounts module, 64-bit only in Windows PowerShell 5.1). Group names are localized — use the SID instead: Get-LocalGroupMember -SID 'S-1-5-32-544' for Administrators. Get-ADUser requires the ActiveDirectory module (RSAT)."),
        new(R(@"реестр|registry|\bhklm\b|\bhkcu\b|установленн\w+\s+(программ|приложени|по\b)|installed\s+(programs|software|applications)"),
            "Реестр: Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\…' -Name X, Get-ItemPropertyValue, Set-ItemProperty, New-ItemProperty -PropertyType String|ExpandString|DWord|QWord|MultiString|Binary. Запись в HKLM требует прав администратора. Установленные программы: HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*, HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\* и то же в HKCU (DisplayName, DisplayVersion). Не используй Win32_Product: он медленный и запускает проверку всех MSI-пакетов.",
            "Registry: Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\…' -Name X, Get-ItemPropertyValue, Set-ItemProperty, New-ItemProperty -PropertyType String|ExpandString|DWord|QWord|MultiString|Binary. Writing to HKLM requires administrator rights. Installed programs: HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*, HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\* and the same under HKCU (DisplayName, DisplayVersion). Do not use Win32_Product: it is slow and triggers a consistency check of every MSI package."),
        new(R(@"планировщик|по\s+расписани|scheduled\s*task|task\s*scheduler|schtasks"),
            "Планировщик заданий: Register-ScheduledTask -TaskName X -Action (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -File \"C:\\path\\script.ps1\"') -Trigger (New-ScheduledTaskTrigger -Daily -At '03:00') -Principal (New-ScheduledTaskPrincipal -UserId 'SYSTEM' -RunLevel Highest). Состояние: Get-ScheduledTask, Get-ScheduledTaskInfo (LastRunTime, LastTaskResult; 0 — успех). Регистрация от имени SYSTEM требует прав администратора.",
            "Task Scheduler: Register-ScheduledTask -TaskName X -Action (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -File \"C:\\path\\script.ps1\"') -Trigger (New-ScheduledTaskTrigger -Daily -At '03:00') -Principal (New-ScheduledTaskPrincipal -UserId 'SYSTEM' -RunLevel Highest). State: Get-ScheduledTask, Get-ScheduledTaskInfo (LastRunTime, LastTaskResult; 0 means success). Registering as SYSTEM requires administrator rights."),
        new(R(@"\bсет(ь|и|евой|евых)|\bping|пинг|\bпорт|\bports?\b|\bip\b|\bdns\b|network|доступност\w+\s+(сервер|хост|узл|сайт)"),
            "Сеть: Test-Connection -ComputerName host -Count 2 (в 5.1 возвращает Win32_PingStatus; для простого да/нет — -Quiet). Порт: Test-NetConnection -ComputerName host -Port 443 (TcpTestSucceeded). Адреса — Get-NetIPAddress -AddressFamily IPv4, DNS — Resolve-DnsName, прослушиваемые порты — Get-NetTCPConnection -State Listen.",
            "Network: Test-Connection -ComputerName host -Count 2 (returns Win32_PingStatus in 5.1; use -Quiet for a simple yes/no). Port: Test-NetConnection -ComputerName host -Port 443 (TcpTestSucceeded). Addresses: Get-NetIPAddress -AddressFamily IPv4, DNS: Resolve-DnsName, listening ports: Get-NetTCPConnection -State Listen."),
        new(R(@"обновлени\w*\s+(windows|систем|ос\b)|windows\s+update|hotfix|\bkb\d{5,}|get-hotfix|установленн\w+\s+обновлен"),
            "Обновления: Get-HotFix (HotFixID, InstalledOn) показывает только обновления Windows из Win32_QuickFixEngineering, а не всю историю Windows Update. Модуль PSWindowsUpdate сторонний и по умолчанию не установлен.",
            "Updates: Get-HotFix (HotFixID, InstalledOn) shows only Windows updates from Win32_QuickFixEngineering, not the full Windows Update history. The PSWindowsUpdate module is third-party and not installed by default."),
        new(R(@"аптайм|uptime|время\s+работы|последн\w+\s+(загрузк|перезагрузк|включени)|last\s+boot|версия\s+(windows|ос)|сведения\s+о\s+(систем|компьютер)|os\s+version|system\s+info"),
            "Сведения о системе: Get-CimInstance Win32_OperatingSystem (Caption, Version, BuildNumber, LastBootUpTime — в Get-CimInstance это уже DateTime; аптайм = (Get-Date) - $os.LastBootUpTime). Компьютер — Win32_ComputerSystem, BIOS — Win32_BIOS. Get-ComputerInfo работает медленно.",
            "System information: Get-CimInstance Win32_OperatingSystem (Caption, Version, BuildNumber, LastBootUpTime — already a DateTime with Get-CimInstance; uptime = (Get-Date) - $os.LastBootUpTime). Computer: Win32_ComputerSystem, BIOS: Win32_BIOS. Get-ComputerInfo is slow."),
        new(R(@"батаре|аккумулятор|\bзаряд|электропитан|\bbatter|charge\s+level|power\s+status"),
            "Батарея: Get-CimInstance -ClassName Win32_Battery (на настольном ПК объектов нет — обработай пустой результат). Процент заряда — EstimatedChargeRemaining; BatteryStatus: 1 — разряжается, 2 — питание от сети, 3 — полностью заряжена, 6–9 — заряжается; EstimatedRunTime — минуты, значение 71582788 означает питание от сети. Свойств CurrentCapacity и RemainingCapacity у Win32_Battery нет; DesignCapacity, FullChargeCapacity и TimeToFullCharge драйверы обычно не заполняют. Ёмкость в мВт·ч — только на ноутбуках: Get-CimInstance -Namespace root\\wmi -ClassName BatteryStatus (RemainingCapacity), BatteryFullChargedCapacity (FullChargedCapacity), BatteryStaticData (DesignedCapacity); пространство имён указывается в -Namespace, а не в имени класса. Не используй New-Object -ComObject для WMI.",
            "Battery: Get-CimInstance -ClassName Win32_Battery (a desktop PC returns no objects — handle the empty result). Charge percentage: EstimatedChargeRemaining; BatteryStatus: 1 — discharging, 2 — on AC power, 3 — fully charged, 6–9 — charging; EstimatedRunTime is in minutes, and 71582788 means AC power. Win32_Battery has no CurrentCapacity or RemainingCapacity; drivers usually leave DesignCapacity, FullChargeCapacity and TimeToFullCharge empty. Capacity in mWh exists only on laptops: Get-CimInstance -Namespace root\\wmi -ClassName BatteryStatus (RemainingCapacity), BatteryFullChargedCapacity (FullChargedCapacity), BatteryStaticData (DesignedCapacity); the namespace goes in -Namespace, not in the class name. Do not use New-Object -ComObject for WMI."),
        new(R(@"старш\w+\s+\d+\s+(дн|день|дня)|older\s+than|размер\w*\s+(папк|каталог)|folder\s+size|очист\w+\s+(папк|каталог|файл|temp)|удал\w+\s+(старые\s+)?файл|delete\s+(old\s+)?files"),
            "Файлы: Get-ChildItem -LiteralPath $Path -File -Recurse -ErrorAction SilentlyContinue | Where-Object LastWriteTime -lt (Get-Date).AddDays(-30); размер — Measure-Object -Property Length -Sum. Для удаления используй Remove-Item внутри $PSCmdlet.ShouldProcess (поддержка -WhatIf). -LiteralPath нужен для путей с [ и ].",
            "Files: Get-ChildItem -LiteralPath $Path -File -Recurse -ErrorAction SilentlyContinue | Where-Object LastWriteTime -lt (Get-Date).AddDays(-30); size: Measure-Object -Property Length -Sum. Delete with Remove-Item inside $PSCmdlet.ShouldProcess (supports -WhatIf). Use -LiteralPath for paths containing [ and ]."),
    ];

    /// <summary>Факты по темам запроса или пустая строка, если тема не распознана.</summary>
    public static string For(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var facts = Topics.Where(t => Matches(t.Trigger, text)).Take(MaximumTopics).Select(t => "- " + L(t.Russian, t.English)).ToArray();
        return facts.Length == 0 ? "" : string.Join('\n', facts);
    }
    private static bool Matches(Regex trigger, string text)
    {
        try { return trigger.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
