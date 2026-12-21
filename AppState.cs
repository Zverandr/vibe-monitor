using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace CpuRamMonitor;

/// <summary>Положение окна и настройки, сохраняемые между запусками.</summary>
[DataContract]
public sealed class AppState
{
    [DataMember]
    public double? X { get; set; }

    [DataMember]
    public double? Y { get; set; }

    [DataMember]
    public bool Topmost { get; set; } = true;

    [DataMember]
    public bool SwapTemperatureZones { get; set; }

    private static string StateDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CpuRamMonitor");

    private static string StateFile => Path.Combine(StateDirectory, "state.json");

    public static AppState Load()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                using var stream = File.OpenRead(StateFile);
                var serializer = new DataContractJsonSerializer(typeof(AppState));
                return serializer.ReadObject(stream) as AppState ?? new AppState();
            }
        }
        catch
        {
            // Повреждённый файл настроек не должен мешать запуску.
        }

        return new AppState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(StateDirectory);

            using var stream = new MemoryStream();
            var serializer = new DataContractJsonSerializer(typeof(AppState));
            serializer.WriteObject(stream, this);

            // Пишем в кодировке UTF-8 без BOM, как и прежняя версия настроек.
            File.WriteAllText(StateFile, Encoding.UTF8.GetString(stream.ToArray()));
        }
        catch
        {
            // Настройки — не критичная часть, ошибки записи игнорируем.
        }
    }
}
