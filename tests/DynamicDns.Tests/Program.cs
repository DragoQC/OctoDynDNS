using System.Net;
using System.Text.Json;
using DynamicDns;
using DynamicDns.Providers;

string directory = Path.Combine(Path.GetTempPath(), $"ddns-{Guid.NewGuid():N}");
StateStore store = new(directory);
int passed = 0;
void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {name}");
    passed++;
}

static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
static Settings Example() => new()
{
    Endpoint = "https://provider.example/api/json/v3",
    Key = "fixture-user",
    Secret = "fixture-secret",
    Entries = ["home.example.org"],
    PublicUrl = "https://ip.example/",
    RouterUrl = "https://router.example/health",
    Auth = RouterAuth.ApiKey,
    RouterKey = "router-key",
    Automatic = true
};

try
{
    foreach (string invalid in new[] { "127.0.0.1", "10.1.1.1", "172.16.0.1", "192.168.1.1", "0.0.0.0",
        "100.64.0.1", "100.127.255.255", "169.254.0.1", "192.0.2.1", "198.18.0.1", "198.51.100.1",
        "203.0.113.1", "224.0.0.1", "240.0.0.1", "2001:db8::1", "1.2", "010.2.3.4", "12345", "bad" })
        Require(!IpLookup.IsPublic(invalid), $"reject {invalid}");
    Require(IpLookup.IsPublic("8.8.8.8"), "public IPv4");
    Require(!new Settings().Automatic, "monitor by default");

    Settings saved = Example().Prepare();
    store.Save("settings.json", saved);
    string config = Path.Combine(directory, "settings.json");
    if (!OperatingSystem.IsWindows())
        Require(File.GetUnixFileMode(config) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "private state");
    Settings edit = store.LoadSettings()!.ForEditing();
    Require(edit.Secret == "" && edit.Key == "" && edit.RouterKey == "", "redacted editor");
    Require(edit.Prepare(saved).Secret == saved.Secret, "unchanged endpoint preserves secrets");
    edit.AddEntry("  *.EXAMPLE.org.  ");
    Require(edit.Entries[1] == "*.example.org" && saved.Entries.Count == 1, "names normalized, drafts isolated");
    foreach (string invalid in new[] { "*.example.ORG", "a.*.org", "x*.example.org", "*", "a..org", "127.0.0.1", "@", "*.com", "example.org.." })
    {
        try
        {
            edit.AddEntry(invalid);
            throw new Exception("invalid entry accepted");
        }
        catch (SyncException error) { Require(error.Reason is Problem.Duplicate or Problem.Hostname, "invalid or duplicate entry"); }
    }
    File.WriteAllText(config, """{"domain":"example.org","record":"@","key":"test","secret":"fixture","endpoint":"https://dns.test","automatic":true}""");
    Require(store.LoadSettings() is { Entries: ["example.org"], Automatic: false }, "legacy apex import in monitor mode");
    foreach (string url in new[] { "http://example.org", "https://user:password@example.org", "https://example.org/?token=x", "https://other.example" })
    {
        edit.Endpoint = url;
        try
        {
            edit.Prepare(saved);
            throw new InvalidOperationException("unsafe credential reuse");
        }
        catch (SyncException e) { Require(e.Reason is Problem.Credentials or Problem.Endpoint, "endpoint isolation"); }
    }

    const string row = """{"name":"home.example.org","id":"42","type":"A","content":"1.1.1.1","ttl":"600"}""";
    foreach (IpSource source in Enum.GetValues<IpSource>())
        foreach (DnsApi api in new[] { DnsApi.JsonV3, DnsApi.RestV4 })
        {
            Settings settings = Example();
            settings.Source = source;
            settings.Api = api;
            settings.JsonPath = "data.0.ip";
            string raw = "8.8.8.8";
            string json = """{"data":[{"ip":"8.8.8.8"}]}""";
            string records = row;
            bool rejected = false;
            bool timedOut = false;
            int writes = 0;
            int reads = 0;
            using HttpClient ip = new(new FakeHandler((HttpRequestMessage request) =>
            {
                Require(!request.Headers.Contains("X-Secret-API-Key"), "no DNS secrets on IP lookup");
                if (source == IpSource.Public)
                {
                    Require(!request.Headers.Contains("X-API-Key"), "anonymous public lookup");
                    return Reply(raw);
                }
                Require(request.Headers.GetValues("X-API-Key").Single() == "router-key", "router auth");
                return Reply(json);
            }));
            using HttpClient dns = new(new FakeHandler((HttpRequestMessage request) =>
            {
                bool v3 = api == DnsApi.JsonV3;
                Require(v3 ? request.Headers.GetValues("X-Secret-API-Key").Single() == settings.Secret :
                    request.Headers.Authorization?.ToString() == "Bearer fixture-secret", "provider auth");
                if (timedOut) throw new TaskCanceledException();
                if (request.RequestUri!.Query == (v3 ? "?domain=home.example.org" : "?name=home.example.org"))
                    return Reply(v3 ? """{"status":"SUCCESS","domains":[]}""" : """{"success":true,"result":[]}""");
                if (request.RequestUri.Query == (v3 ? "?domain=example.org" : "?name=example.org"))
                    return Reply(v3 ? """{"status":"SUCCESS","domains":[{"domain":"example.org","apiAccess":"1"}]}""" :
                        """{"success":true,"result":[{"id":"zone","name":"example.org","status":"active"}]}""");
                if (request.Method == HttpMethod.Get)
                {
                    reads++;
                    Require(request.RequestUri!.PathAndQuery.EndsWith(v3 ? "/dns/retrieveByNameType/example.org/A/home"
                        : "/zones/zone/dns_records?type=A&name=home.example.org&per_page=2", StringComparison.Ordinal), "lookup path");
                    return Reply(v3 ? $$"""{"status":"SUCCESS","records":[{{records}}]}""" :
                        $$"""{"success":true,"result":[{{records}}]}""");
                }
                writes++;
                Require(request.Method == (v3 ? HttpMethod.Post : HttpMethod.Patch), "edit method");
                Require(request.RequestUri!.AbsolutePath.EndsWith("/42", StringComparison.Ordinal), "edit by ID");
                Require(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult() == """{"content":"8.8.8.8"}""", "content only");
                if (rejected) return Reply("""{"status":"ERROR","success":false,"message":"fixture-secret"}""");
                return Reply(v3 ? """{"status":"SUCCESS"}""" : """{"success":true,"result":{"id":"42","content":"8.8.8.8"}}""");
            }));
            IDnsProvider provider = api == DnsApi.JsonV3 ? new JsonV3(dns, settings) : new RestV4(dns, settings);
            async Task<SyncResult> Run(bool preview = false) =>
                (await DnsUpdater.CheckAsync(settings, ip, provider, preview, CancellationToken.None)).Entries.Single();
            Require((await Run(true)).Outcome == Outcome.WouldUpdate && writes == 0, "read-only test");
            settings.Automatic = false;
            Require((await Run()).Outcome == Outcome.WouldUpdate && writes == 0, "monitor");
            settings.Automatic = true;
            Require((await Run()).Outcome == Outcome.Updated && writes == 1, "changed");
            records = row.Replace("1.1.1.1", "8.8.8.8");
            Require((await Run()).Outcome == Outcome.Unchanged && writes == 1, "unchanged");
            foreach (string invalid in new[] { "", $"{row},{row}", row.Replace("home.", "other."), row.Replace("\"A\"", "\"AAAA\""), row.Replace("1.1.1.1", "bad") })
            {
                records = invalid;
                Require((await Run()).Problem == (invalid == "" ? Problem.Missing : Problem.Record) && writes == 1, "ambiguous or invalid record");
            }
            records = row;
            rejected = true;
            SyncResult error = await Run();
            Require(error.Problem == Problem.Provider && !JsonSerializer.Serialize(error).Contains("fixture-secret"), "sanitized rejection");
            rejected = false;
            timedOut = true;
            Require((await Run()).Problem == Problem.Timeout, "timeout");
            timedOut = false;
            Require((await Run()).Outcome == Outcome.Updated && writes == 3, "recovery");
            int prior = reads;
            raw = "100.64.1.1";
            json = """{"data":[{"ip":"100.64.1.1"}]}""";
            Require((await Run()).Problem == Problem.Address && reads == prior, "invalid WAN stops before DNS");
            if (source == IpSource.Router)
            {
                settings.JsonPath = "wan-health";
                json = """{"meta":{"rc":"ok"},"data":[{"subsystem":"lan"},{"subsystem":"wan","wan_ip":"1.1.1.1","status":"ok"}]}""";
                Require((await Run()).Outcome == Outcome.Unchanged, "healthy WAN");
                json = json.Replace("\"status\":\"ok\"", "\"status\":\"error\"");
                Require((await Run()).Problem == Problem.Path, "offline WAN");
            }
        }

    Settings batch = Example();
    batch.Entries = ["example.org", "*.example.org", "missing.example.org", "slow.example.org",
        "blocked.net", "off.example.org", "*.sub.example.co.uk", "example.net"];
    bool recover = false;
    int lookups = 0;
    List<string> edits = [];
    using HttpClient sourceClient = new(new FakeHandler((HttpRequestMessage request) =>
    {
        lookups++;
        return Reply("8.8.8.8");
    }));
    using HttpClient batchClient = new(new FakeHandler((HttpRequestMessage request) =>
    {
        string path = request.RequestUri!.PathAndQuery.Replace("/api/json/v3", "");
        if (path.StartsWith("/domain/listAll?domain=", StringComparison.Ordinal))
        {
            string candidate = path.Split('=')[1];
            if (candidate == "off.example.org" && !recover)
                return Reply("""{"status":"SUCCESS","domains":[{"domain":"off.example.org","apiAccess":0}]}""");
            if (candidate is "example.org" or "example.net" or "blocked.net" or "example.co.uk" or "sub.example.co.uk")
                return Reply($$"""{"status":"SUCCESS","domains":[{"domain":"{{candidate}}","apiAccess":1}]}""");
            return Reply("""{"status":"SUCCESS","domains":[]}""");
        }
        if (path.StartsWith("/dns/edit/", StringComparison.Ordinal))
        {
            edits.Add(path);
            if (!recover && path == "/dns/edit/example.org/2")
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"status":"ERROR","code":"INSUFFICIENT_SCOPE","message":"fixture-secret"}""")
                };
            return Reply("""{"status":"SUCCESS"}""");
        }
        if (path == "/dns/retrieveByNameType/blocked.net/A/" && !recover)
            return Reply("""{"status":"ERROR","code":"API_ACCESS_DISABLED","message":"fixture-secret"}""");
        if (path == "/dns/retrieveByNameType/example.org/A/slow" && !recover) throw new TaskCanceledException();
        if (path == "/dns/retrieveByNameType/example.org/A/missing" && !recover)
            return Reply("""{"status":"SUCCESS","records":[]}""");
        (string name, int id) = path switch
        {
            "/dns/retrieveByNameType/example.org/A/" => ("example.org", 1),
            "/dns/retrieveByNameType/example.org/A/*" => ("*.example.org", 2),
            "/dns/retrieveByNameType/example.org/A/missing" => ("missing.example.org", 3),
            "/dns/retrieveByNameType/example.org/A/slow" => ("slow.example.org", 4),
            "/dns/retrieveByNameType/blocked.net/A/" => ("blocked.net", 5),
            "/dns/retrieveByNameType/example.org/A/off" => ("off.example.org", 6),
            "/dns/retrieveByNameType/sub.example.co.uk/A/*" => ("*.sub.example.co.uk", 7),
            "/dns/retrieveByNameType/example.net/A/" => ("example.net", 8),
            _ => throw new Exception($"unexpected path: {path}")
        };
        string current = recover || id == 1 ? "8.8.8.8" : "1.1.1.1";
        return Reply($$"""{"status":"SUCCESS","records":[{"type":"A","name":"{{name}}","id":{{id}},"content":"{{current}}"}]}""");
    }));
    Task<CheckReport> CheckBatch(bool preview) =>
        DnsUpdater.CheckAsync(batch, sourceClient, new JsonV3(batchClient, batch), preview, CancellationToken.None);
    CheckReport previewReport = await CheckBatch(true);
    Require(previewReport.Failures == 4 && edits.Count == 0 && lookups == 1, "one IP lookup, preview has no writes");
    CheckReport mixed = await CheckBatch(false);
    Require(mixed.Entries.Length == 8 && mixed.Failures == 5 && !mixed.Healthy, "partial failure");
    Require(mixed.Entries[1] is
    {
        Stage: Stage.Update, DnsIp: "1.1.1.1", PublicIp: "8.8.8.8",
        HttpStatus: 403, Code: "INSUFFICIENT_SCOPE", Problem: Problem.Scope
    }, "failed edit with safe provider code");
    Require(mixed.Entries[2].Problem == Problem.Missing && mixed.Entries[3].Problem == Problem.Timeout, "independent errors");
    Require(mixed.Entries[4].Problem == Problem.AccessDisabled && mixed.Entries[5].Problem == Problem.AccessDisabled,
        "disabled zones do not fall back to parents");
    Require(edits is ["/dns/edit/example.org/2", "/dns/edit/sub.example.co.uk/7", "/dns/edit/example.net/8"],
        "wildcard and independent zones by record ID");
    Require(!JsonSerializer.Serialize(mixed).Contains("fixture-secret"), "no raw API response in report");
    ServiceStatus status = new(true, null, null, []);
    status = status.Append(mixed);
    recover = true;
    CheckReport retry = await CheckBatch(false);
    status = status.Append(retry);
    Require(retry.Healthy && lookups == 3 && edits.Count == 3 && status.Healthy, "retry recovered and unchanged");
    Require(status.Find("blocked.net") is { Latest.Problem: Problem.None, History.Length: 2, LastSuccess: not null },
        "new result clears error but keeps history");
    for (int i = 0; i < 12; i++) status = status.Append(retry);
    Require(status.Entries.All((EntryStatus entry) => entry.History.Length == 10), "bounded history");
    Require(status.Configure(saved, true).Find("blocked.net") is null, "removed entries leave status");

    batch.Entries = ["example.org"];
    using HttpClient advisoryClient = new(new FakeHandler((HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath switch
        {
            "/api/json/v3/domain/listAll" => Reply("""{"status":"SUCCESS","domains":[{"domain":"example.org","apiAccess":1}]}"""),
            "/api/json/v3/dns/retrieveByNameType/example.org/A/" => Reply("""{"status":"SUCCESS","records":[{"type":"A","name":"example.org","id":2,"content":"1.1.1.1"}]}"""),
            "/api/json/v3/dns/edit/example.org/2" => Reply("""{"status":"SUCCESS","warnings":["fixture-secret"]}"""),
            _ => throw new Exception("unexpected request")
        }));
    CheckReport advisory = await DnsUpdater.CheckAsync(batch, sourceClient, new JsonV3(advisoryClient, batch), false, CancellationToken.None);
    Require(advisory.Healthy && advisory.Entries is [{ Problem: Problem.Warning, Outcome: Outcome.Updated }] &&
        status.Append(advisory).Entries[0].LastSuccess == advisory.Entries[0].CheckedAt &&
        !JsonSerializer.Serialize(advisory).Contains("fixture-secret"), "accepted advisory, redacted and counted as success");

    Settings dyn = Example();
    dyn.Api = DnsApi.DynDns2;
    int submissions = 0;
    int verified = 0;
    string answer = "good 8.8.8.8";
    string lookupAnswer = """{"status":"SUCCESS","records":[]}""";
    using HttpClient client = new(new FakeHandler((HttpRequestMessage request) =>
    {
        Require(request.Headers.Authorization?.Scheme == "Basic", "basic auth");
        if (request.RequestUri!.PathAndQuery == "/records?type=A&name=home.example.org")
        {
            verified++;
            return Reply(lookupAnswer);
        }
        submissions++;
        Require(request.RequestUri!.Query == "?hostname=home.example.org&myip=8.8.8.8", "explicit hostname and IP");
        return Reply(answer);
    }));
    foreach (string url in new[] { "", dyn.Endpoint, dyn.Endpoint + "/", "https://other.example/records", "https://provider.example:8443/read" })
    {
        dyn.RecordUrl = url;
        try
        {
            dyn.Prepare();
            throw new Exception("unsafe lookup URL");
        }
        catch (SyncException error) { Require(error.Reason == Problem.RecordUrl, "separate verified read endpoint"); }
    }
    dyn.RecordUrl = "";
    store.Save(StateStore.ConfigFile, dyn);
    Require(store.LoadSettings() is { Automatic: false, ResolverOnly: true, Secret: "" }, "resolver-only import disables edits");
    dyn.RecordUrl = "https://provider.example/records";
    dyn = dyn.Prepare();
    Task<CheckReport> CheckDyn(bool preview) => DnsUpdater.CheckAsync(dyn, sourceClient, new DynDns2(client, dyn, store), preview, CancellationToken.None);
    Require((await CheckDyn(false)).Entries[0].Problem == Problem.Missing && submissions == 0, "no update for missing record");
    lookupAnswer = """{"status":"SUCCESS","records":[{"name":"other.example.org","type":"A","content":"1.1.1.1"}]}""";
    Require((await CheckDyn(false)).Entries[0].Problem == Problem.Record && submissions == 0, "no update for a different name");
    lookupAnswer = lookupAnswer.Replace("other.", "home.");
    Require((await CheckDyn(true)).Entries[0].Outcome == Outcome.WouldUpdate && submissions == 0, "preview never calls the edit URL");
    Require((await CheckDyn(false)).Entries[0].Outcome == Outcome.Updated && submissions == 1 && verified == 4, "verified DynDNS2 update");
    AddressRecord dynRecord = new("home.example.org", "1.1.1.1");
    lookupAnswer = lookupAnswer.Replace("1.1.1.1", "8.8.8.8");
    Require((await CheckDyn(false)).Entries[0].Outcome == Outcome.Unchanged && verified == 5 && submissions == 1, "read again during cooldown");
    foreach (string reply in new[] { "good 8.8.8.8", "badauth", "911", "good 1.1.1.1" })
    {
        answer = reply;
        if (reply != "good 8.8.8.8") dyn.Endpoint += "/another";
        try
        {
            await new DynDns2(client, dyn, new StateStore(directory)).UpdateAsync(dynRecord, "8.8.8.8", CancellationToken.None);
            throw new InvalidOperationException("expected backoff or failure");
        }
        catch (SyncException e) { Require(e.Reason is Problem.Wait or Problem.Rejected, "DynDNS2 rejected/backoff"); }
    }
    Require(submissions == 4, "DynDNS2 restart suppression");
    dyn.Entries = ["*.example.org"];
    CheckReport wildcard = await DnsUpdater.CheckAsync(dyn, sourceClient, new DynDns2(client, dyn, store), false, CancellationToken.None);
    Require(wildcard.Entries[0].Problem == Problem.Wildcard && submissions == 4, "DynDNS2 refuses unverifiable wildcards");
    Console.WriteLine($"Passed {passed} assertions. No external requests.");
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, true);
}

internal sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(reply(request));
}
