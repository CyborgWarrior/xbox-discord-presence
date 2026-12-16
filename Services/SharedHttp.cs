using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Controlled redirect handler with AllowAutoRedirect disabled on the inner SocketsHttpHandler.
    /// Re-validates every redirect destination for HTTPS (no HTTPS->HTTP downgrade), valid host,
    /// no embedded credentials, strict hop limit, non-loopback/non-private IP targets, and optional
    /// per-request host allowlists while stripping Authorization/Cookie headers across origins.
    /// </summary>
    internal sealed class SafeRedirectHandler : DelegatingHandler
    {
        public const int DefaultMaxRedirects = 5;

        public static readonly HttpRequestOptionsKey<Func<Uri, bool>> RedirectTargetValidatorKey = new("SafeRedirectTargetValidator");

        private readonly int _maxRedirects;
        private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;

        public SafeRedirectHandler(
            HttpMessageHandler innerHandler,
            int maxRedirects = DefaultMaxRedirects,
            Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
            : base(innerHandler)
        {
            _maxRedirects = Math.Max(0, maxRedirects);
            _dnsResolver = dnsResolver ?? ResolveHostAddressesAsync;
        }

        private static async Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpRequestMessage currentRequest = request;
            bool ownsCurrentRequest = false;

            request.Options.TryGetValue(RedirectTargetValidatorKey, out Func<Uri, bool>? targetValidator);

            // Validate the initial request (hop == 0) before sending to prevent direct SSRF to loopback/private hosts
            Uri? initialUri = request.RequestUri;
            if (initialUri == null || !SharedHttp.IsHttpOrHttpsUri(initialUri.AbsoluteUri, out Uri? initialValidatedUri) || initialValidatedUri == null)
            {
                throw new HttpRequestException("Blocked HTTP request to an invalid or unsupported URI.");
            }

            if (targetValidator != null && !targetValidator(initialValidatedUri))
            {
                throw new HttpRequestException($"Blocked HTTP request to disallowed host '{initialValidatedUri.Host}'.");
            }

            if (await IsDisallowedLocalOrPrivateHostAsync(initialValidatedUri.Host, cancellationToken).ConfigureAwait(false))
            {
                throw new HttpRequestException($"Blocked HTTP request to local or private network host '{initialValidatedUri.Host}'.");
            }

            for (int hop = 0; ; hop++)
            {
                HttpResponseMessage response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);

                if (!IsRedirectStatusCode(response.StatusCode) || response.Headers.Location == null)
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    return response;
                }

                Uri? currentUri = currentRequest.RequestUri;
                Uri? location = response.Headers.Location;
                HttpStatusCode statusCode = response.StatusCode;
                response.Dispose();

                if (currentUri == null)
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException("Cannot follow HTTP redirect without a base request URI.");
                }

                if (hop >= _maxRedirects)
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException($"HTTP redirect limit ({_maxRedirects}) exceeded.");
                }

                Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

                if (!SharedHttp.IsHttpOrHttpsUri(nextUri.AbsoluteUri, out Uri? validatedUri) || validatedUri == null)
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException("Blocked redirect to an invalid or unsupported URI.");
                }

                // Never permit HTTPS -> HTTP downgrade redirects
                if (string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(validatedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException("Blocked insecure HTTPS-to-HTTP redirect.");
                }

                // Enforce per-request host allowlist when specified (e.g., Xbox Live preferredColorUrl)
                if (targetValidator != null && !targetValidator(validatedUri))
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException($"Blocked redirect to disallowed host '{validatedUri.Host}'.");
                }

                // Block loopback, link-local, and RFC1918 private network SSRF targets
                if (await IsDisallowedLocalOrPrivateHostAsync(validatedUri.Host, cancellationToken).ConfigureAwait(false))
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException($"Blocked redirect to local or private network host '{validatedUri.Host}'.");
                }

                // Only follow redirects for safe/idempotent bodyless methods or 303 See Other (which converts to GET)
                HttpMethod nextMethod = statusCode == HttpStatusCode.SeeOther
                    ? HttpMethod.Get
                    : currentRequest.Method;

                if (nextMethod != HttpMethod.Get && nextMethod != HttpMethod.Head)
                {
                    if (ownsCurrentRequest)
                        currentRequest.Dispose();
                    throw new HttpRequestException($"Blocked automatic redirect for HTTP {nextMethod} request.");
                }

                bool sameOrigin =
                    string.Equals(currentUri.Scheme, validatedUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(currentUri.Host, validatedUri.Host, StringComparison.OrdinalIgnoreCase) &&
                    currentUri.Port == validatedUri.Port;

                var nextRequest = new HttpRequestMessage(nextMethod, validatedUri);
                foreach (var header in currentRequest.Headers)
                {
                    if (!sameOrigin &&
                        (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    nextRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                if (ownsCurrentRequest)
                    currentRequest.Dispose();

                currentRequest = nextRequest;
                ownsCurrentRequest = true;
            }
        }

        private static bool IsRedirectStatusCode(HttpStatusCode code) => code is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;

        private async Task<bool> IsDisallowedLocalOrPrivateHostAsync(string host, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(host))
                return true;

            string trimmed = host.Trim().Trim('[', ']').TrimEnd('.');
            if (string.IsNullOrEmpty(trimmed) ||
                trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IPAddress.TryParse(trimmed, out IPAddress? literalIp))
            {
                return IsPrivateOrLocalIpAddress(literalIp);
            }

            try
            {
                IPAddress[] addresses = await _dnsResolver(trimmed, cancellationToken).ConfigureAwait(false);
                if (addresses == null || addresses.Length == 0)
                    return false;

                foreach (IPAddress addr in addresses)
                {
                    if (IsPrivateOrLocalIpAddress(addr))
                        return true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // If DNS lookup itself fails, let the underlying transport handle connection error
            }

            return false;
        }

        internal static bool IsPrivateOrLocalIpAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return true;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 0 ||                                    // 0.0.0.0/8 ("this network")
                       b[0] == 10 ||                                   // 10.0.0.0/8 (RFC1918)
                       b[0] == 127 ||                                  // 127.0.0.0/8 (loopback)
                       (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||   // 100.64.0.0/10 (CGNAT)
                       (b[0] == 169 && b[1] == 254) ||                 // 169.254.0.0/16 (link-local / cloud metadata)
                       (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||    // 172.16.0.0/12 (RFC1918)
                       (b[0] == 192 && b[1] == 168) ||                 // 192.168.0.0/16 (RFC1918)
                       b[0] >= 224;                                    // Multicast / reserved
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Any) ||
                    address.Equals(IPAddress.IPv6Loopback) ||
                    address.IsIPv6LinkLocal ||
                    address.IsIPv6SiteLocal ||
                    address.IsIPv6Multicast)
                {
                    return true;
                }

                byte[] b = address.GetAddressBytes();
                // Unique Local Addresses (fc00::/7)
                if ((b[0] & 0xFE) == 0xFC)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Shared HTTP client with automatic Brotli/GZip/Deflate compression, connection pooling,
    /// controlled redirect validation, User-Agent identification, per-operation timeouts,
    /// URL validation, and bounded response-body readers.
    /// </summary>
    public static class SharedHttp
    {
        public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan CatalogStreamTimeout = TimeSpan.FromSeconds(30);

        public const int MaxJsonBytes = 2 * 1024 * 1024;       // 2 MB
        public const int MaxColorAssetBytes = 32 * 1024;       // 32 KB
        public const int MaxImageBytes = 12 * 1024 * 1024;     // 12 MB (allows 4K SteamGridDB heroes while blocking DoS)

        public static HttpClient Client { get; } = CreateDefaultClient();

        private static HttpClient CreateDefaultClient()
        {
            var innerHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 8
            };

            var client = new HttpClient(new SafeRedirectHandler(innerHandler))
            {
                // Per-request timeouts are enforced via CancellationTokenSource so fast API calls
                // and large streaming catalog requests each get an appropriate deadline.
                Timeout = Timeout.InfiniteTimeSpan
            };

            client.DefaultRequestHeaders.UserAgent.ParseAdd("xbox-discord-presence/1.0");
            return client;
        }

        public static CancellationTokenSource CreateLinkedTimeout(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            return cts;
        }

        public static async Task<byte[]> ReadBytesWithLimitAsync(
            HttpContent content,
            int maxBytes,
            CancellationToken cancellationToken = default)
        {
            if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            {
                throw new InvalidOperationException($"HTTP response length ({contentLength} bytes) exceeds maximum allowed ({maxBytes} bytes).");
            }

            await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            int initialCapacity = content.Headers.ContentLength is long cl and > 0 and <= 1024 * 1024
                ? (int)cl
                : 4096;

            using var ms = new MemoryStream(initialCapacity);
            byte[] buffer = new byte[16384];
            long totalRead = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new InvalidOperationException($"HTTP response exceeded maximum allowed size ({maxBytes} bytes).");
                }

                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }

        public static async Task<string> ReadStringWithLimitAsync(
            HttpContent content,
            int maxBytes = MaxJsonBytes,
            CancellationToken cancellationToken = default)
        {
            byte[] bytes = await ReadBytesWithLimitAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        public static async Task<byte[]> GetBytesWithLimitAsync(
            HttpClient http,
            string url,
            int maxBytes,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            return await GetBytesWithLimitAsync(http, url, maxBytes, timeout, redirectTargetValidator: null, cancellationToken).ConfigureAwait(false);
        }

        public static async Task<byte[]> GetBytesWithLimitAsync(
            HttpClient http,
            string url,
            int maxBytes,
            TimeSpan timeout,
            Func<Uri, bool>? redirectTargetValidator,
            CancellationToken cancellationToken = default)
        {
            using var timeoutCts = CreateLinkedTimeout(timeout, cancellationToken);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (redirectTargetValidator != null)
            {
                req.Options.Set(SafeRedirectHandler.RedirectTargetValidatorKey, redirectTargetValidator);
            }
            using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await ReadBytesWithLimitAsync(response.Content, maxBytes, timeoutCts.Token).ConfigureAwait(false);
        }

        public static Task<string> GetStringWithLimitAsync(
            HttpClient http,
            string url,
            int maxBytes = MaxJsonBytes,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            return GetStringWithLimitAsync(http, url, maxBytes, timeout, redirectTargetValidator: null, cancellationToken);
        }

        public static async Task<string> GetStringWithLimitAsync(
            HttpClient http,
            string url,
            int maxBytes,
            TimeSpan? timeout,
            Func<Uri, bool>? redirectTargetValidator,
            CancellationToken cancellationToken = default)
        {
            byte[] bytes = await GetBytesWithLimitAsync(http, url, maxBytes, timeout ?? ApiTimeout, redirectTargetValidator, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// Validates that a URL is an absolute HTTP/HTTPS URI with a valid host and no embedded userinfo credentials.
        /// </summary>
        public static bool IsHttpOrHttpsUri(string? url, out Uri? parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string trimmed = url.Trim();
            foreach (char c in trimmed)
            {
                if (char.IsControl(c))
                    return false;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return false;

            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                return false;

            if (string.IsNullOrWhiteSpace(uri.Host) ||
                uri.HostNameType == UriHostNameType.Unknown ||
                !string.IsNullOrEmpty(uri.UserInfo))
            {
                return false;
            }

            parsed = uri;
            return true;
        }

        /// <summary>
        /// Normalizes user-supplied or remote HTTP(S) URLs (optionally upgrading http:// to https:// and
        /// adding https:// to bare hostnames) while strictly rejecting unsafe schemes (file:, javascript:, ms-msdt:, etc.).
        /// </summary>
        public static bool TryNormalizeWebUrl(string? rawUrl, bool upgradeHttpToHttps, out string normalizedUrl)
        {
            normalizedUrl = "";
            if (string.IsNullOrWhiteSpace(rawUrl))
                return false;

            string trimmed = rawUrl.Trim();
            foreach (char c in trimmed)
            {
                if (char.IsControl(c))
                    return false;
            }

            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                trimmed = "https:" + trimmed;
            }
            else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (upgradeHttpToHttps)
                    trimmed = string.Concat("https://", trimmed.AsSpan("http://".Length));
            }
            else if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // Reject any explicit non-HTTP URI scheme (javascript:, file:, ms-msdt:, data:, mailto:, etc.)
                int colonIdx = trimmed.IndexOf(':');
                int slashIdx = trimmed.IndexOf('/');
                if (colonIdx > 0 && (slashIdx < 0 || colonIdx < slashIdx))
                    return false;

                // Reject Windows/UNC paths
                if (trimmed.StartsWith('\\'))
                    return false;

                trimmed = "https://" + trimmed;
            }

            if (!IsHttpOrHttpsUri(trimmed, out var parsed) || parsed == null)
                return false;

            if (!parsed.Host.Contains('.'))
                return false;

            normalizedUrl = parsed.AbsoluteUri;
            return true;
        }
    }
}
