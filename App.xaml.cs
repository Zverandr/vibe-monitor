using System.Diagnostics;
using System.Threading;
using System.Windows;

namespace CpuRamMonitor;

public partial class App : Application
{
    private const string MutexName = @"Local\CpuRamMonitor.SingleInstance";

    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = AcquireInstanceMutex();
        if (_instanceMutex is null)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// Не позволяем запустить виджет дважды. Если уже работает экземпляр без прав
    /// администратора (например, от версии до повышения прав), закрываем его и
    /// забираем виджет себе — иначе новый запуск молча завершился бы.
    /// </summary>
    private static Mutex? AcquireInstanceMutex()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            var mutex = new Mutex(true, MutexName, out bool created);
            if (created)
            {
                return mutex;
            }

            mutex.Dispose();

            if (attempt == 0)
            {
                CloseOtherInstances();
            }

            Thread.Sleep(200);
        }

        return null;
    }

    private static void CloseOtherInstances()
    {
        foreach (Process process in Process.GetProcessesByName("CpuRamMonitor"))
        {
            if (process.Id == Process.GetCurrentProcess().Id)
            {
                continue;
            }

            try
            {
                // Сначала просим закрыться по-хорошему: так виджет сохранит позицию.
                if (!process.CloseMainWindow() || !process.WaitForExit(2000))
                {
                    process.Kill();
                }
            }
            catch
            {
                // Процесс уже завершился или недоступен — не мешаем запуску.
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
