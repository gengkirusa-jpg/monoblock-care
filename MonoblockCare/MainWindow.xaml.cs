using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MonoblockCare.Services;

namespace MonoblockCare;

public partial class MainWindow : Window
{
    private readonly HardwareService _hw = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _busy;
    private bool _logging;
    private bool _restored;

    public MainWindow()
    {
        InitializeComponent();
        _timer.Tick += Timer_Tick;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ShowPage("quiet");
        try
        {
            _hw.Open();
            _hw.Rescan();
            RenderFanList();
            StatusText.Text = "Датчики подключены";
            _timer.Start();
            Timer_Tick(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Датчики недоступны";
            MonitorText.Text = "Не удалось открыть датчики: " + ex.Message + Environment.NewLine +
                               "Запустите программу от имени администратора.";
        }
    }

    private void Timer_Tick(object sender, EventArgs e)
    {
        try
        {
            _hw.Refresh();
            var snap = _hw.Read();
            MonitorText.Text = _hw.BuildText();
            UpdateAlert(snap);
            if (_logging) _hw.WriteLog(snap);
            ApplyFanCurve(snap);
        }
        catch (Exception ex)
        {
            _timer.Stop();
            _hw.RestoreAllFans();
            StatusText.Text = "Ошибка датчиков: " + ex.Message;
        }
    }

    private void UpdateAlert(Snapshot s)
    {
        var warnings = new List<string>();
        if (s.CpuTemp >= 95) warnings.Add($"Процессор перегрет: {s.CpuTemp:F0} °C. Перегрев часто приводит к зависаниям.");
        if (s.GpuTemp >= 90) warnings.Add($"Видеокарта перегрета: {s.GpuTemp:F0} °C.");
        if (s.RamLoad >= 95) warnings.Add("Оперативная память почти заполнена: это тоже частая причина зависаний.");
        Alert.Text = string.Join(Environment.NewLine, warnings);
    }

    private void ApplyFanCurve(Snapshot s)
    {
        bool manual = ChkEnable.IsChecked == true && ProfAuto.IsChecked != true;
        if (!manual)
        {
            if (!_restored)
            {
                _hw.RestoreAllFans();
                _restored = true;
            }
            QuietStatus.Text = "Вентиляторы работают автоматически, как настроено в BIOS.";
            return;
        }

        _restored = false;
        var temp = Hottest(s.CpuTemp, s.GpuTemp);
        if (temp == null)
        {
            _hw.RestoreAllFans();
            _restored = true;
            QuietStatus.Text = "Нет данных о температуре: управление возвращено BIOS.";
            return;
        }

        var curve = ProfBalanced.IsChecked == true ? HardwareService.BalancedCurve : HardwareService.QuietCurve;
        var percent = HardwareService.CurvePercent(temp.Value, curve);
        _hw.SetSelectedFans(percent);
        QuietStatus.Text = $"Температура CPU/GPU {temp.Value:F0} °C, выбранные вентиляторы {percent:F0}%.";
    }

    private static float? Hottest(float? a, float? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        return Math.Max(a.Value, b.Value);
    }

    private void RenderFanList()
    {
        FanList.Children.Clear();
        foreach (var fan in _hw.Fans)
        {
            var box = new CheckBox { Content = $"{fan.Hardware}: {fan.Name}", Tag = fan, Margin = new Thickness(0, 0, 0, 6) };
            box.Checked += FanBox_Changed;
            box.Unchecked += FanBox_Changed;
            FanList.Children.Add(box);
        }

        if (_hw.Fans.Count == 0)
        {
            FanList.Children.Add(new TextBlock
            {
                Text = "Вентиляторы, которыми можно управлять, не найдены. Плата или моноблок блокируют управление скоростью. Тогда остаётся режим Авто или настройки охлаждения в BIOS.",
                Style = (Style)FindResource("Muted")
            });
        }
    }

    private void FanBox_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not FanChannel fan) return;
        fan.Selected = box.IsChecked == true;
        if (!fan.Selected) _hw.RestoreFan(fan);
    }

    private void RescanFans_Click(object sender, RoutedEventArgs e)
    {
        _hw.Rescan();
        RenderFanList();
    }

    private void BtnLog_Click(object sender, RoutedEventArgs e)
    {
        _logging = !_logging;
        BtnLog.Content = _logging ? "Запись в лог: вкл" : "Запись в лог: выкл";
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(HardwareService.LogDir);
        OpenPath(HardwareService.LogDir);
    }

    private void Nav_Click(object sender, RoutedEventArgs e) => ShowPage((string)((Button)sender).Tag);

    private void ShowPage(string key)
    {
        var pages = new Dictionary<string, UIElement>
        {
            ["quiet"] = PageQuiet,
            ["monitor"] = PageMonitor,
            ["diag"] = PageDiag,
            ["drivers"] = PageDrivers
        };
        var navs = new Dictionary<string, Button>
        {
            ["quiet"] = NavQuiet,
            ["monitor"] = NavMonitor,
            ["diag"] = NavDiag,
            ["drivers"] = NavDrivers
        };
        var titles = new Dictionary<string, string>
        {
            ["quiet"] = "# шум",
            ["monitor"] = "# мониторинг",
            ["diag"] = "# диагностика",
            ["drivers"] = "# драйверы"
        };

        foreach (var (name, page) in pages)
            page.Visibility = name == key ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (name, nav) in navs)
            nav.Background = name == key ? (Brush)FindResource("ActiveBrush") : Brushes.Transparent;
        PageTitle.Text = titles[key];
    }

    private void DiagEvents_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        DiagOutput.Text = "Читаю журнал Windows...";
        DiagOutput.Text = await DiagnosticsService.RecentProblemsAsync();
    });

    private void DiagDisks_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        DiagOutput.Text = "Проверяю диски...";
        DiagOutput.Text = await DiagnosticsService.DiskHealthAsync();
    });

    private void DiagRepair_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Откроется окно DISM и sfc. Проверка занимает несколько минут и скачивает эталонные файлы из интернета. Продолжить?")) return;
        DiagnosticsService.RepairSystemFiles();
        DiagOutput.Text = "Открыто окно DISM и sfc. Они работают несколько минут, результат покажут в этом окне.";
    }

    private void DiagChkdsk_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticsService.CheckDiskC();
        DiagOutput.Text = "Открыто окно chkdsk C: /scan. Это проверка без перезагрузки, результат покажет оно.";
    }

    private void DiagMemory_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Запустится Проверка памяти Windows. Она предложит перезагрузку и проверит память при запуске. Открыть?")) return;
        DiagnosticsService.MemoryTest();
        DiagOutput.Text = "Запущена Проверка памяти Windows. Выберите перезагрузку в её окне.";
    }

    private void DrvCheck_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        DrvOutput.Text = "Читаю драйверы...";
        var report = await DriverService.LoadReportAsync();
        DrvOutput.Text = DriverService.Format(report);
        ShowSiteButtons(report);
    });

    private void DrvSearch_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        DrvOutput.Text = "Ищу драйверы в Windows Update. Это может занять минуту...";
        var titles = await DriverService.SearchUpdatesAsync();
        DrvOutput.Text = titles.Count == 0
            ? "В Windows Update новых драйверов нет."
            : "Доступно драйверов: " + titles.Count + Environment.NewLine +
              string.Join(Environment.NewLine, titles.Select(t => "   " + t));
    });

    private void DrvInstall_Click(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Confirm("Установить драйверы, которые предлагает Windows Update? Во время установки экран может мигнуть. Может понадобиться перезагрузка.")) return;
        DrvOutput.Text = "Скачиваю и устанавливаю драйверы. Не выключайте компьютер...";
        DrvOutput.Text = await DriverService.InstallUpdatesAsync();
    });

    private void ShowSiteButtons(DriversReport report)
    {
        var gpu = DriverService.GpuSite(report.Drivers);
        GpuSiteButton.Visibility = gpu == null ? Visibility.Collapsed : Visibility.Visible;
        if (gpu != null)
        {
            GpuSiteButton.Content = gpu.Value.Label;
            GpuSiteButton.Tag = gpu.Value.Url;
        }

        var oem = DriverService.OemSite(report.Model);
        OemSiteButton.Content = oem.Label;
        OemSiteButton.Tag = oem.Url;
        OemSiteButton.Visibility = Visibility.Visible;
    }

    private void SiteButton_Click(object sender, RoutedEventArgs e) => OpenPath((string)((Button)sender).Tag);

    private void WinUpdateSettings_Click(object sender, RoutedEventArgs e) => OpenPath("ms-settings:windowsupdate-optionalupdates");

    private async void Run(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _busy = false;
        }
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, "Monoblock Care", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private static void OpenPath(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        _timer.Stop();
        _hw.Close();
    }
}
