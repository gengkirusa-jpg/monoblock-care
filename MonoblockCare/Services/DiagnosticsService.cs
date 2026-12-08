using System.Diagnostics;
using System.Text;

namespace MonoblockCare.Services;

public static class DiagnosticsService
{
    private const string EventScript = @"
$since = (Get-Date).AddDays(-7)
$names = @('Microsoft-Windows-Kernel-Power','Microsoft-Windows-WHEA-Logger','disk','stornvme','storahci','Ntfs','Display','nvlddmkm','amdkmdag','Microsoft-Windows-WER-SystemErrorReporting','Application Error')
$events = @(Get-WinEvent -FilterHashtable @{ LogName = 'System','Application'; StartTime = $since; Level = 1,2,3 } -MaxEvents 5000 -ErrorAction SilentlyContinue)
$hits = @($events | Where-Object { ($names -contains $_.ProviderName) -or ($_.ProviderName -eq 'EventLog' -and $_.Id -eq 6008) } | Select-Object -First 300 | ForEach-Object {
  $msg = ''
  if ($_.Message) { $msg = ($_.Message -replace '\s+', ' ') }
  [pscustomobject]@{ Time = $_.TimeCreated.ToString('dd.MM.yyyy HH:mm'); Provider = [string]$_.ProviderName; Id = [int]$_.Id; Message = $msg }
})
ConvertTo-Json -InputObject $hits -Depth 3
";

    private const string DiskScript = @"
$out = @(Get-PhysicalDisk | ForEach-Object {
  $c = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue
  [pscustomobject]@{
    Name = [string]$_.FriendlyName
    Type = [string]$_.MediaType
    Health = [string]$_.HealthStatus
    Status = [string]$_.OperationalStatus
    SizeGB = [int][math]::Round($_.Size / 1GB)
    TempC = $c.Temperature
    Wear = $c.Wear
    ReadErrors = $c.ReadErrorsTotal
    PowerOnHours = $c.PowerOnHours
  }
})
ConvertTo-Json -InputObject $out -Depth 3
";

    private sealed class EventEntry
    {
        public string Time { get; set; } = "";
        public string Provider { get; set; } = "";
        public int Id { get; set; }
        public string Message { get; set; } = "";
    }

    private sealed class DiskEntry
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string Health { get; set; } = "";
        public int? SizeGB { get; set; }
        public int? TempC { get; set; }
        public int? Wear { get; set; }
        public long? ReadErrors { get; set; }
        public long? PowerOnHours { get; set; }
    }

    public static async Task<string> RecentProblemsAsync()
    {
        var events = PowerShellRunner.ParseList<EventEntry>(await PowerShellRunner.RunAsync(EventScript));
        if (events.Count == 0)
            return "За последние 7 дней в журнале Windows нет ошибок дисков, видеодрайвера, питания и железа. " +
                   "Значит, программных следов зависаний нет: смотрите температуры на вкладке «мониторинг» во время игры.";

        var sb = new StringBuilder();
        sb.AppendLine("Ошибок за 7 дней: " + events.Count);
        sb.AppendLine();

        foreach (var group in events.GroupBy(e => Describe(e.Provider, e.Id)).OrderByDescending(g => g.Count()))
        {
            var last = group.First();
            sb.AppendLine(group.Key);
            sb.AppendLine($"   раз: {group.Count()}, последний: {last.Time}");
            sb.AppendLine("   " + Shorten(last.Message));
            sb.AppendLine();
        }

        sb.Append(Hint);
        return sb.ToString();
    }

    public static async Task<string> DiskHealthAsync()
    {
        var disks = PowerShellRunner.ParseList<DiskEntry>(await PowerShellRunner.RunAsync(DiskScript));
        if (disks.Count == 0) return "Физические диски не найдены.";

        var sb = new StringBuilder();
        foreach (var d in disks)
        {
            sb.AppendLine($"{d.Name} ({d.Type}, {d.SizeGB} ГБ)");
            sb.AppendLine("   Состояние: " + HealthText(d.Health));
            if (d.TempC.HasValue) sb.AppendLine($"   Температура: {d.TempC} °C");
            if (d.Wear.HasValue) sb.AppendLine($"   Износ: {d.Wear}%");
            if (d.ReadErrors.HasValue) sb.AppendLine($"   Ошибок чтения: {d.ReadErrors}");
            if (d.PowerOnHours.HasValue) sb.AppendLine($"   Часов работы: {d.PowerOnHours}");
            sb.AppendLine();
        }

        sb.Append("Если диск пропадает из системы до перезагрузки, это почти всегда железо: перегрев (особенно M.2 SSD без радиатора), плохой контакт кабеля или M.2, блок питания. Выключите ПК, переподключите диск и проверьте радиатор. Если износ выше 90% или ошибки чтения растут, срочно сделайте копию данных.");
        return sb.ToString();
    }

    // Запускаются в видимом окне: DISM и sfc долгие, и их вывод важно видеть.
    public static void RepairSystemFiles() =>
        Launch("cmd.exe", "/k \"DISM /Online /Cleanup-Image /RestoreHealth & sfc /scannow & echo. & echo Done.\"");

    public static void CheckDiskC() => Launch("cmd.exe", "/k chkdsk C: /scan");

    public static void MemoryTest() => Launch("mdsched.exe", "");

    private static void Launch(string file, string args) =>
        Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });

    private static string Describe(string provider, int id) => provider switch
    {
        "Microsoft-Windows-Kernel-Power" => "Внезапное выключение или перезагрузка без завершения работы",
        "EventLog" => "Компьютер неожиданно выключился",
        "Microsoft-Windows-WHEA-Logger" => "Аппаратная ошибка процессора, памяти или шины",
        "disk" or "stornvme" or "storahci" or "Ntfs" => "Ошибки диска или его подключения",
        "Display" or "nvlddmkm" or "amdkmdag" => "Видеодрайвер зависал и перезапускался",
        "Microsoft-Windows-WER-SystemErrorReporting" => "Синий экран (BSOD)",
        "Application Error" => "Программа аварийно завершилась (часто игра)",
        _ => $"Прочее: {provider} ({id})"
    };

    private static string HealthText(string health) => health switch
    {
        "Healthy" => "исправен",
        "Warning" => "предупреждение: сделайте резервную копию",
        "Unhealthy" => "неисправен: срочно сохраните данные",
        _ => health
    };

    private static string Shorten(string text)
    {
        var t = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length > 160 ? t[..160] + "..." : t;
    }

    private const string Hint =
        "Как читать: «Внезапное выключение» и «Аппаратная ошибка» указывают на железо: блок питания, перегрев, память, разгон или XMP. " +
        "Ошибки диска или его подключения: проверьте диск, кабели и M.2. " +
        "Сбои видеодрайвера чаще лечатся обновлением или откатом драйвера на вкладке «драйверы» и отключением разгона. " +
        "Если железо подозрительное, запустите тест памяти и проверку диска.";
}
