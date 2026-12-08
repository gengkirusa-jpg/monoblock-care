using System.Globalization;
using System.Text;

namespace MonoblockCare.Services;

public sealed class DriverItem
{
    public string Device { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public bool Signed { get; set; }
    public string Class { get; set; } = "";
}

public sealed class ProblemItem
{
    public string Device { get; set; } = "";
    public int Code { get; set; }
}

public sealed class DriversReport
{
    public string Model { get; set; } = "";
    public string Bios { get; set; } = "";
    public List<DriverItem> Drivers { get; set; } = new();
    public List<ProblemItem> Problems { get; set; } = new();
}

public static class DriverService
{
    private const string ReportScript = @"
$cls = @('DISPLAY','HDC','SCSIADAPTER','NET','MEDIA','BLUETOOTH')
$cs = Get-CimInstance Win32_ComputerSystem
$bios = Get-CimInstance Win32_BIOS
$drivers = @(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceName -and (($cls -contains $_.DeviceClass) -or ($_.DeviceClass -eq 'SYSTEM' -and $_.DeviceName -match 'Chipset|Management Engine')) } | ForEach-Object {
  $date = ''
  if ($_.DriverDate) { $date = $_.DriverDate.ToString('yyyy-MM-dd') }
  [pscustomobject]@{ Device = [string]$_.DeviceName; Vendor = [string]$_.Manufacturer; Version = [string]$_.DriverVersion; Date = $date; Signed = [bool]$_.IsSigned; Class = [string]$_.DeviceClass }
})
$problems = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.ConfigManagerErrorCode -ne 0 } | ForEach-Object { [pscustomobject]@{ Device = [string]$_.Name; Code = [int]$_.ConfigManagerErrorCode } })
$biosDate = ''
if ($bios.ReleaseDate) { $biosDate = $bios.ReleaseDate.ToString('yyyy-MM-dd') }
$report = [pscustomobject]@{
  Model = ([string]$cs.Manufacturer + ' ' + [string]$cs.Model).Trim()
  Bios = ([string]$bios.Manufacturer + ' ' + [string]$bios.SMBIOSBIOSVersion + ' ' + $biosDate).Trim()
  Drivers = $drivers
  Problems = $problems
}
ConvertTo-Json -InputObject $report -Depth 4
";

    // Драйверы из Windows Update (Microsoft Update Session), тот же канал, что и в Параметрах Windows.
    private const string SearchScript = @"
$session = New-Object -ComObject Microsoft.Update.Session
$found = $session.CreateUpdateSearcher().Search(""IsInstalled=0 and Type='Driver' and IsHidden=0"")
$items = @(foreach ($u in $found.Updates) { [pscustomobject]@{ Title = [string]$u.Title } })
ConvertTo-Json -InputObject $items -Depth 2
";

    private const string InstallScript = @"
$session = New-Object -ComObject Microsoft.Update.Session
$found = $session.CreateUpdateSearcher().Search(""IsInstalled=0 and Type='Driver' and IsHidden=0"")
if ($found.Updates.Count -eq 0) {
  'NONE'
} else {
  $coll = New-Object -ComObject Microsoft.Update.UpdateColl
  foreach ($u in $found.Updates) {
    if (-not $u.EulaAccepted) { $u.AcceptEula() }
    [void]$coll.Add($u)
  }
  $dl = $session.CreateUpdateDownloader()
  $dl.Updates = $coll
  [void]$dl.Download()
  $inst = $session.CreateUpdateInstaller()
  $inst.Updates = $coll
  $res = $inst.Install()
  'RESULT=' + $res.ResultCode + ';REBOOT=' + $res.RebootRequired + ';COUNT=' + $coll.Count
}
";

    private sealed class TitleItem
    {
        public string Title { get; set; } = "";
    }

    public static async Task<DriversReport> LoadReportAsync() =>
        PowerShellRunner.ParseObject<DriversReport>(await PowerShellRunner.RunAsync(ReportScript));

    public static async Task<List<string>> SearchUpdatesAsync()
    {
        var items = PowerShellRunner.ParseList<TitleItem>(await PowerShellRunner.RunAsync(SearchScript));
        return items.Select(i => i.Title).ToList();
    }

    public static async Task<string> InstallUpdatesAsync()
    {
        var output = await PowerShellRunner.RunAsync(InstallScript);
        if (output.StartsWith("NONE")) return "В Windows Update новых драйверов нет.";

        var map = output.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('='))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1]);

        var status = map.GetValueOrDefault("RESULT", "?") switch
        {
            "2" => "установлено успешно",
            "3" => "установлено с ошибками",
            "4" => "не удалось",
            var code => "код " + code
        };
        var reboot = map.GetValueOrDefault("REBOOT", "False") == "True"
            ? "Нужна перезагрузка."
            : "Перезагрузка не требуется.";
        return $"Драйверы из Windows Update: {status}, обновлений: {map.GetValueOrDefault("COUNT", "?")}. {reboot}";
    }

    public static string Format(DriversReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Компьютер: " + report.Model);
        sb.AppendLine("BIOS: " + report.Bios);
        sb.AppendLine();
        sb.AppendLine("Драйверы:");
        foreach (var d in report.Drivers.OrderBy(x => x.Class).ThenBy(x => x.Device))
        {
            sb.AppendLine("   " + d.Device);
            sb.AppendLine($"      версия {d.Version}{DateNote(d)}{(d.Signed ? "" : ", НЕ ПОДПИСАН: опасно")}");
        }

        sb.AppendLine();
        if (report.Problems.Count == 0)
        {
            sb.AppendLine("Устройств с ошибками драйверов не найдено.");
        }
        else
        {
            sb.AppendLine("Устройства с ошибками:");
            foreach (var p in report.Problems)
                sb.AppendLine($"   {p.Device}: {ProblemText(p.Code)}");
        }
        return sb.ToString();
    }

    // Сайт видеодрайверов по производителю GPU из отчёта.
    public static (string Label, string Url)? GpuSite(IEnumerable<DriverItem> drivers)
    {
        foreach (var d in drivers.Where(x => x.Class == "DISPLAY"))
        {
            var text = (d.Vendor ?? "") + " " + (d.Device ?? "");
            if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                return ("Сайт драйверов NVIDIA", "https://www.nvidia.com/Download/index.aspx");
            if (text.Contains("AMD", StringComparison.OrdinalIgnoreCase) || text.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                return ("Сайт драйверов AMD", "https://www.amd.com/en/support");
            if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                return ("Сайт драйверов Intel", "https://www.intel.com/content/www/us/en/support/detect.html");
        }
        return null;
    }

    // Страница поддержки производителя моноблока (или поиск, если бренд не известен).
    public static (string Label, string Url) OemSite(string model)
    {
        model ??= "";
        if (model.Contains("Lenovo", StringComparison.OrdinalIgnoreCase))
            return ("Сайт поддержки Lenovo", "https://support.lenovo.com");
        if (model.Contains("Dell", StringComparison.OrdinalIgnoreCase))
            return ("Сайт поддержки Dell", "https://www.dell.com/support");
        if (model.Contains("Hewlett", StringComparison.OrdinalIgnoreCase) || model.Contains("HP", StringComparison.Ordinal))
            return ("Сайт поддержки HP", "https://support.hp.com");
        if (model.Contains("ASUS", StringComparison.OrdinalIgnoreCase))
            return ("Сайт поддержки ASUS", "https://www.asus.com/support/");
        if (model.Contains("Acer", StringComparison.OrdinalIgnoreCase))
            return ("Сайт поддержки Acer", "https://www.acer.com/support");
        if (model.Contains("MSI", StringComparison.OrdinalIgnoreCase))
            return ("Сайт поддержки MSI", "https://www.msi.com/support");
        return ("Поиск драйверов для компьютера", "https://www.google.com/search?q=" + Uri.EscapeDataString(model + " драйверы BIOS скачать"));
    }

    private static string DateNote(DriverItem d)
    {
        if (!DateTime.TryParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return "";

        var text = ", от " + date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        return (DateTime.Now - date).TotalDays > 365 ? text + " (старше года, стоит обновить)" : text;
    }

    private static string ProblemText(int code) => code switch
    {
        10 => "не запускается, переустановите драйвер",
        22 => "отключено в диспетчере устройств",
        28 => "драйвер не установлен",
        43 => "Windows сообщила о сбое устройства, часто из-за драйвера",
        _ => "код ошибки " + code
    };
}
