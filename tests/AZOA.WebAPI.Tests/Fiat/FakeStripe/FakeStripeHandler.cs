using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Providers.Stripe;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

/// <summary>In-memory Stripe REST fake: idempotency, list filters, call recording, crash injection. See AGENTS.md.</summary>
public sealed partial class FakeStripeHandler : HttpMessageHandler
{
    public const string BaseUrl = "https://fake-stripe.test";
    public const string SecretKey = "sk_test_fake_stripe";

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly List<FakeStripeCall> _calls = new();
    private readonly List<FaultRule> _faults = new();
    private readonly Dictionary<string, StoredReply> _stored = new();
    private readonly HashSet<string> _inFlightKeys = new();
    private int _sequence;

    public FakeStripeHandler(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        HttpClientFactory = new FakeStripeHttpClientFactory(this);
    }

    /// <summary>Factory whose every named client talks to this fake; pass it to the real gateways.</summary>
    public IHttpClientFactory HttpClientFactory { get; }

    /// <summary>Credentials pointing the real gateways at this fake.</summary>
    public StripeCredentials Credentials => new(BaseUrl, SecretKey, TimeSpan.FromSeconds(5));

    /// <summary>When true a transfer larger than the available balance is refused with <c>balance_insufficient</c>.</summary>
    public bool EnforceBalance { get; set; }

    /// <summary>Flat fee withheld from every settled payment's balance transaction.</summary>
    public long FeeMinorUnits { get; set; }

    /// <summary>Snapshot of every request received, in order.</summary>
    public IReadOnlyList<FakeStripeCall> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    /// <summary>Recorded calls whose method matches and whose path starts with <paramref name="pathPrefix"/>.</summary>
    public IReadOnlyList<FakeStripeCall> CallsTo(HttpMethod method, string pathPrefix)
        => Calls.Where(call => call.Method == method && call.Path.StartsWith(pathPrefix, StringComparison.Ordinal)).ToList();

    /// <summary>A client wired to this fake; it does not dispose the handler.</summary>
    public HttpClient CreateClient() => new(this, disposeHandler: false);

    /// <summary>Makes the next <paramref name="times"/> matching requests suffer <paramref name="fault"/>.</summary>
    public void InjectFault(HttpMethod method, string pathPrefix, FakeStripeFault fault, int times = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        lock (_gate) _faults.Add(new FaultRule(method, pathPrefix, fault, times));
    }

    /// <summary>Removes every pending injected fault.</summary>
    public void ClearFaults()
    {
        lock (_gate) _faults.Clear();
    }

    /// <summary>Marks <paramref name="idempotencyKey"/> as held by a concurrent request: same-key POSTs get HTTP 409.</summary>
    public void HoldIdempotencyKeyInFlight(string idempotencyKey)
    {
        lock (_gate) _inFlightKeys.Add(idempotencyKey);
    }

    /// <summary>Releases a key held by <see cref="HoldIdempotencyKeyInFlight"/>.</summary>
    public void ReleaseIdempotencyKey(string idempotencyKey)
    {
        lock (_gate) _inFlightKeys.Remove(idempotencyKey);
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var incoming = new Incoming(request, body);
        lock (_gate)
            return Process(incoming);
    }

    private HttpResponseMessage Process(Incoming incoming)
    {
        var fault = TakeFault(incoming);
        if (fault is FakeStripeFault.FailBeforeApply or FakeStripeFault.TimeoutBeforeApply)
        {
            Record(incoming, FakeStripeOutcome.NotApplied, null, false, fault);
            throw RaiseFault(fault.Value);
        }

        if (fault is FakeStripeFault.ServerErrorBeforeApply)
        {
            var failure = Fail(500, "api_error", "An unknown error occurred (fake stripe injected fault).");
            Record(incoming, FakeStripeOutcome.ServerError, failure.Status, true, fault);
            return ToHttp(failure);
        }

        var (reply, outcome) = Dispatch(incoming);
        var delivered = fault is not (FakeStripeFault.DropResponseAfterApply or FakeStripeFault.TimeoutAfterApply);
        Record(incoming, outcome, reply.Status, delivered, fault);
        if (!delivered)
            throw RaiseFault(fault!.Value);
        return ToHttp(reply);
    }

    private (Reply Reply, FakeStripeOutcome Outcome) Dispatch(Incoming incoming)
    {
        if (incoming.Authorization is not { } authorization || !authorization.StartsWith("Bearer sk_", StringComparison.Ordinal))
            return (Fail(401, "authentication_error", "Invalid API Key provided."), FakeStripeOutcome.Rejected);

        if (incoming.Method != HttpMethod.Post || string.IsNullOrWhiteSpace(incoming.IdempotencyKey))
            return Route(incoming);

        var key = incoming.IdempotencyKey;
        var scope = (incoming.StripeAccount ?? "platform") + "|" + key;
        if (_inFlightKeys.Contains(key))
            return (Fail(409, "invalid_request_error",
                "There is currently another in-progress request using this Stripe idempotency key.",
                "idempotency_key_in_use"), FakeStripeOutcome.KeyInFlight);

        var fingerprint = incoming.Fingerprint();
        if (_stored.TryGetValue(scope, out var stored))
            return stored.Fingerprint == fingerprint
                ? (stored.Reply, FakeStripeOutcome.Replayed)
                : (Fail(400, "idempotency_error",
                    $"Keys for idempotent requests can only be used with the same parameters they were first used with. Try using a key other than '{key}' if you meant to execute a different request."),
                    FakeStripeOutcome.IdempotencyMismatch);

        var routed = Route(incoming);
        // Only a request that actually ran is remembered; validation refusals never begin executing, as in Stripe.
        if (routed.Outcome == FakeStripeOutcome.Applied)
            _stored[scope] = new StoredReply(fingerprint, routed.Reply);
        return routed;
    }

    private FakeStripeFault? TakeFault(Incoming incoming)
    {
        foreach (var rule in _faults)
        {
            if (rule.Remaining > 0 && rule.Method == incoming.Method
                && incoming.Path.StartsWith(rule.PathPrefix, StringComparison.Ordinal))
            {
                rule.Remaining--;
                return rule.Fault;
            }
        }

        return null;
    }

    private static Exception RaiseFault(FakeStripeFault fault)
        => fault is FakeStripeFault.TimeoutBeforeApply or FakeStripeFault.TimeoutAfterApply
            ? new TaskCanceledException("fake stripe: request timed out", new TimeoutException())
            : new HttpRequestException("fake stripe: connection reset");

    private void Record(Incoming incoming, FakeStripeOutcome outcome, int? status, bool delivered, FakeStripeFault? fault)
        => _calls.Add(new FakeStripeCall(_calls.Count + 1, incoming.Method, incoming.Path, incoming.QueryDictionary,
            incoming.Form, incoming.IdempotencyKey, incoming.StripeAccount, incoming.StripeVersion,
            outcome, status, delivered, fault));

    private static HttpResponseMessage ToHttp(Reply reply)
        => new((HttpStatusCode)reply.Status)
        {
            Content = new StringContent(JsonSerializer.Serialize(reply.Body), Encoding.UTF8, "application/json"),
        };

    private string NextId(string prefix)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix + ++_sequence)));
        return prefix + "_" + digest[..24];
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeSeconds();

    private sealed record Reply(int Status, object Body);

    private sealed record StoredReply(string Fingerprint, Reply Reply);

    private sealed class FaultRule(HttpMethod method, string pathPrefix, FakeStripeFault fault, int remaining)
    {
        public HttpMethod Method { get; } = method;
        public string PathPrefix { get; } = pathPrefix;
        public FakeStripeFault Fault { get; } = fault;
        public int Remaining { get; set; } = remaining;
    }

    private sealed class FakeStripeHttpClientFactory(FakeStripeHandler owner) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => owner.CreateClient();
    }

    /// <summary>One decoded request: form body and query as ordered pairs.</summary>
    private sealed class Incoming
    {
        public Incoming(HttpRequestMessage request, string body)
        {
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            Form = ParsePairs(body);
            QueryPairs = ParsePairs(request.RequestUri.Query.TrimStart('?'));
            QueryDictionary = QueryPairs.GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Last().Value);
            Authorization = request.Headers.Authorization?.ToString();
            IdempotencyKey = Header(request, "Idempotency-Key");
            StripeAccount = Header(request, "Stripe-Account");
            StripeVersion = Header(request, "Stripe-Version");
            var segments = Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
            Segments = segments.Length > 0 && segments[0] == "v1" ? segments[1..] : [];
        }

        public HttpMethod Method { get; }
        public string Path { get; }
        public string[] Segments { get; }
        public List<KeyValuePair<string, string>> Form { get; }
        public List<KeyValuePair<string, string>> QueryPairs { get; }
        public Dictionary<string, string> QueryDictionary { get; }
        public string? Authorization { get; }
        public string? IdempotencyKey { get; }
        public string? StripeAccount { get; }
        public string? StripeVersion { get; }

        /// <summary>A form value, else a query value.</summary>
        public string? Param(string name)
            => Form.Concat(QueryPairs).Where(pair => pair.Key == name).Select(pair => pair.Value).FirstOrDefault();

        /// <summary>Entries of a bracketed hash, e.g. <c>metadata[k]=v</c> under prefix <c>metadata</c>.</summary>
        public Dictionary<string, string> Nested(string prefix)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in Form)
                if (pair.Key.StartsWith(prefix + "[", StringComparison.Ordinal) && pair.Key.EndsWith(']'))
                    result[pair.Key[(prefix.Length + 1)..^1]] = pair.Value;
            return result;
        }

        public string Fingerprint()
            => Method + " " + Path + "?" + Canonical(QueryPairs) + "|" + Canonical(Form);

        private static string Canonical(IEnumerable<KeyValuePair<string, string>> pairs)
            => string.Join('&', pairs.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ThenBy(pair => pair.Value, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));

        private static string? Header(HttpRequestMessage request, string name)
            => request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

        private static List<KeyValuePair<string, string>> ParsePairs(string encoded)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var part in encoded.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = part.IndexOf('=');
                var name = separator < 0 ? part : part[..separator];
                var value = separator < 0 ? string.Empty : part[(separator + 1)..];
                pairs.Add(new(Decode(name), Decode(value)));
            }

            return pairs;
        }

        private static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }
}
