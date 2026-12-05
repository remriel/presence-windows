using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Presence.Core;

namespace Presence.App;

internal sealed record LinkConfig(string Role, string Token, string? Url = null, int Port = 18769, string? BindAddress = null, string? CertificatePath = null, string? CertificatePassword = null, string? CertificatePin = null, string? PeerAddress = null)
{
    internal static LinkConfig? Read(string dir)
    {
        var path = Path.Combine(dir, "presence-link.json");
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 8192) throw new InvalidDataException("Presence Link configuration is too large.");
        var c = JsonSerializer.Deserialize<LinkConfig>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (c is null || c.Token is null || c.Token.Length != 64 || !c.Token.All(Uri.IsHexDigit))
            throw new InvalidDataException("Presence Link requires a 64-character hexadecimal pairing key.");
        if (c.Role == "host" && c.Port is >= 1024 and <= 65535)
        {
            if (c.BindAddress is null) return c;
            if (IPAddress.TryParse(c.BindAddress, out var ip) && ip.GetAddressBytes() is [100, >= 64 and <= 127, _, _] &&
                Path.IsPathFullyQualified(c.CertificatePath ?? "") &&
                (c.PeerAddress is null || (IPAddress.TryParse(c.PeerAddress, out var peer) && peer.GetAddressBytes() is [100, >= 64 and <= 127, _, _]))) return c;
            throw new InvalidDataException("Presence Link host must use loopback, or a Tailscale IPv4 address with a TLS certificate.");
        }
        if (c.Role == "client" && Uri.TryCreate(c.Url, UriKind.Absolute, out var url) &&
            (url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback)) &&
            url.AbsolutePath == "/" && string.IsNullOrEmpty(url.UserInfo + url.Query + url.Fragment) &&
            (c.CertificatePin is null || (url.Scheme == "https" && c.CertificatePin.Length == 64 && c.CertificatePin.All(Uri.IsHexDigit)))) return c;
        throw new InvalidDataException("Presence Link needs a host port or an HTTPS server origin.");
    }
}

internal sealed record LinkSnapshot(int Protocol, Snapshot Data, string Scope, string NetworkLabel, string DefaultNetworkName, string Status, bool Monitoring, List<PresenceEvent> History, DateTimeOffset At);
internal sealed record LinkCommand(string Kind, string Scope, string? Mac = null, string? Name = null, DeviceKind Tracking = DeviceKind.Unknown,
    string? Person = null, bool Primary = false, DeviceCategory? Category = null, string? Expected = null, string[]? Macs = null);

internal sealed class PresenceLinkHost : IDisposable
{
    private readonly WebApplication server;
    internal PresenceLinkHost(LinkConfig config, Control ui, Func<LinkSnapshot> read, Action<LinkCommand> write, CancellationToken stopping)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(config.BindAddress is null ? IPAddress.Loopback : IPAddress.Parse(config.BindAddress), config.Port, x =>
            {
                x.Protocols = HttpProtocols.Http1;
                if (config.BindAddress is not null) x.UseHttps(config.CertificatePath!, config.CertificatePassword);
            });
            k.Limits.MaxRequestBodySize = 32768;
            k.Limits.MaxConcurrentConnections = 8;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        });
        server = builder.Build();
        var expected = Encoding.ASCII.GetBytes("Bearer " + config.Token);
        var peer = config.PeerAddress is null ? null : IPAddress.Parse(config.PeerAddress);
        server.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var supplied = ctx.Request.Headers.Authorization.ToString();
            if ((peer is not null && !peer.Equals(ctx.Connection.RemoteIpAddress)) || supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), expected))
            { ctx.Response.StatusCode = 401; return; }
            await next(ctx);
        });
        server.MapGet("/v1/snapshot", async (HttpContext ctx) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping, ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var json = await ui.InvokeAsync(() => JsonSerializer.SerializeToUtf8Bytes(read()), timeout.Token);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(json, timeout.Token);
        });
        server.MapPost("/v1/edit", async (HttpContext ctx) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping, ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                var cmd = await JsonSerializer.DeserializeAsync<LinkCommand>(ctx.Request.Body, cancellationToken: timeout.Token);
                if (cmd is null || cmd.Scope is null || cmd.Scope.Length > 1024 || (cmd.Name?.Length ?? 0) > 128 || (cmd.Person?.Length ?? 0) > 128 || (cmd.Macs?.Length ?? 0) > 500)
                    return Results.BadRequest();
                await ui.InvokeAsync(() => write(cmd), timeout.Token);
                return Results.NoContent();
            }
            catch (JsonException) { return Results.BadRequest(); }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.StatusCode(409); }
        });
        try { server.StartAsync(stopping).GetAwaiter().GetResult(); }
        catch { server.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
    }
    public void Dispose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { server.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

internal sealed class PresenceLinkClient : IDisposable
{
    private readonly HttpClient http;
    internal PresenceLinkClient(LinkConfig c)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (c.CertificatePin is string pin)
        {
            var expectedPin = Convert.FromHexString(pin);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                cert is X509Certificate2 leaf &&
                (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
                DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() &&
                DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), expectedPin);
        }
        http = new(handler) { BaseAddress = new Uri(c.Url!), Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 16 * 1024 * 1024 };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
    }
    internal async Task<LinkSnapshot> Read(CancellationToken ct)
    {
        var bytes = await http.GetByteArrayAsync("v1/snapshot", ct).ConfigureAwait(false);
        var value = JsonSerializer.Deserialize<LinkSnapshot>(bytes);
        if (value?.Protocol != 1) throw new InvalidDataException("Unsupported Presence Link protocol.");
        return value;
    }
    internal async Task Write(LinkCommand command, CancellationToken ct)
    {
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(command));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.PostAsync("v1/edit", content, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new InvalidOperationException("The host changed this entry or switched networks. Reopen the item and try again.");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("The Presence host did not accept the change.");
    }
    public void Dispose() => http.Dispose();
}
