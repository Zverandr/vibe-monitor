using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CpuRamMonitor;

/// <summary>
/// Текстовый отчёт со всеми параметрами, которые показывает виджет.
/// Файл создаётся рядом с программой при запуске, имя — дата, сетевое имя
/// компьютера и имя пользователя Windows.
/// </summary>
internal static class ReportWriter
{
    public static string? Write(DependencyObject content)
    {
        try
        {
            DateTime now = DateTime.Now;
            string fileName = string.Join(
                "_",
                now.ToString("yyyy-MM-dd"),
                SafeName(Environment.MachineName),
                SafeName(Environment.UserName)) + ".txt";

            string path = Path.Combine(AppContext.BaseDirectory, fileName);

            var text = new StringBuilder();
            text.AppendLine("Vibe Monitor — отчёт о системе");
            text.AppendLine($"Сформирован: {now:dd.MM.yyyy HH:mm:ss}");
            text.AppendLine($"Компьютер: {Environment.MachineName}");
            text.AppendLine($"Пользователь: {Environment.UserName}");
            text.AppendLine();

            if (content is Panel panel)
            {
                foreach (UIElement child in panel.Children)
                {
                    var lines = new List<string>();
                    Collect(child, lines);

                    if (lines.Count == 0)
                    {
                        continue;
                    }

                    foreach (string line in lines)
                    {
                        text.AppendLine(line);
                    }

                    text.AppendLine();
                }
            }
            else
            {
                var lines = new List<string>();
                Collect(content, lines);
                foreach (string line in lines)
                {
                    text.AppendLine(line);
                }
            }

            File.WriteAllText(
                path,
                text.ToString().TrimEnd() + Environment.NewLine,
                new UTF8Encoding(true));

            return path;
        }
        catch
        {
            // Отчёт — вспомогательный файл; сбой записи не должен мешать виджету.
            return null;
        }
    }

    /// <summary>Обходит видимые элементы в порядке отображения и собирает текст.</summary>
    private static void Collect(DependencyObject node, List<string> lines)
    {
        if (node is UIElement element && !element.IsVisible)
        {
            return;
        }

        if (node is TextBlock block)
        {
            string text = block.Text?.Trim() ?? string.Empty;

            // «✕» — кнопка закрытия, в отчёт она не нужна.
            if (text.Length > 0 && text != "✕")
            {
                lines.Add(text.Replace("\r", " ").Replace("\n", " "));
            }

            return;
        }

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            Collect(VisualTreeHelper.GetChild(node, i), lines);
        }
    }

    /// <summary>Убирает из имени компьютера и пользователя недопустимые для файла символы.</summary>
    private static string SafeName(string? value)
    {
        if (value is null || value.Trim().Length == 0)
        {
            return "unknown";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        char[] chars = value.Trim().ToCharArray();

        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || char.IsWhiteSpace(chars[i]))
            {
                chars[i] = '_';
            }
        }

        string result = new string(chars).Trim('_', '.');
        return result.Length == 0 ? "unknown" : result;
    }
}
