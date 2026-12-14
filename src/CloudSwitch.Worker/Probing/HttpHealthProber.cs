using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CloudSwitch.Worker.Probing;

public sealed class HttpHealthProberOptions
{
    public bool AllowPrivateRanges { get; set; } = false;
    public HashSet<string> AllowedHosts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int MaxRedirects { get; set; } = 3;
    public int MaxResponseBodyBytes { get; set; } = 4096;
}

public sealed class HttpHealthProber : IHttpHealthProber, IDisposable
{
    private readonly HttpHealthProberOptions _options;
    private readonly HttpClient _httpClient;

    public HttpHealthProber(IOptions<HttpHealthProberOptions>? options = null)
        : this(options?.Value ?? new HttpHealthProberOptions())
    {
    }

    public HttpHealthProber(HttpHealthProberOptions options)
    {
        _options = options ?? new HttpHealthProberOptions();
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        handler.ConnectCallback = ConnectAsync;
        _httpClient = new HttpClient(handler, disposeHandler: true);
    }

    public async Task<ProbeResult> ProbeAsync(
        Uri endpoint,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        string? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != "http" && endpoint.Scheme != "https"))
        {
            return ProbeResult.Failure(ProbeStatusCategory.SecurityPolicyViolation,
                $"Invalid URI scheme '{endpoint.Scheme}'. Only HTTP and HTTPS are permitted.");
        }

        var stopwatch = Stopwatch.StartNew();
        var currentUri = endpoint;
        var redirectsCount = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
            cts.CancelAfter(timeout);

        try
        {
            while (true)
            {
                // 1. Destination policy / SSRF check for currentUri
                var policyCheck = await ValidateDestinationPolicyAsync(currentUri, cts.Token);
                if (policyCheck != null)
                {
                    stopwatch.Stop();
                    return policyCheck;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.Add("User-Agent", "CloudSwitch-Prober/1.0");

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                }
                catch (DestinationSecurityException ex)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.SecurityPolicyViolation, ex.Message, latency: stopwatch.Elapsed);
                }
                catch (HttpRequestException ex) when (ex.InnerException is DestinationSecurityException)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.SecurityPolicyViolation, ex.InnerException.Message, latency: stopwatch.Elapsed);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.Cancelled, "Probe cancelled by caller.", latency: stopwatch.Elapsed);
                }
                catch (OperationCanceledException)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.Timeout, $"Probe timed out after {timeout.TotalSeconds:F1}s.", latency: stopwatch.Elapsed);
                }
                catch (HttpRequestException ex) when (ex.InnerException is SocketException sockEx && sockEx.SocketErrorCode == SocketError.HostNotFound)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.DnsFailure, $"DNS resolution failed for {currentUri.Host}: {ex.Message}", latency: stopwatch.Elapsed);
                }
                catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.CertificateFailure,
                        $"TLS certificate validation failed for {currentUri.Host}.", latency: stopwatch.Elapsed);
                }
                catch (HttpRequestException ex)
                {
                    stopwatch.Stop();
                    return ProbeResult.Failure(ProbeStatusCategory.ConnectionFailure, $"Connection failed to {currentUri}: {ex.Message}", latency: stopwatch.Elapsed);
                }

                using (response)
                {
                    var statusCode = (int)response.StatusCode;

                    // Handle redirects manually up to max
                    if (statusCode is 301 or 302 or 303 or 307 or 308)
                    {
                        redirectsCount++;
                        if (redirectsCount > _options.MaxRedirects)
                        {
                            stopwatch.Stop();
                            return ProbeResult.Failure(ProbeStatusCategory.HttpFailure,
                                $"Maximum redirect limit ({_options.MaxRedirects}) exceeded.",
                                statusCode: statusCode, latency: stopwatch.Elapsed);
                        }

                        var location = response.Headers.Location;
                        if (location is null)
                        {
                            stopwatch.Stop();
                            return ProbeResult.Failure(ProbeStatusCategory.HttpFailure,
                                "Redirect response did not provide a Location header.",
                                statusCode: statusCode, latency: stopwatch.Elapsed);
                        }

                        currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                        continue;
                    }

                    // Read bounded response body (up to MaxResponseBodyBytes)
                    string? snippet = null;
                    if (response.Content is not null)
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                        var buffer = new byte[_options.MaxResponseBodyBytes];
                        var bytesRead = await ReadBoundedStreamAsync(stream, buffer, cts.Token);
                        if (bytesRead > 0)
                        {
                            snippet = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                        }
                    }

                    stopwatch.Stop();
                    var latency = stopwatch.Elapsed;

                    // Check HTTP status code
                    if (statusCode < 200 || statusCode > 299)
                    {
                        return ProbeResult.Failure(ProbeStatusCategory.HttpFailure,
                            $"Endpoint returned non-success HTTP status {statusCode}.",
                            statusCode: statusCode, latency: latency);
                    }

                    // Extract observed revision from headers or body
                    var observedRevision = ExtractRevision(response, snippet);

                    if (!string.IsNullOrWhiteSpace(expectedRevision))
                    {
                        if (string.IsNullOrWhiteSpace(observedRevision))
                            return ProbeResult.Failure(ProbeStatusCategory.HttpFailure,
                                "Application revision identity is missing from the successful response.",
                                statusCode: statusCode, latency: latency);
                        if (!string.Equals(expectedRevision.Trim(), observedRevision.Trim(), StringComparison.OrdinalIgnoreCase))
                            return ProbeResult.Failure(ProbeStatusCategory.HttpFailure,
                                $"Application revision mismatch: expected '{expectedRevision}', observed '{observedRevision}'.",
                                statusCode: statusCode, latency: latency);
                    }

                    return ProbeResult.Success(statusCode, latency, observedRevision, snippet);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return ProbeResult.Failure(ProbeStatusCategory.Cancelled, "Probe cancelled by caller.", latency: stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return ProbeResult.Failure(ProbeStatusCategory.Timeout, $"Probe timed out after {timeout.TotalSeconds:F1}s.", latency: stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ProbeResult.Failure(ProbeStatusCategory.ConnectionFailure, $"Unexpected probe error: {ex.Message}", latency: stopwatch.Elapsed);
        }
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var parsed)
            ? [parsed]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        if (addresses.Any(ip => IsBlockedIp(ip, host)))
            throw new DestinationSecurityException($"Destination host '{host}' is prohibited by destination security policy.");

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception error)
            {
                socket.Dispose();
                lastError = error;
                if (cancellationToken.IsCancellationRequested)
                    throw;
            }
        }
        throw lastError ?? new SocketException((int)SocketError.ConnectionRefused);
    }

    private async Task<ProbeResult?> ValidateDestinationPolicyAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.Host;

        // If host is explicitly whitelisted for testing, allow
        if (_options.AllowedHosts.Contains(host))
            return null;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var parsedIp))
        {
            addresses = [parsedIp];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct);
            }
            catch (Exception ex)
            {
                return ProbeResult.Failure(ProbeStatusCategory.DnsFailure, $"DNS resolution failed for {host}: {ex.Message}");
            }
        }

        if (addresses.Length == 0)
            return ProbeResult.Failure(ProbeStatusCategory.DnsFailure, $"No IP addresses found for {host}.");

        foreach (var ip in addresses)
        {
            if (IsBlockedIp(ip, host))
            {
                return ProbeResult.Failure(ProbeStatusCategory.SecurityPolicyViolation,
                    $"Destination IP '{ip}' for host '{host}' is prohibited by destination security policy (SSRF protection).");
            }
        }

        return null;
    }

    private bool IsBlockedIp(IPAddress ip, string host)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 169 && bytes[1] == 254
            || ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal)
            return true;
        if (_options.AllowedHosts.Contains(host))
            return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (bytes[0] == 0 || IPAddress.IsLoopback(ip))
                return true;
            if (!_options.AllowPrivateRanges)
            {
                if (bytes[0] == 10 || bytes[0] == 127
                    || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31
                    || bytes[0] == 192 && bytes[1] == 168)
                    return true;
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !_options.AllowPrivateRanges)
        {
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6SiteLocal || (bytes[0] & 0xFE) == 0xFC)
                return true;
        }
        return false;
    }

    private static async Task<int> ReadBoundedStreamAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
            if (read == 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }

    private static string? ExtractRevision(HttpResponseMessage response, string? body)
    {
        // 1. Check custom headers
        if (response.Headers.TryGetValues("X-CloudSwitch-Revision", out var csVals))
            return csVals.FirstOrDefault();
        if (response.Headers.TryGetValues("X-App-Revision", out var appVals))
            return appVals.FirstOrDefault();
        if (response.Headers.ETag != null)
            return response.Headers.ETag.Tag.Trim('"');

        // 2. Try parse JSON body for "revision" or "version"
        if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("revision", out var revProp))
                    return revProp.ToString();
                if (doc.RootElement.TryGetProperty("version", out var verProp))
                    return verProp.ToString();
            }
            catch
            {
                // Not valid JSON or parsing error; ignore body extraction
            }
        }

        return null;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private sealed class DestinationSecurityException(string message) : Exception(message);
}
