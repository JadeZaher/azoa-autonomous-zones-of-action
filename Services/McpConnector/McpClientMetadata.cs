using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>A client the connector can authorize: its id, the name and host shown on consent, and its redirect URIs.</summary>
public sealed record McpClientDescriptor(string ClientId, string ClientName, string Host, IReadOnlyList<string> RedirectUris);

/// <summary>A fetched document, or why it was refused.</summary>
public sealed record McpClientMetadataResult(McpClientDescriptor? Client, string? Refusal)
{
    public static McpClientMetadataResult Refuse(string reason) => new(null, reason);
}

/// <summary>Client ID Metadata Documents: <c>client_id</c> is an https URL serving the client's own JSON description.</summary>
public interface IMcpClientMetadataFetcher
{
    Task<McpClientMetadataResult> FetchAsync(string clientId, CancellationToken ct);
}

/// <summary>Pure client-id and redirect rules; see Services/McpConnector/AGENTS.md §client-metadata.</summary>
public static class McpClientRules
{
    /// <summary>An https URL with a real path, no fragment, user info, query or dot segments.</summary>
    public static bool IsMetadataDocumentUrl(string? clientId, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 2048 || !Uri.TryCreate(clientId, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0 || parsed.Query.Length > 0) return false;
        if (parsed.AbsolutePath is "/" or "" || clientId.Contains("/./", StringComparison.Ordinal) || clientId.Contains("/../", StringComparison.Ordinal)) return false;
        // The original string must already be canonical: what the member approves is what the document must declare.
        if (!string.Equals(parsed.AbsoluteUri, clientId, StringComparison.Ordinal)) return false;
        uri = parsed;
        return true;
    }

    /// <summary>Exact match for https; a loopback http redirect (localhost, 127.0.0.1, [::1]) matches with any port (RFC 8252 §7.3).</summary>
    public static bool RedirectMatches(IReadOnlyList<string> registered, string? requested)
    {
        if (string.IsNullOrEmpty(requested) || !Uri.TryCreate(requested, UriKind.Absolute, out var asked) || asked.Fragment.Length > 0 || asked.UserInfo.Length > 0)
            return false;
        if (asked.Scheme == Uri.UriSchemeHttps) return registered.Contains(requested, StringComparer.Ordinal);
        if (asked.Scheme != Uri.UriSchemeHttp || !IsLoopbackHost(asked.Host)) return false;
        return registered.Any(candidate => Uri.TryCreate(candidate, UriKind.Absolute, out var known)
            && known.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(known.Host)
            && string.Equals(known.Host, asked.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(known.PathAndQuery, asked.PathAndQuery, StringComparison.Ordinal));
    }

    /// <summary>A redirect URI a metadata document may declare.</summary>
    public static bool IsDeclarableRedirect(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
           && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri.Host)));

    /// <summary>One line, at most 60 characters, with control and Unicode format characters (bidi overrides, zero-width) removed:
    /// the name is the client's own claim, shown under its verified host.</summary>
    public static string CleanName(string? value)
    {
        var text = new string((value ?? string.Empty)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length > 60 ? text[..60] : text;
    }

    /// <summary>The last two labels of a host (approximate registrable domain; a public-suffix list is not shipped).</summary>
    public static string RegistrableDomain(string host)
    {
        var labels = host.TrimEnd('.').Split('.');
        return labels.Length <= 2 ? host.ToLowerInvariant() : string.Join('.', labels[^2..]).ToLowerInvariant();
    }

    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]" || host == "::1";
}

/// <summary>SSRF guard for outbound metadata fetches: only public unicast addresses, checked on the socket actually connected.</summary>
public static class McpOutboundAddressGuard
{
    /// <summary>False for loopback, private, shared, link-local (incl. cloud metadata), multicast, reserved and documentation ranges.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast || address.IsIPv6Teredo || address.IsIPv6UniqueLocal) return false;
        var v6 = address.GetAddressBytes();
        // 64:ff9b::/96 NAT64, 2001:db8::/32 documentation, 2002::/16 6to4: all can smuggle an internal IPv4 address.
        if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b) return false;
        if (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8) return false;
        if (v6[0] == 0x20 && v6[1] == 0x02) return false;
        return (v6[0] & 0xe0) == 0x20; // global unicast 2000::/3 only
    }

    /// <summary>Every address <paramref name="host"/> resolves to, or an exception when any of them is not public (no mixed answers).</summary>
    public static async Task<IPAddress[]> ResolvePublicAsync(string host, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
            throw new HttpRequestException("The client metadata host resolves to a non-public address.");
        return addresses;
    }

    /// <summary><see cref="SocketsHttpHandler.ConnectCallback"/>: resolve, refuse if any address is not public, then re-check the connected peer.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await ResolvePublicAsync(context.DnsEndPoint.Host, ct);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            if (socket.RemoteEndPoint is not IPEndPoint peer || !IsPublic(peer.Address))
                throw new HttpRequestException("The client metadata host connected to a non-public address.");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The primary handler for metadata fetches: guarded connect, no redirects, no proxy, no decompression.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        MaxResponseHeadersLength = 16,
    };
}

/// <inheritdoc/>
// Registered as a singleton: the per-host fetch budget is instance state.
public sealed class McpClientMetadataFetcher(
    IHttpClientFactory httpClients, IMemoryCache cache, IOptions<McpConnectorOptions> options, TimeProvider clock,
    ILogger<McpClientMetadataFetcher> logger, McpBudget budget) : IMcpClientMetadataFetcher
{
    public const string HttpClientName = "mcp-client-metadata";
    private const int MaxRedirectUris = 20;
    private static readonly TimeSpan RefusalCacheLifetime = TimeSpan.FromSeconds(30);

    /// <inheritdoc/>
    public async Task<McpClientMetadataResult> FetchAsync(string clientId, CancellationToken ct)
    {
        if (!McpClientRules.IsMetadataDocumentUrl(clientId, out var url)) return McpClientMetadataResult.Refuse("client_id is not an https metadata document URL.");
        var cacheKey = "mcp:cimd:" + clientId;
        if (cache.TryGetValue(cacheKey, out McpClientDescriptor? cached) && cached is not null) return new(cached, null);
        // Refusals are cached briefly too, so retrying a bad document cannot drive outbound fetches.
        if (cache.TryGetValue("mcp:cimd:refused:" + clientId, out string? refusedBefore) && refusedBefore is not null)
            return McpClientMetadataResult.Refuse(refusedBefore);
        var result = await FetchUncachedAsync(clientId, url, ct);
        if (result.Refusal is { } refusal)
            cache.Set("mcp:cimd:refused:" + clientId, refusal, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = RefusalCacheLifetime });
        return result;
    }

    private async Task<McpClientMetadataResult> FetchUncachedAsync(string clientId, Uri url, CancellationToken ct)
    {
        var cacheKey = "mcp:cimd:" + clientId;
        // An IP-literal host is checked before any connection; hostnames are checked on the connected socket.
        if (IPAddress.TryParse(url.Host.Trim('[', ']'), out var literal) && !McpOutboundAddressGuard.IsPublic(literal))
            return McpClientMetadataResult.Refuse("The client metadata host is not a public address.");
        var limits = options.Value.ClientMetadata;
        // Per registrable domain (so subdomains share one budget) and one global bucket for all outbound fetches.
        if (!budget.TryTake("cimd:domain:" + McpClientRules.RegistrableDomain(url.IdnHost), limits.FetchesPerHostPerMinute, TimeSpan.FromMinutes(1))
            || !budget.TryTake("cimd:global", limits.FetchesPerMinute, TimeSpan.FromMinutes(1)))
            return McpClientMetadataResult.Refuse("Too many metadata fetches; try again in a minute.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) return McpClientMetadataResult.Refuse($"The metadata document answered {(int)response.StatusCode}; redirects are not followed.");
            if (response.Content.Headers.ContentType?.MediaType is not "application/json") return McpClientMetadataResult.Refuse("The metadata document is not application/json.");
            if (response.Content.Headers.ContentLength > limits.MaxBytes) return McpClientMetadataResult.Refuse("The metadata document is too large.");

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[limits.MaxBytes + 1];
            var read = 0;
            while (read < buffer.Length && await body.ReadAsync(buffer.AsMemory(read), timeout.Token) is var count and > 0) read += count;
            if (read > limits.MaxBytes) return McpClientMetadataResult.Refuse("The metadata document is too large.");

            var parsed = Parse(clientId, url, buffer.AsSpan(0, read));
            if (parsed.Client is { } client)
                cache.Set(cacheKey, client, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Math.Max(0, limits.CacheSeconds)) });
            return parsed;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Client metadata fetch for {Host} failed: {Reason}", url.IdnHost, ex.GetType().Name);
            return McpClientMetadataResult.Refuse("The metadata document could not be fetched.");
        }
    }


    private static McpClientMetadataResult Parse(string clientId, Uri url, ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { return McpClientMetadataResult.Refuse("The metadata document is not valid JSON."); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return McpClientMetadataResult.Refuse("The metadata document is not a JSON object.");
            if (Text(root, "client_id") != clientId) return McpClientMetadataResult.Refuse("The document's client_id does not equal its URL.");
            var name = Clean(Text(root, "client_name"));
            if (name.Length == 0) return McpClientMetadataResult.Refuse("The document has no client_name.");
            if (Text(root, "token_endpoint_auth_method") is { } method && method != "none")
                return McpClientMetadataResult.Refuse("Only public clients (token_endpoint_auth_method none) are supported.");
            if (!root.TryGetProperty("redirect_uris", out var redirects) || redirects.ValueKind != JsonValueKind.Array
                || redirects.GetArrayLength() is 0 or > MaxRedirectUris)
                return McpClientMetadataResult.Refuse("The document must declare 1-20 redirect_uris.");
            var uris = new List<string>();
            foreach (var item in redirects.EnumerateArray())
            {
                var value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (!McpClientRules.IsDeclarableRedirect(value)) return McpClientMetadataResult.Refuse("A redirect URI is not https or a loopback http address.");
                uris.Add(value!);
            }
            return new(new McpClientDescriptor(clientId, name, url.IdnHost, uris), null);
        }
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>One line, no control characters, at most 80 characters: the name is the client's claim, shown beside its verified host.</summary>
    private static string Clean(string? value) => McpClientRules.CleanName(value);
}
