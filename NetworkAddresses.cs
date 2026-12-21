using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace CpuRamMonitor;

/// <summary>Состояние удалённого рабочего стола: разрешён ли и слушается ли порт 3389.</summary>
public readonly record struct RdpStatus(bool? Enabled, bool Listening);

/// <summary>
/// Сведения о локальной сети: IPv4-адрес, шлюз, DNS-серверы и имя компьютера.
/// </summary>
public readonly record struct LocalNetworkInfo(
    string? Address,
    string? Gateway,
    IReadOnlyList<string> DnsServers,
    string ComputerName,
    long LinkSpeedBitsPerSecond,
    string? AdapterName);

/// <summary>
/// Локальный IPv4-адрес машины, параметры шлюза/DNS и внешний IP,
/// как его видит провайдер. Внешний адрес узнаётся у публичного сервиса по HTTPS.
/// </summary>
public static class NetworkAddresses
{
    private static readonly HttpClient Http = CreateClient();

    // Если первый сервис недоступен, пробуем следующий.
    private static readonly string[] ExternalIpEndpoints =
    {
        "https://api.ipify.org",
        "https://ifconfig.me/ip",
        "https://icanhazip.com",
    };

    private static HttpClient CreateClient()
    {
        // На Windows 7 по умолчанию может быть выбран TLS 1.0, а публичные
        // сервисы требуют TLS 1.2 — включаем его явно.
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }
        catch
        {
            // Старый рантайм без TLS 1.2 — просто пробуем как есть.
        }

        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CpuRamMonitor/1.0");
        return client;
    }

    /// <summary>
    /// Адрес, шлюз и DNS предпочтительного интерфейса.
    /// Интерфейс со шлюзом (выход в сеть) важнее виртуального без шлюза,
    /// а физические Ethernet/Wi-Fi — важнее виртуальных.
    /// </summary>
    public static LocalNetworkInfo GetLocalNetwork()
    {
        string computerName = Environment.MachineName;

        try
        {
            NetworkInterface? best = null;
            string? bestAddress = null;
            int bestScore = int.MaxValue;

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                string? address = FindIpv4(properties);
                if (address is null)
                {
                    continue;
                }

                bool hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address is not null &&
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                int score = (hasGateway ? 0 : 10) + Rank(nic.NetworkInterfaceType);

                if (score < bestScore)
                {
                    bestScore = score;
                    best = nic;
                    bestAddress = address;
                }
            }

            if (best is null)
            {
                return new LocalNetworkInfo(null, null, Array.Empty<string>(), computerName, 0, null);
            }

            IPInterfaceProperties chosen = best.GetIPProperties();

            string? gateway = chosen.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a is not null &&
                                     a.AddressFamily == AddressFamily.InterNetwork &&
                                     !a.Equals(IPAddress.Any))
                ?.ToString();

            List<string> dns = chosen.DnsAddresses
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (dns.Count == 0)
            {
                dns = CollectDnsFromAllInterfaces();
            }

            // Скорость линка: 1 Гбит/с, 100 Мбит/с и т.п. У Wi-Fi это текущая
            // скорость соединения. -1 означает «неизвестно».
            long speed = 0;
            try
            {
                speed = best.Speed;
            }
            catch
            {
                // Некоторые виртуальные адаптеры не отдают скорость.
            }

            if (speed < 0)
            {
                speed = 0;
            }

            return new LocalNetworkInfo(bestAddress, gateway, dns, computerName, speed, best.Description);
        }
        catch
        {
            return new LocalNetworkInfo(null, null, Array.Empty<string>(), computerName, 0, null);
        }
    }

    private static string? FindIpv4(IPInterfaceProperties properties)
    {
        foreach (UnicastIPAddressInformation info in properties.UnicastAddresses)
        {
            if (info.Address.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(info.Address))
            {
                continue;
            }

            string address = info.Address.ToString();

            // 169.254.x.x — интерфейс не получил адрес от DHCP.
            if (address.StartsWith("169.254.", StringComparison.Ordinal))
            {
                continue;
            }

            return address;
        }

        return null;
    }

    private static List<string> CollectDnsFromAllInterfaces()
    {
        var result = new List<string>();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (IPAddress dns in nic.GetIPProperties().DnsAddresses)
                {
                    if (dns.AddressFamily == AddressFamily.InterNetwork &&
                        !result.Contains(dns.ToString(), StringComparer.Ordinal))
                    {
                        result.Add(dns.ToString());
                    }
                }
            }
        }
        catch
        {
            // Список DNS — вспомогательная информация, ошибки игнорируем.
        }

        return result;
    }

    private static int Rank(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx => 0,
        NetworkInterfaceType.Wireless80211 => 1,
        NetworkInterfaceType.Tunnel => 4,
        _ => 2,
    };

    /// <summary>
    /// Включён ли удалённый рабочий стол. fDenyTSConnections = 0 — RDP разрешён;
    /// дополнительно проверяем, слушает ли система порт 3389.
    /// </summary>
    public static RdpStatus GetRdpStatus()
    {
        bool? enabled = null;

        try
        {
            object? deny = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server",
                "fDenyTSConnections",
                null);

            if (deny is int value)
            {
                enabled = value == 0;
            }
            else if (deny is not null && int.TryParse(deny.ToString(), out int parsed))
            {
                enabled = parsed == 0;
            }
        }
        catch
        {
            // Политика безопасности может скрывать ветку реестра.
        }

        bool listening = false;

        try
        {
            listening = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == 3389);
        }
        catch
        {
            // Список прослушиваемых портов недоступен — остаётся только реестр.
        }

        return new RdpStatus(enabled, listening);
    }

    /// <summary>
    /// Внешний IPv4-адрес через публичный сервис. Возвращает null, если сети нет
    /// или все сервисы недоступны.
    /// </summary>
    public static async Task<string?> GetExternalIpAsync(CancellationToken cancellationToken)
    {
        foreach (string endpoint in ExternalIpEndpoints)
        {
            try
            {
                using HttpResponseMessage response = await Http
                    .GetAsync(endpoint, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                response.EnsureSuccessStatusCode();
                string text = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();

                if (IPAddress.TryParse(text, out IPAddress? parsed) &&
                    parsed.AddressFamily == AddressFamily.InterNetwork)
                {
                    return parsed.ToString();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch
            {
                // Пробуем следующий сервис.
            }
        }

        return null;
    }
}
