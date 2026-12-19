using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicDns;
using DynamicDns.Components;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

string statePath = Environment.GetEnvironmentVariable("DDNS_STATE") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "octodyndns");
StateStore store = new(statePath);
if (args.Length != 0 && args is not ["--check"])
{
    Console.Error.WriteLine("Usage: OctoDynDNS [--check]");
    return 2;
}
if (args is ["--check"])
{
    Settings? settings = store.LoadSettings();
    if (settings is null)
    {
        Console.Error.WriteLine("Save a configuration in the local web interface first.");
        return 2;
    }
    CheckReport result = await new DnsUpdater(store).RunAsync(settings, true, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } }));
    return result.Healthy ? 0 : 1;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder();
builder.Configuration.Sources.Clear();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
if (!int.TryParse(Environment.GetEnvironmentVariable("DDNS_PORT") ?? "5080", out int port) || port is < 1 or > 65535)
{
    Console.Error.WriteLine("DDNS_PORT must be between 1 and 65535.");
    return 2;
}
builder.WebHost.ConfigureKestrel((KestrelServerOptions options) => options.Listen(IPAddress.Loopback, port));
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.ConfigureHttpJsonOptions((JsonOptions options) =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<DnsUpdater>();
builder.Services.AddSingleton<DnsWorker>();
builder.Services.AddHostedService((IServiceProvider services) => services.GetRequiredService<DnsWorker>());

WebApplication app = builder.Build();
app.Use(async (HttpContext context, RequestDelegate next) =>
{
    HttpRequest request = context.Request;
    string origin = request.Headers.Origin.ToString();
    if (request.Host.Host is not ("127.0.0.1" or "localhost") ||
        (origin.Length != 0 && origin != $"http://{request.Host}") ||
        request.Headers["Sec-Fetch-Site"] == "cross-site")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapGet("/status", (DnsWorker worker) => worker.Status);
app.MapGet("/health", (DnsWorker worker) =>
    Results.StatusCode(worker.Status.Healthy ? 200 : 503));
await app.RunAsync();
return 0;
