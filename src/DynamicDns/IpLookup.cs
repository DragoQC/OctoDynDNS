using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace DynamicDns;

internal static class IpLookup
{
    private static readonly IPNetwork[] Excluded = Array.ConvertAll(
        [
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
            "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24",
            "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
            "224.0.0.0/4", "240.0.0.0/4"
        ], (string cidr) => IPNetwork.Parse(cidr));

    public static bool IsIPv4(string? value) =>
        IPAddress.TryParse(value, out IPAddress? ip) &&
        ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == value;

    public static bool IsPublic(string? value)
    {
        if (!IsIPv4(value)) return false;
        IPAddress ip = IPAddress.Parse(value!);
        return !Excluded.Any((IPNetwork network) => network.Contains(ip));
    }

    public static async Task<string> ReadAsync(HttpClient http, Settings settings, CancellationToken token)
    {
        bool router = settings.Source == IpSource.Router;
        using HttpRequestMessage request = new(HttpMethod.Get, router ? settings.RouterUrl : settings.PublicUrl);
        if (router && settings.Auth == RouterAuth.ApiKey)
            request.Headers.Add("X-API-Key", settings.RouterKey);
        if (router && settings.Auth == RouterAuth.Bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.RouterKey);
        using HttpResponseMessage response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync(token);
        string address = router ? Extract(body, settings.JsonPath) : body.Trim();
        if (!IsPublic(address)) throw new SyncException(Problem.Address);
        return address;
    }

    private static string Extract(string body, string path)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement current = document.RootElement;
        if (path == "wan-health")
        {
            // A site health response contains several subsystems in no guaranteed order.
            if (current.GetProperty("meta").GetProperty("rc").GetString() != "ok")
                throw new SyncException(Problem.Path);
            JsonElement[] wan = current.GetProperty("data").EnumerateArray()
                .Where((JsonElement item) => item.GetProperty("subsystem").GetString() == "wan").ToArray();
            if (wan.Length != 1 || wan[0].GetProperty("status").GetString() != "ok")
                throw new SyncException(Problem.Path);
            return wan[0].GetProperty("wan_ip").GetString() ?? "";
        }
        foreach (string part in path.Split('.'))
        {
            if (current.ValueKind == JsonValueKind.Array && int.TryParse(part, out int index) &&
                index >= 0 && index < current.GetArrayLength())
                current = current[index];
            else if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                throw new SyncException(Problem.Path);
        }
        return current.GetString() ?? "";
    }
}
