using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Msgmcp.Core;

/// <summary>
/// The runtime every generated operation calls. It holds the caller-supplied origins,
/// credentials and the bound workspace. It builds a request once per call and may send it again under
/// RetryPolicy for a call the contract marks safe; no redirect, per-operation request and answer bounds, strict decoding, the typed 202
/// PostApprovalPendingException and the typed refusal. Nothing here knows a route.
/// </summary>
public sealed partial class Runtime : IDisposable
{
    // The answer cap and nesting depth are generated: every SDK shares them.
    private const int JsonLimit = Generated.Defaults.ResponseLimit;
    private const int BytesLimit = 8388608;
    private const int DefaultDepth = Generated.Defaults.Depth;
    private const int DefaultTokens = 1048576;
    private static readonly Regex ApiKeyPattern = new(@"^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex HeaderValue = new(@"^[\x20-\x7E]{1,1024}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Placeholder = new(@"\{([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant);

    private readonly Dictionary<string, string> origins = new(StringComparer.Ordinal);
    private readonly string? apiKey;
    private readonly string? ingestKey;
    private readonly string? publishableKey;
    private readonly string? workspaceId;
    private readonly HttpClient http;
    private readonly TimeSpan timeout;
    private readonly int? maxRetries;
    private readonly TimeSpan? totalTimeout;
    private readonly IRetryClock clock;
    private readonly bool ownsHttp = true;

    /// <summary>A copy with another MaxRetries on the same connection pool; only the original disposes it.</summary>
    public Runtime WithMaxRetries(int value) => new(this, value);

    private Runtime(Runtime other, int value)
    {
        origins = other.origins;
        (apiKey, ingestKey, publishableKey, workspaceId) = (other.apiKey, other.ingestKey, other.publishableKey, other.workspaceId);
        (http, timeout, totalTimeout, clock) = (other.http, other.timeout, other.totalTimeout, other.clock);
        maxRetries = value;
        ownsHttp = false;
    }

    public Runtime(string? publicOrigin = null, string? p5Origin = null, string? crmIngestOrigin = null, string? apiKey = null,
        string? ingestKey = null, string? publishableKey = null, string? workspaceId = null, MsgmcpClientOptions? options = null)
        : this(publicOrigin, p5Origin, crmIngestOrigin, apiKey, ingestKey, publishableKey, workspaceId, options, null)
    {
    }

    internal Runtime(string? publicOrigin, string? p5Origin, string? crmIngestOrigin, string? apiKey, string? ingestKey,
        string? publishableKey, string? workspaceId, MsgmcpClientOptions? options, HttpMessageHandler? handler)
    {
        options ??= new MsgmcpClientOptions();
        foreach (var (name, origin) in new[] { ("public", publicOrigin), ("p5", p5Origin), ("crm_ingest", crmIngestOrigin) })
            if (origin is not null) origins[name] = Transport.Origin(origin);
        MsgmcpException.Require(origins.Count > 0);
        MsgmcpException.Require(apiKey is null || (apiKey.Length <= 249 && ApiKeyPattern.IsMatch(apiKey)));
        if (ingestKey is not null) Params.Visible(ingestKey, 256);
        if (publishableKey is not null) Params.Visible(publishableKey, 256);
        MsgmcpException.Require(workspaceId is null || PathValue(workspaceId));
        MsgmcpException.Require(options.Timeout > TimeSpan.Zero && options.Timeout <= TimeSpan.FromMinutes(5)
            && options.ConnectTimeout > TimeSpan.Zero && options.ConnectTimeout <= options.Timeout);
        (this.apiKey, this.ingestKey, this.publishableKey, this.workspaceId, timeout) = (apiKey, ingestKey, publishableKey, workspaceId, options.Timeout);
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            ConnectTimeout = options.ConnectTimeout,
            UseCookies = false,
        };
        http = new HttpClient(handler, true) { Timeout = Timeout.InfiniteTimeSpan };
        (maxRetries, totalTimeout, clock) = (options.MaxRetries, options.TotalTimeout, options.Clock ?? new SystemRetryClock());
    }

    /// <summary>One operation call; path, query and headers are name/value pairs, null values omitted.</summary>
    internal async Task<object?> CallAsync(OperationSpec op, object?[] path, object?[] query, object? body, string? idempotencyKey,
        object?[] headers, CancellationToken cancel)
    {
        var origin = origins.GetValueOrDefault(op.Origin) ?? throw MsgmcpException.Validation();
        var pairs = Pairs(query);
        string? bearer = null;
        if (op.CredentialQuery is not null) pairs.Add((op.CredentialQuery, publishableKey ?? throw MsgmcpException.Validation()));
        else bearer = (op.Credential == "crm_ingest_key" ? ingestKey : apiKey) ?? throw MsgmcpException.Validation();
        string? key = null;
        if (op.Idempotent)
        {
            Params.Visible(idempotencyKey, 128);
            key = idempotencyKey;
        }
        else if (op.IdempotencyOptional)
        {
            // Resend-style optional key: the caller's verbatim, else one UUID v4 for this call.
            key = idempotencyKey ?? Guid.NewGuid().ToString("D");
            Params.Visible(key, 256);
        }
        var uri = new Uri(origin + Expand(op.Path, path) + Query(pairs), UriKind.Absolute);
        var lines = new List<(string Name, string Value)>
        {
            ("Accept", op.Media ?? "application/json"), ("Cache-Control", "no-store"), ("User-Agent", Transport.UserAgent),
        };
        if (bearer is not null) lines.Add(("Authorization", "Bearer " + bearer));
        if (key is not null) lines.Add(("Idempotency-Key", key));
        foreach (var (name, value) in Pairs(headers))
        {
            MsgmcpException.Require(HeaderValue.IsMatch(value));
            lines.Add((name, value));
        }
        byte[]? bytes = null;
        string? contentType = null;
        if (body is not null && op.Request is not null)
        {
            (contentType, bytes) = op.Request switch
            {
                "multipart" => Multipart(body),
                "binary" => Binary(body),
                _ => ("application/json", Wire.Encode(body)),
            };
            MsgmcpException.Require(op.MaxBody is null || bytes.Length <= op.MaxBody);
        }
        // A request message is single use: every attempt gets a new one with the same key and bytes.
        HttpRequestMessage Message()
        {
            var request = new HttpRequestMessage(new HttpMethod(op.Method), uri);
            foreach (var (name, value) in lines) request.Headers.TryAddWithoutValidation(name, value);
            if (bytes is not null)
            {
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            return request;
        }
        var limit = op.MaxResponse ?? (op.Success.Values.Contains("json") ? JsonLimit : BytesLimit);
        try
        {
            return await RetryPolicy.DriveAsync(op, maxRetries, totalTimeout, timeout, clock, async attemptTimeout =>
            {
                using var request = Message();
                return Answer(op, await SendAsync(request, limit, attemptTimeout, cancel).ConfigureAwait(false), limit);
            }, cancel).ConfigureAwait(false);
        }
        catch (MsgmcpException error) when (key is not null)
        {
            // Every attempt carried the same key: the failure reports it so the caller can reconcile.
            error.IdempotencyKey = key;
            throw;
        }
    }

    private object? Answer(OperationSpec op, Answer answer, int limit)
    {
        var status = answer.Status;
        if (status is >= 300 and < 400) throw MsgmcpException.ProtocolError("redirect", status);
        if (answer.Body.Length > limit) throw MsgmcpException.ProtocolError("response_too_large");
        if (answer.Header("content-encoding") is not null) throw MsgmcpException.ProtocolError("invalid_framing");
        var text = Encoding.UTF8.GetString(answer.Body);
        foreach (var secret in new[] { apiKey, ingestKey })
            if (secret is not null && text.Contains(secret, StringComparison.Ordinal)) throw MsgmcpException.ProtocolError("credential_echo");
        var kind = op.Success.GetValueOrDefault(status.ToString(CultureInfo.InvariantCulture))
            ?? (status is >= 200 and < 300 ? op.Success.GetValueOrDefault("2XX") : null);
        var type = (answer.Header("content-type") ?? "").Split(';')[0].Trim().ToLowerInvariant();
        var depth = op.MaxDepth ?? DefaultDepth;
        var tokens = op.MaxTokens ?? DefaultTokens;
        if (kind is null)
        {
            object? value = null;
            if (type == "application/json")
            {
                try
                {
                    value = StrictJson.ParseBounded(StrictJson.Decode(answer.Body), depth, tokens);
                }
                catch (MsgmcpException)
                {
                    value = null;
                }
            }
            var refusal = Refusal.From(status, answer.Headers, value, op.Codes);
            refusal.RefusesRetry = refusal.Envelope == "p1" && value is IReadOnlyDictionary<string, object?> flat
                && flat.GetValueOrDefault("retryable") is false;
            throw refusal;
        }
        if (kind == "empty") return null;
        if (kind == "bytes")
            return string.Equals(type, op.Media, StringComparison.OrdinalIgnoreCase) ? answer.Body : throw MsgmcpException.ProtocolError("invalid_content_type");
        if (type != "application/json") throw MsgmcpException.ProtocolError("invalid_content_type");
        var parsed = StrictJson.ParseBounded(StrictJson.Decode(answer.Body), depth, tokens);
        if (parsed is IReadOnlyDictionary<string, object?> map) ErrorMapper.RaiseIfHeld(status, map);
        return parsed;
    }

    private async Task<Answer> SendAsync(HttpRequestMessage request, int limit, TimeSpan attemptTimeout, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) throw new MsgmcpException(ErrorKind.Aborted);
        using var deadline = clock.Deadline(attemptTimeout, cancel);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                headers.TryAdd(header.Key.ToLowerInvariant(), header.Value.FirstOrDefault() ?? "");
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit) throw MsgmcpException.ProtocolError("response_too_large");
                buffer.Write(chunk, 0, read);
            }
            return new Answer((int)response.StatusCode, headers, buffer.ToArray());
        }
        catch (MsgmcpException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw new MsgmcpException(ErrorKind.Aborted);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException)
        {
            throw new MsgmcpException(ErrorKind.Network);
        }
    }

    private string Expand(string template, object?[] values)
    {
        var bound = Pairs(values).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        if (template.Contains("{workspace_id}", StringComparison.Ordinal)) bound["workspace_id"] = workspaceId ?? throw MsgmcpException.Validation();
        return Placeholder.Replace(template, m =>
        {
            var value = bound.GetValueOrDefault(m.Groups[1].Value);
            MsgmcpException.Require(value is not null && PathValue(value));
            return Uri.EscapeDataString(value!);
        });
    }

    private static List<(string Name, string Value)> Pairs(object?[] flat)
    {
        var pairs = new List<(string, string)>();
        for (var i = 0; i + 1 < flat.Length; i += 2)
        {
            var text = flat[i + 1] switch
            {
                null => null,
                string s => s,
                bool b => b ? "true" : "false",
                long n => n.ToString(CultureInfo.InvariantCulture),
                int n => n.ToString(CultureInfo.InvariantCulture),
                double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture),
                _ => throw MsgmcpException.Validation(),
            };
            if (text is not null)
            {
                MsgmcpException.Require(StrictJson.Wellformed(text));
                pairs.Add(((string)flat[i]!, text));
            }
        }
        return pairs;
    }

    private static string Query(List<(string Name, string Value)> pairs) => pairs.Count == 0 ? ""
        : "?" + string.Join("&", pairs.Select(p => Uri.EscapeDataString(p.Name) + "=" + Uri.EscapeDataString(p.Value)));

    /// <summary>A path value: 1-1024 characters without control characters, never "." or "..".</summary>
    private static bool PathValue(string value) =>
        value.Length is > 0 and <= 1024 && value is not ("." or "..") && !value.Any(char.IsControl) && StrictJson.Wellformed(value);

    /// <summary>The one part of a binary upload (an image) as the raw body with its own content type.</summary>
    public override string ToString() => "Runtime[credentials=redacted]";

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }
}
