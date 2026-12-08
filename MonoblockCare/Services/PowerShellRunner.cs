using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MonoblockCare.Services;

public static class PowerShellRunner
{
    private const string Prelude =
        "try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }; " +
        "$ProgressPreference = 'SilentlyContinue'; ";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // Скрипт передаётся закодированным, поэтому кавычки и переносы строк не ломают команду.
    public static async Task<string> RunAsync(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Prelude + script));
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = Process.Start(psi);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        var output = (await stdout).Trim();
        if (process.ExitCode != 0 && output.Length == 0)
        {
            var error = (await stderr).Trim();
            throw new InvalidOperationException(
                error.Length > 0 ? error : "PowerShell завершился с ошибкой " + process.ExitCode);
        }
        return output;
    }

    // ConvertTo-Json отдаёт один объект без скобок массива, поэтому поддерживаем оба варианта.
    public static List<T> ParseList<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<T>();
        if (json.TrimStart().StartsWith("{")) json = "[" + json + "]";
        return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>();
    }

    public static T ParseObject<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
}
