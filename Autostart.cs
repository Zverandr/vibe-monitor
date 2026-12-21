using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace CpuRamMonitor;

/// <summary>
/// Автозапуск при входе в систему.
/// Приложение требует прав администратора, поэтому используется задача планировщика
/// с наивысшими правами: она запускает виджет при входе без запроса UAC.
/// Запись в HKCU\...\Run осталась запасным вариантом и для миграции со старых версий
/// (такой запуск каждый раз показывает запрос UAC).
/// </summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CpuRamMonitor";
    private const string TaskName = "CpuRamMonitor";

    public static bool IsEnabled() => TaskExists() || RunValueExists();

    public static void Set(bool enabled)
    {
        if (enabled)
        {
            if (CreateTask())
            {
                // Запись в Run больше не нужна: она давала бы лишний запрос UAC.
                RemoveRunValue();
            }
            else
            {
                WriteRunValue();
            }
        }
        else
        {
            DeleteTask();
            RemoveRunValue();
        }
    }

    /// <summary>
    /// Переносит автозапуск из HKCU\Run (версия без прав администратора)
    /// в задачу планировщика, чтобы при входе не появлялся запрос UAC.
    /// </summary>
    public static void MigrateFromRunKey()
    {
        if (!RunValueExists())
        {
            return;
        }

        if (CreateTask())
        {
            RemoveRunValue();
        }
    }

    private static bool CreateTask()
    {
        string exe = ExecutablePath ?? string.Empty;
        if (exe.Length == 0)
        {
            return false;
        }

        // Задача от имени текущего пользователя, только при его входе,
        // с наивысшими правами — запуск без UAC.
        return RunSchtasks(
            "/Create",
            "/TN", TaskName,
            "/TR", exe,
            "/SC", "ONLOGON",
            "/RL", "HIGHEST",
            "/F") == 0;
    }

    private static void DeleteTask() => RunSchtasks("/Delete", "/TN", TaskName, "/F");

    private static bool TaskExists() => RunSchtasks("/Query", "/TN", TaskName) == 0;

    private static bool RunValueExists()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            string exe = ExecutablePath ?? string.Empty;
            if (key is null || exe.Length == 0)
            {
                return;
            }

            key.SetValue(ValueName, $"\"{exe}\"");
        }
        catch
        {
            // Политика безопасности может запрещать запись в реестр — не падаем.
        }
    }

    private static void RemoveRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Нечего удалять или запись запрещена — не критично.
        }
    }

    /// <summary>Запускает schtasks.exe и возвращает код возврата (-1 при сбое).</summary>
    private static int RunSchtasks(params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in arguments)
            {
                if (startInfo.Arguments.Length > 0)
                {
                    startInfo.Arguments += " ";
                }

                startInfo.Arguments += QuoteArgument(argument);
            }

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return -1;
            }

            // Дочитываем потоки, чтобы процесс не завис на заполненном буфере.
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(10_000))
            {
                try
                {
                    process.Kill();
                }
                catch
                {
                    // Процесс уже завершился.
                }

                return -1;
            }

            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Полный путь к запущенному exe (в .NET Framework нет Environment.ProcessPath).</summary>
    private static string? ExecutablePath
    {
        get
        {
            try
            {
                using Process process = Process.GetCurrentProcess();
                return process.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Оборачивает аргумент в кавычки по правилам Windows, если это нужно.</summary>
    private static string QuoteArgument(string argument)
    {
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = argument.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
        if (!needsQuotes)
        {
            return argument;
        }

        var result = new StringBuilder(argument.Length + 2);
        result.Append('"');
        int backslashes = 0;

        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }

            result.Append('\\', backslashes);
            backslashes = 0;
            result.Append(c);
        }

        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }
}
