using System.Globalization;
using System.Text.Json;

namespace DynamicDns.Providers;

internal sealed class JsonV3 : IDnsProvider
{
    private readonly HttpClient http;
    private readonly Settings settings;
    private readonly ZoneResolver zones;

    public JsonV3(HttpClient http, Settings settings)
    {
        this.http = http;
        this.settings = settings;
        zones = new ZoneResolver(FindZoneAsync);
    }

    private async Task<string?> FindZoneAsync(string candidate, CancellationToken token)
    {
        // Exact-name filtering returns at most one result, including opted-out zones.
        using HttpRequestMessage request = new(HttpMethod.Get, $"{settings.Endpoint}/domain/listAll?domain={candidate}");
        Reply reply = await SendAsync(request, token);
        if (reply.Domains is []) return null;
        if (reply.Domains is not [{ } zone] || !string.Equals(zone.Domain, candidate, StringComparison.OrdinalIgnoreCase))
            throw new SyncException(Problem.Zone);
        if (zone.ApiAccess == 0) throw new SyncException(Problem.AccessDisabled);
        return candidate;
    }

    public async Task<AddressRecord> ReadAsync(string name, CancellationToken token)
    {
        string zone = await zones.ResolveAsync(name, token);
        string label = name == zone ? "" : name[..^(zone.Length + 1)];
        using HttpRequestMessage request = new(HttpMethod.Get,
            $"{settings.Endpoint}/dns/retrieveByNameType/{zone}/A/{label}");
        Reply reply = await SendAsync(request, token);
        if (reply.Records is []) throw new SyncException(Problem.Missing);
        if (reply.Records is not [{ Type: "A", Id: > 0 } record] ||
            !string.Equals(record.Name, name, StringComparison.OrdinalIgnoreCase))
            throw new SyncException(Problem.Record);
        return new AddressRecord(record.Id.ToString(CultureInfo.InvariantCulture), record.Content, zone);
    }

    public async Task<EditResult> UpdateAsync(AddressRecord record, string address, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"{settings.Endpoint}/dns/edit/{record.Zone}/{record.Id}");
        request.Content = JsonContent.Create(new ContentEdit(address));
        Reply reply = await SendAsync(request, token);
        return reply.Warnings is { Length: > 0 } ? EditResult.AcceptedWithWarning : EditResult.Accepted;
    }

    private async Task<Reply> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.Add("X-API-Key", settings.Key);
        request.Headers.Add("X-Secret-API-Key", settings.Secret);
        using HttpResponseMessage response = await http.SendAsync(request, token);
        Reply? reply;
        try
        {
            reply = await response.Content.ReadFromJsonAsync<Reply>(token);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
        if (response.IsSuccessStatusCode && reply?.Status == "SUCCESS") return reply;

        // Never forward provider messages: they can contain account names or credentials.
        Problem? reason = reply?.Code switch
        {
            "API_ACCESS_DISABLED" => Problem.AccessDisabled,
            "DOMAIN_NOT_ALLOWED" => Problem.DomainDenied,
            "INSUFFICIENT_SCOPE" => Problem.Scope,
            "IP_NOT_ALLOWED" => Problem.IpDenied,
            "INVALID_API_KEYS_001" or "API_KEY_REQUIRED" or "INVALID_TOKEN" => Problem.Unauthorized,
            "RATE_LIMIT_EXCEEDED" => Problem.RateLimit,
            "DOMAIN_NOT_FOUND" or "INVALID_DOMAIN" => Problem.Zone,
            "DOMAIN_NOT_ACTIVE" or "DOMAIN_EXPIRED" => Problem.Inactive,
            "INVALID_RECORD_ID" or "RECORD_NOT_FOUND" => Problem.Missing,
            "RECORD_CONFLICT" => Problem.Record,
            _ => null
        };
        if (reason.HasValue) throw new SyncException(reason.Value, (int)response.StatusCode, reply?.Code);
        response.EnsureSuccessStatusCode();
        throw new SyncException(Problem.Provider, (int)response.StatusCode);
    }

    private sealed record Zone(string Domain, int? ApiAccess);
    private sealed record Row(long Id, string Name, string Type, string Content);
    private sealed record Reply(string? Status, string? Code, Row?[]? Records, Zone?[]? Domains, string[]? Warnings);
}
