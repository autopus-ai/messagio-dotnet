using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Msgmcp.Core;

/// <summary>One bounded HTTP answer; header names are lower-cased and keep their first value.</summary>
internal sealed record Answer(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    internal string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>
/// One bearer-authenticated HTTP exchange for the CRM ingest client. It never follows a redirect,
/// never asks for a compressed body, bounds the answer while it streams in and turns every
/// transport failure into a sanitized error. Generated operations use Runtime.
/// </summary>
internal sealed class Transport : IDisposable
{
    internal const string UserAgent = "msgmcp-sdk-dotnet/0.1.0";
    internal const int JsonLimit = 65536;
    private static readonly Regex OriginPattern = new(
        @"^(https?)://(\[::1\]|[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)(?::([0-9]{1,5}))?/?\z", RegexOptions.CultureInvariant);

    private readonly HttpClient http;
    private readonly string key;
    private readonly TimeSpan timeout;

    internal Transport(string key, TimeSpan timeout, TimeSpan connectTimeout)
    {
        this.key = key;
        this.timeout = timeout;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            ConnectTimeout = connectTimeout,
            UseCookies = false,
            UseProxy = true,
        };
        http = new HttpClient(handler, true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    /// <summary>Validates an explicit origin: https, or http only for a literal loopback host.</summary>
    internal static string Origin(string value)
    {
        var match = value is null ? null : OriginPattern.Match(value);
        if (match is null || !match.Success) throw MsgmcpException.Validation();
        var port = match.Groups[3].Value;
        if (port.Length > 0 && (int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) is < 1 or > 65535))
            throw MsgmcpException.Validation();
        var host = match.Groups[2].Value.ToLowerInvariant();
        if (match.Groups[1].Value == "http" && host is not ("localhost" or "127.0.0.1" or "[::1]"))
            throw MsgmcpException.Validation();
        return match.Groups[1].Value + "://" + match.Groups[2].Value + (port.Length == 0 ? "" : ":" + port);
    }

    internal void RejectCredential(string text)
    {
        if (key.Length > 0 && text.Contains(key, StringComparison.Ordinal)) throw MsgmcpException.ProtocolError();
    }

    internal async Task<Answer> RequestAsync(
        string url, HttpMethod method, byte[]? body, string? idempotency, string? contentType, int limit, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) throw new MsgmcpException(ErrorKind.Aborted);
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Absolute));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-store");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (idempotency is not null)
        {
            Params.Visible(idempotency, 128);
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotency);
        }
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                headers.TryAdd(header.Key.ToLowerInvariant(), header.Value.FirstOrDefault() ?? "");
            var bytes = await ReadBoundedAsync(response.Content, limit, deadline.Token).ConfigureAwait(false);
            var length = headers.GetValueOrDefault("content-length");
            if (status is >= 300 and < 400 || headers.ContainsKey("content-encoding")
                || (length is not null && length != bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                throw MsgmcpException.ProtocolError();
            return new Answer(status, headers, bytes);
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

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancel)
    {
        using var stream = await content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit) throw MsgmcpException.ProtocolError();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public void Dispose() => http.Dispose();
}
