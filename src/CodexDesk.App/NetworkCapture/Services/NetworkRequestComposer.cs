namespace CodexDesk.Services;

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;

internal sealed record NetworkComposerResponse(string Status, string Headers, string Body);

internal static class NetworkRequestComposer
{
    private const int MaxPreviewBytes = 512 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    internal static HttpRequestMessage BuildRequest(string method, Uri url, string headers, string body)
    {
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new FormatException("Enter an HTTP or HTTPS URL.");

        var fields = ParseHeaders(headers).ToList();
        var request = new HttpRequestMessage(new HttpMethod(method.Trim()), url);
        try
        {
            if (body.Length > 0)
            {
                var type = fields.FirstOrDefault(field => field.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
                var charset = MediaTypeHeaderValue.TryParse(type, out var mediaType) ? mediaType.CharSet : null;
                request.Content = new ByteArrayContent(TextEncoding(charset).GetBytes(body));
            }

            foreach (var (name, value) in fields)
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    // The transport derives the length from the edited bytes.
                    request.Content ??= new ByteArrayContent([]);
                    continue;
                }

                if (request.Headers.TryAddWithoutValidation(name, value))
                    continue;

                request.Content ??= new ByteArrayContent([]);
                if (!request.Content.Headers.TryAddWithoutValidation(name, value))
                    throw new FormatException($"Invalid request header name: {name}");
            }

            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> ParseHeaders(string text)
    {
        var lineNumber = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var separator = line.IndexOf(':');
            if (separator < 1 || line.Any(c => (c < ' ' && c != '\t') || c == '\u007f'))
                throw new FormatException($"Header line {lineNumber} must contain a valid Name: value pair.");

            yield return new(line[..separator], line[(separator + 1)..].Trim(' ', '\t'));
        }
    }

    internal static async Task<NetworkComposerResponse> SendAsync(
        string method, Uri url, string headers, string body, CancellationToken token)
    {
        using var request = BuildRequest(method, url, headers, body);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

        var preview = await ReadBodyAsync(response.Content, timeout.Token).ConfigureAwait(false);
        var fields = response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
            .Concat(response.TrailingHeaders.NonValidated)
            .SelectMany(field => field.Value.Select(value => $"{field.Key}: {value}"));
        return new($"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd(),
            string.Join("\n", fields), preview);
    }

    private static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken token)
    {
        var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var coding in content.Headers.ContentEncoding.Reverse())
            {
                switch (coding.ToLowerInvariant())
                {
                    case "identity": break;
                    case "gzip": stream = new GZipStream(stream, CompressionMode.Decompress); break;
                    case "deflate": stream = new ZLibStream(stream, CompressionMode.Decompress); break;
                    case "br": stream = new BrotliStream(stream, CompressionMode.Decompress); break;
                    default: return $"[Body preview unavailable for Content-Encoding: {coding}]";
                }
            }

            // Read one extra byte so an exact-size response is not marked as truncated.
            var capacity = MaxPreviewBytes + 1;
            if (content.Headers.ContentEncoding.Count == 0 && content.Headers.ContentLength is long lengthInBytes)
                capacity = (int)Math.Min(lengthInBytes, capacity);
            var bytes = new byte[capacity];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token).ConfigureAwait(false);
            var length = Math.Min(count, MaxPreviewBytes);
            using var buffer = new MemoryStream(bytes, 0, length, writable: false);
            using var reader = new StreamReader(buffer, TextEncoding(content.Headers.ContentType?.CharSet), detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return count > length ? text + "\n[Preview limited to 512 KiB]" : text;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return $"[Body preview unavailable: {ex.Message}]";
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static Encoding TextEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        var name = charset.Trim('"');
        return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
    }
}
