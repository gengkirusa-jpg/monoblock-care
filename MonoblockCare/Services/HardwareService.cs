using System.Globalization;
using System.IO;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace MonoblockCare.Services;

public sealed class FanChannel
{
    public ISensor ControlSensor { get; init; }
    public string Hardware { get; init; }
    public string Name { get; init; }
    public bool Selected { get; set; }
}

public sealed record Snapshot(float? CpuTemp, float? GpuTemp, float? CpuLoad, float? GpuLoad, float? RamLoad, string Fans);

public sealed class HardwareService
{
    // Пары (температура, процент оборотов): между точками скорость меняется плавно.
    public static readonly (float Temp, float Percent)[] QuietCurve = { (40, 25), (60, 40), (75, 65), (85, 100) };
    public static readonly (float Temp, float Percent)[] BalancedCurve = { (40, 35), (60, 50), (72, 75), (82, 100) };

    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,
        IsControllerEnabled = true,
        IsStorageEnabled = true
    };

    private readonly List<FanChannel> _fans = new();

    public static string LogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonoblockCare", "logs");

    public IReadOnlyList<FanChannel> Fans => _fans;

    public void Open()
    {
        _computer.Open();
        Refresh();
    }

    public void Close()
    {
        try
        {
            RestoreAllFans();
        }
        finally
        {
            _computer.Close();
        }
    }

    public void Refresh() => _computer.Accept(new UpdateVisitor());

    // Ищет управляемые вентиляторы. Видеокарты пропускаются полностью, их вентиляторы не трогаем.
    public void Rescan()
    {
        RestoreAllFans();
        _fans.Clear();

        foreach (var hw in AllHardware())
        {
            if (IsGpu(hw)) continue;

            foreach (var sensor in hw.Sensors)
            {
                if (sensor.SensorType != SensorType.Control || sensor.Control == null) continue;
                _fans.Add(new FanChannel { ControlSensor = sensor, Hardware = hw.Name, Name = sensor.Name });
            }
        }

        RestoreAllFans();
    }

    public void SetSelectedFans(float percent)
    {
        foreach (var fan in _fans)
        {
            if (!fan.Selected) continue;
            var control = fan.ControlSensor.Control;
            control.SetSoftware(Math.Clamp(percent, control.MinSoftwareValue, control.MaxSoftwareValue));
        }
    }

    public void RestoreFan(FanChannel fan)
    {
        try
        {
            fan.ControlSensor.Control.SetDefault();
        }
        catch (Exception)
        {
            // Канал мог пропасть вместе с датчиком: при восстановлении остальные всё равно важнее.
        }
    }

    public void RestoreAllFans()
    {
        foreach (var fan in _fans) RestoreFan(fan);
    }

    public static float CurvePercent(float temp, (float Temp, float Percent)[] curve)
    {
        if (temp <= curve[0].Temp) return curve[0].Percent;

        for (int i = 1; i < curve.Length; i++)
        {
            if (temp <= curve[i].Temp)
            {
                var (t0, p0) = curve[i - 1];
                var (t1, p1) = curve[i];
                return p0 + (p1 - p0) * (temp - t0) / (t1 - t0);
            }
        }

        return curve[^1].Percent;
    }

    public Snapshot Read()
    {
        var fans = AllSensors()
            .Where(s => s.SensorType == SensorType.Fan && s.Value.HasValue)
            .Select(s => $"{s.Name} {s.Value.Value:F0}");

        return new Snapshot(
            MaxOf(s => s.SensorType == SensorType.Temperature && s.Hardware.HardwareType == HardwareType.Cpu),
            MaxOf(s => s.SensorType == SensorType.Temperature && IsGpu(s.Hardware)),
            FirstOf(s => s.SensorType == SensorType.Load && s.Name == "CPU Total"),
            FirstOf(s => s.SensorType == SensorType.Load && s.Name == "GPU Core" && IsGpu(s.Hardware)),
            FirstOf(s => s.SensorType == SensorType.Load && s.Name == "Memory" && s.Hardware.HardwareType == HardwareType.Memory),
            string.Join(", ", fans));
    }

    // Текст для окна мониторинга: температуры, обороты, нагрузка и мощность по устройствам.
    public string BuildText()
    {
        var sb = new StringBuilder();
        foreach (var hw in AllHardware())
        {
            var lines = hw.Sensors
                .Where(s => s.Value.HasValue && s.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Load or SensorType.Power)
                .ToList();
            if (lines.Count == 0) continue;

            sb.AppendLine(hw.Name);
            foreach (var s in lines)
                sb.AppendLine($"   {s.Name,-28}{Format(s)}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public void WriteLog(Snapshot s)
    {
        Directory.CreateDirectory(LogDir);
        var path = Path.Combine(LogDir, DateTime.Now.ToString("yyyy-MM-dd") + ".csv");
        if (!File.Exists(path))
            File.AppendAllText(path, "Время;CPU °C;CPU %;GPU °C;GPU %;RAM %;Вентиляторы" + Environment.NewLine);

        var line = string.Join(";",
            DateTime.Now.ToString("HH:mm:ss"),
            Num(s.CpuTemp), Num(s.CpuLoad), Num(s.GpuTemp), Num(s.GpuLoad), Num(s.RamLoad),
            s.Fans);
        File.AppendAllText(path, line + Environment.NewLine);
    }

    private static string Format(ISensor s) => s.SensorType switch
    {
        SensorType.Temperature => $"{s.Value:F0} °C",
        SensorType.Fan => $"{s.Value:F0} об/мин",
        SensorType.Load => $"{s.Value:F0} %",
        _ => $"{s.Value:F1} Вт"
    };

    private static string Num(float? v) => v.HasValue ? v.Value.ToString("F0", CultureInfo.InvariantCulture) : "";

    private static bool IsGpu(IHardware hw)
    {
        for (var h = hw; h != null; h = h.Parent)
        {
            if (h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                return true;
        }
        return false;
    }

    private float? MaxOf(Func<ISensor, bool> filter)
    {
        float? max = null;
        foreach (var s in AllSensors())
        {
            if (!s.Value.HasValue || !filter(s)) continue;
            if (!max.HasValue || s.Value.Value > max.Value) max = s.Value.Value;
        }
        return max;
    }

    private float? FirstOf(Func<ISensor, bool> filter)
    {
        foreach (var s in AllSensors())
        {
            if (s.Value.HasValue && filter(s)) return s.Value;
        }
        return null;
    }

    private IEnumerable<IHardware> AllHardware()
    {
        foreach (var hw in _computer.Hardware)
        {
            foreach (var h in Flatten(hw))
                yield return h;
        }
    }

    private IEnumerable<ISensor> AllSensors()
    {
        foreach (var hw in AllHardware())
        {
            foreach (var s in hw.Sensors)
                yield return s;
        }
    }

    private static IEnumerable<IHardware> Flatten(IHardware hw)
    {
        yield return hw;
        foreach (var sub in hw.SubHardware)
        {
            foreach (var h in Flatten(sub))
                yield return h;
        }
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                sub.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }

        public void VisitParameter(IParameter parameter) { }
    }
}
