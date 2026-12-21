using System.Runtime.InteropServices;

namespace CpuRamMonitor;

/// <summary>
/// Загрузка каждого логического процессора через NtQuerySystemInformation.
/// Считается так же, как в диспетчере задач: занятое время = Kernel + User − Idle.
/// </summary>
internal sealed class CpuCoreMonitor
{
    private const int SystemProcessorPerformanceInformation = 8;

    private long[] _idle = Array.Empty<long>();
    private long[] _busy = Array.Empty<long>();
    private bool _primed;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPerformance
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int infoClass,
        IntPtr buffer,
        int length,
        out int returnLength);

    /// <summary>
    /// Загрузка потоков в процентах. При первом замере возвращает null:
    /// проценты считаются по разнице с предыдущим замером.
    /// </summary>
    public double[]? Sample()
    {
        int size = Marshal.SizeOf<ProcessorPerformance>();
        int capacity = Math.Max(1, Environment.ProcessorCount);
        IntPtr buffer = Marshal.AllocHGlobal(size * capacity);

        try
        {
            int status = NtQuerySystemInformation(
                SystemProcessorPerformanceInformation,
                buffer,
                size * capacity,
                out int returned);

            if (status != 0 || returned < size)
            {
                return null;
            }

            int count = Math.Min(returned / size, capacity);
            var idle = new long[count];
            var busy = new long[count];

            for (int i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Add(buffer, i * size);
                var info = Marshal.PtrToStructure<ProcessorPerformance>(item);
                idle[i] = info.IdleTime;
                busy[i] = info.KernelTime + info.UserTime - info.IdleTime;
            }

            if (!_primed || _idle.Length != count)
            {
                _idle = idle;
                _busy = busy;
                _primed = true;
                return null;
            }

            var result = new double[count];
            for (int i = 0; i < count; i++)
            {
                long idleDelta = idle[i] - _idle[i];
                long busyDelta = busy[i] - _busy[i];
                long total = idleDelta + busyDelta;

                result[i] = total > 0
                    ? Math.Min(100, Math.Max(0, busyDelta * 100.0 / total))
                    : 0;
            }

            _idle = idle;
            _busy = busy;
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
