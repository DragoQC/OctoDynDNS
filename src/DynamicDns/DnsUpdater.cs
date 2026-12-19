using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DynamicDns.Providers;

namespace DynamicDns;

internal enum Problem
{
    None, Settings, Hostname, Duplicate, NoEntries, Endpoint, Zone, Credentials, SourceUrl, RouterKey, Path,
    Certificate, Address, Record, Missing, Provider, Warning, Wait, Rejected, SourceConnection, DnsConnection,
    Timeout, Storage, AccessDisabled, DomainDenied, Scope, IpDenied, Unauthorized, RateLimit, Inactive, Wildcard, RecordUrl
}

internal enum Outcome { Failed, Unchanged, WouldUpdate, Updated }
internal enum Stage { Source, Lookup, Update }

internal sealed class SyncException(Problem reason, int? httpStatus = null, string? code = null) : Exception(reason.ToString())
{
    public Problem Reason { get; } = reason;
    public int? HttpStatus { get; } = httpStatus;
    public string? Code { get; } = code;
}

internal sealed record SyncResult(string Name, Outcome Outcome, string? PublicIp, string? DnsIp, Stage Stage,
    Problem Problem = Problem.None, int? HttpStatus = null, string? Code = null)
{
    public DateTimeOffset CheckedAt { get; } = DateTimeOffset.UtcNow;
}

internal sealed record CheckReport(string? PublicIp, SyncResult[] Entries)
{
    public DateTimeOffset CheckedAt { get; } = DateTimeOffset.UtcNow;
    public int Failures => Entries.Count((SyncResult entry) => entry.Outcome == Outcome.Failed);
    public bool Healthy => Entries.Length > 0 && Failures == 0;
}

internal sealed class DnsUpdater(StateStore store)
{
    public async Task<CheckReport> RunAsync(Settings settings, bool preview, CancellationToken token)
    {
        using HttpClient ipClient = CreateClient(settings.Source == IpSource.Router ? settings.Fingerprint : "");
        using HttpClient dnsClient = CreateClient("");
        IDnsProvider provider = settings.Api switch
        {
            DnsApi.JsonV3 => new JsonV3(dnsClient, settings),
            DnsApi.RestV4 => new RestV4(dnsClient, settings),
            DnsApi.DynDns2 => new DynDns2(dnsClient, settings, store),
            _ => throw new SyncException(Problem.Settings)
        };
        return await CheckAsync(settings, ipClient, provider, preview, token);
    }

    internal static async Task<CheckReport> CheckAsync(Settings settings, HttpClient source, IDnsProvider provider,
        bool preview, CancellationToken token)
    {
        if (settings.Entries.Count == 0) return new CheckReport(null, []);
        string address;
        try
        {
            address = await IpLookup.ReadAsync(source, settings, token);
        }
        catch (Exception error) when (IsExpected(error, token))
        {
            return new CheckReport(null, settings.Entries.Select((string name) =>
                Failure(name, Stage.Source, null, null, error)).ToArray());
        }

        List<SyncResult> results = [];
        foreach (string name in settings.Entries)
        {
            token.ThrowIfCancellationRequested();
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            string? previous = null;
            Stage stage = Stage.Lookup;
            try
            {
                AddressRecord record = await provider.ReadAsync(name, timeout.Token);
                if (!IpLookup.IsIPv4(record.Address)) throw new SyncException(Problem.Record);
                previous = record.Address;
                Outcome outcome = Outcome.Unchanged;
                Problem advisory = Problem.None;
                if (previous != address)
                {
                    outcome = Outcome.WouldUpdate;
                    if (!preview && settings.Automatic)
                    {
                        stage = Stage.Update;
                        EditResult edit = await provider.UpdateAsync(record, address, timeout.Token);
                        if (edit == EditResult.AcceptedWithWarning) advisory = Problem.Warning;
                        outcome = Outcome.Updated;
                    }
                }
                results.Add(new SyncResult(name, outcome, address, previous, stage, advisory));
            }
            catch (Exception error) when (IsExpected(error, token))
            {
                results.Add(Failure(name, stage, address, previous, error));
            }
        }
        return new CheckReport(address, results.ToArray());
    }

    private static bool IsExpected(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is SyncException or OperationCanceledException or
            HttpRequestException or SocketException or JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or IOException or UnauthorizedAccessException;

    private static SyncResult Failure(string name, Stage stage, string? ip, string? previous, Exception error)
    {
        SyncException? failure = error as SyncException;
        int? status = failure?.HttpStatus ?? (int?)(error as HttpRequestException)?.StatusCode;
        Problem problem = error switch
        {
            SyncException provider => provider.Reason,
            OperationCanceledException => Problem.Timeout,
            IOException or UnauthorizedAccessException => Problem.Storage,
            _ when stage == Stage.Source => Problem.SourceConnection,
            _ when status == 429 => Problem.RateLimit,
            _ when status == 401 => Problem.Unauthorized,
            _ when status == 403 => Problem.Scope,
            _ => Problem.DnsConnection
        };
        return new SyncResult(name, Outcome.Failed, ip, previous, stage, problem, status, failure?.Code);
    }

    private static HttpClient CreateClient(string pin)
    {
        SocketsHttpHandler handler = new() { AllowAutoRedirect = false, UseCookies = false };
        if (pin != "")
        {
            handler.SslOptions.RemoteCertificateValidationCallback =
                (object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
                    pin.Equals(certificate?.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase);
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
    }
}
