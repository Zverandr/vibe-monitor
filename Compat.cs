#if NETFRAMEWORK
using System;

namespace System.Runtime.CompilerServices
{
    // Нужен компилятору для init-свойств и record-типов при сборке под .NET Framework.
    internal static class IsExternalInit
    {
    }
}

namespace CpuRamMonitor
{
    internal static class NetFrameworkCompat
    {
        // В .NET Framework у string нет перегрузки Contains с StringComparison.
        public static bool Contains(this string text, string value, StringComparison comparison)
            => text.IndexOf(value, comparison) >= 0;
    }
}
#endif
