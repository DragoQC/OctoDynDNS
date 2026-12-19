using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace DynamicDns.Providers;

internal sealed class DynDns2(HttpClient http, Settings settings, StateStore store) : IDnsProvider
{
    private const string StateFile = "receipts.json";
    private readonly Dictionary<string, Receipt> receipts = settings.ResolverOnly ? [] :
        store.Load<Dictionary<string, Receipt>>(StateFile) ?? [];

    private Receipt? Recent(string name) =>
        receipts.TryGetValue(name, out Receipt? last) && last.Endpoint == settings.Endpoint &&
        last.Until > DateTimeOffset.UtcNow ? last : null;

    private void Remember(string name, string? ip)
    {
        receipts[name] = new Receipt(settings.Endpoint, ip, DateTimeOffset.UtcNow.AddMinutes(30));
        store.Save(StateFile, receipts);
    }

    public async Task<AddressRecord> ReadAsync(string name, CancellationToken token)
    {
        if (name.StartsWith("*.", StringComparison.Ordinal)) throw new SyncException(Problem.Wildcard);
        if (!settings.ResolverOnly)
        {
            // DynDNS2 has no read operation. Only the separate record API can verify an edit.
            using HttpRequestMessage request = Request($"{settings.RecordUrl}?type=A&name={name}");
            using HttpResponseMessage response = await http.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            Lookup? reply = await response.Content.ReadFromJsonAsync<Lookup>(token);
            if (reply?.Status != "SUCCESS") throw new SyncException(Problem.Provider, (int)response.StatusCode);
            if (reply.Records is []) throw new SyncException(Problem.Missing);
            if (reply.Records is not [{ Type: "A" } row] ||
                !string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase) || !IpLookup.IsIPv4(row.Content))
                throw new SyncException(Problem.Record);
            return new AddressRecord(name, row.Content);
        }

        // A resolver answer is useful for monitoring, but can be synthesized by a wildcard or alias.
        if (settings.Automatic) throw new SyncException(Problem.RecordUrl);
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(name + ".", AddressFamily.InterNetwork, token);
            if (addresses.Length == 0) throw new SyncException(Problem.Missing);
            if (addresses is not [IPAddress address]) throw new SyncException(Problem.Record);
            return new AddressRecord(name, address.ToString());
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new SyncException(Problem.Missing);
        }
    }

    public async Task<EditResult> UpdateAsync(AddressRecord record, string address, CancellationToken token)
    {
        if (settings.ResolverOnly) throw new SyncException(Problem.RecordUrl);
        string id = record.Id;
        Receipt? last = Recent(id);
        if (last is not null && (last.ConfirmedIp is null || last.ConfirmedIp == address))
            throw new SyncException(Problem.Wait);

        using HttpRequestMessage request = Request($"{settings.Endpoint}?hostname={id}&myip={address}");
        Remember(id, null);
        using HttpResponseMessage response = await http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new SyncException(Problem.Rejected, (int)response.StatusCode);
        response.EnsureSuccessStatusCode();
        string body = (await response.Content.ReadAsStringAsync(token)).Trim();
        if (body is "911" or "dnserr") throw new SyncException(Problem.Wait, 200, body);
        if (body is "badauth" or "nohost" or "badagent" or "abuse" or "notfqdn" or "badip")
            throw new SyncException(Problem.Rejected, 200, body);
        if (body != $"good {address}" && body != $"nochg {address}")
            throw new SyncException(Problem.Rejected);
        Remember(id, address);
        return EditResult.Accepted;
    }

    private HttpRequestMessage Request(string url)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        string credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Key}:{settings.Secret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.UserAgent.ParseAdd("OctoDynDNS/1.0");
        return request;
    }

    private sealed record Lookup(string Status, Row?[]? Records);
    private sealed record Row(string Name, string Type, string Content);
    private sealed record Receipt(string Endpoint, string? ConfirmedIp, DateTimeOffset Until);
}
