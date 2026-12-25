using System.Net;
using System.Net.Sockets;
using LinkManager.Engine;

namespace LinkManager.Network;

/// <summary>
/// Tests internet connectivity for a specific adapter by probing through its local IP.
///
/// Strategy:
///   1. (Optional) ICMP fast-fail: if ALL pings fail, skip HTTP entirely — adapter is dead.
///      ICMP success is ignored; it can never declare an adapter healthy by itself, because
///      ISP edge equipment commonly responds to pings for 8.8.8.8/1.1.1.1 even when upstream
///      transit is severed (DNS proxy hijacking).
///
///   2. HTTP quorum: run all HTTP probes in parallel. Each validates the response body/status
///      against the expected value for that endpoint. At least ProbeQuorum endpoints must pass
///      content validation for the adapter to be declared healthy.
///      A captive portal or transparent proxy will fail content validation even if it returns
///      HTTP 200, preventing ISP-level false positives.
///
/// An adapter is healthy only if HTTP quorum is met.
/// An adapter is dead if ICMP fast-fail fires OR HTTP quorum is not met.
/// </summary>
public sealed class ConnectivityProbe : IConnectivityProber
{
    private readonly List<string> _icmpEndpoints;
    private readonly List<HttpProbeTarget> _httpTargets;
    private readonly int _timeoutMs;
    private readonly int _quorum;
    private readonly bool _enableIcmp;
    private readonly Action<string> _log;

    // ── Well-known endpoint validators ────────────────────────────────────────

    // Maps URL prefixes to the validator that checks the response is genuine.
    private static readonly Dictionary<string, Func<HttpResponseMessage, string, bool>> _knownValidators =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // ── Microsoft ────────────────────────────────────────────────────

            // Microsoft NCSI (modern): must return exactly "Microsoft Connect Test"
            ["http://www.msftconnecttest.com/connecttest.txt"] =
                (r, body) => r.IsSuccessStatusCode &&
                             body.Trim().Equals("Microsoft Connect Test", StringComparison.Ordinal),

            // Microsoft NCSI (legacy): must return exactly "Microsoft NCSI"
            ["http://www.msftncsi.com/ncsi.txt"] =
                (r, body) => r.IsSuccessStatusCode &&
                             body.Trim().Equals("Microsoft NCSI", StringComparison.Ordinal),

            // ── Google ───────────────────────────────────────────────────────

            // Google NCSI (desktop): 204 No Content — captive portals typically return 200+HTML
            ["https://www.google.com/generate_204"] =
                (r, _) => (int)r.StatusCode == 204,

            // Google NCSI (Android): same contract, different host — tests a second Google PoP
            ["http://connectivitycheck.gstatic.com/generate_204"] =
                (r, _) => (int)r.StatusCode == 204,

            // Google static CDN 204: yet another independent Google endpoint
            ["http://www.gstatic.com/generate_204"] =
                (r, _) => (int)r.StatusCode == 204,

            // ── Cloudflare ───────────────────────────────────────────────────

            // Cloudflare trace endpoint: plain-text diagnostics, not behind WAF.
            // Genuine response always contains the "visit_scheme=" key.
            ["https://1.1.1.1/cdn-cgi/trace"] =
                (r, body) => r.IsSuccessStatusCode &&
                             body.Contains("visit_scheme=", StringComparison.OrdinalIgnoreCase),

            // Cloudflare captive portal check (kept for compatibility with existing configs)
            ["https://cp.cloudflare.com"] =
                (r, _) => (int)r.StatusCode == 204,
            ["http://cp.cloudflare.com"] =
                (r, _) => (int)r.StatusCode == 204,

            // ── Mozilla ──────────────────────────────────────────────────────

            // Firefox NCSI: must return exactly "success" (plain text, no HTML)
            ["http://detectportal.firefox.com/success.txt"] =
                (r, body) => r.IsSuccessStatusCode &&
                             body.Trim().Equals("success", StringComparison.OrdinalIgnoreCase),

            // ── GNOME / Linux ────────────────────────────────────────────────

            // NetworkManager NCSI: must return exactly "NetworkManager is online"
            ["http://nmcheck.gnome.org/check_network_status.txt"] =
                (r, body) => r.IsSuccessStatusCode &&
                             body.Trim().Equals("NetworkManager is online", StringComparison.OrdinalIgnoreCase),
        };

    // ── Constructor ───────────────────────────────────────────────────────────

    public ConnectivityProbe(
        List<string> icmpEndpoints,
        List<string> httpEndpoints,
        int timeoutMs,
        int quorum,
        bool enableIcmp = true,
        Action<string>? log = null)
    {
        _icmpEndpoints = icmpEndpoints;
        _timeoutMs = timeoutMs;
        _enableIcmp = enableIcmp;
        _log = log ?? (_ => { });

        // Auto-clamp quorum to a valid range so misconfiguration can't break things
        int effectiveQuorum = Math.Clamp(quorum, 1, Math.Max(1, httpEndpoints.Count));
        if (effectiveQuorum != quorum)
            _log($"[Probe] ProbeQuorum clamped from {quorum} to {effectiveQuorum} " +
                 $"(must be between 1 and endpoint count {httpEndpoints.Count})");
        _quorum = effectiveQuorum;

        // Pre-build target descriptors so we don't re-lookup validators on every probe
        _httpTargets = httpEndpoints.Select(url =>
        {
            _knownValidators.TryGetValue(url, out var validator);
            return new HttpProbeTarget(url, validator);
        }).ToList();
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Probes connectivity through the given source IP (and optional interface index / DNS servers).
    /// Returns true only if the HTTP quorum is met with content-validated responses.
    /// </summary>
    public async Task<bool> CheckConnectivity(
        string sourceIp,
        int interfaceIndex = -1,
        IReadOnlyList<IPAddress>? dnsServers = null,
        CancellationToken ct = default)
    {
        var sourceIpAddr = IPAddress.Parse(sourceIp);

        // ── Phase 1: Parallel ICMP fast-fail (optional) ─────────────────────
        // Fire all ICMP probes in parallel and exit on the first true IP_SUCCESS.
        // If every ICMP probe fails, skip the slower HTTP probes — clearly dead.
        // ICMP success alone never declares an adapter healthy; HTTP quorum is still required.
        if (_enableIcmp && _icmpEndpoints.Count > 0)
        {
            using var icmpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var icmpTasks = _icmpEndpoints
                .Select(endpoint => PingIcmpAsync(sourceIpAddr, endpoint, interfaceIndex, dnsServers, icmpCts.Token))
                .ToList();

            bool anyIcmpOk = false;
            while (icmpTasks.Count > 0)
            {
                var finished = await Task.WhenAny(icmpTasks).WaitAsync(ct);
                icmpTasks.Remove(finished);

                var (endpoint, ok) = await finished;
                if (ok)
                {
                    icmpCts.Cancel();
                    _log($"[Probe] {sourceIp} ICMP OK → {endpoint} (informational only, not sufficient for health)");
                    anyIcmpOk = true;
                    break;
                }
            }

            if (!anyIcmpOk)
            {
                _log($"[Probe] {sourceIp} ICMP fast-fail — all pings failed, skipping HTTP");
                return false;
            }
        }

        // ── Phase 2: Parallel HTTP quorum with early exit ───────────────────
        // Exit as soon as quorum is met or becomes mathematically unreachable.
        using var quorumCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var probeTasks = _httpTargets
            .Select(target => ProbeHttpValidated(sourceIpAddr, sourceIp, interfaceIndex, dnsServers, target, quorumCts.Token))
            .ToList();

        int passed = 0;
        int remaining = probeTasks.Count;

        while (probeTasks.Count > 0)
        {
            var finished = await Task.WhenAny(probeTasks).WaitAsync(ct);
            probeTasks.Remove(finished);
            remaining--;

            if (await finished)
                passed++;

            if (passed >= _quorum)
            {
                quorumCts.Cancel();
                _log($"[Probe] {sourceIp} HTTP quorum met: {passed}/{_httpTargets.Count} passed (need {_quorum}) → HEALTHY");
                return true;
            }

            if (passed + remaining < _quorum)
            {
                quorumCts.Cancel();
                _log($"[Probe] {sourceIp} HTTP quorum unreachable: {passed}/{_httpTargets.Count} passed, " +
                     $"{remaining} remaining (need {_quorum}) → DEAD");
                return false;
            }
        }

        bool healthy = passed >= _quorum;
        _log($"[Probe] {sourceIp} HTTP quorum: {passed}/{_httpTargets.Count} passed, " +
             $"need {_quorum} → {(healthy ? "HEALTHY" : "DEAD")}");

        return healthy;
    }

    // ── ICMP ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends an IPv4 ICMP echo request via Win32 IcmpSendEcho2Ex bound to the adapter's source IP.
    /// </summary>
    private async Task<(string Endpoint, bool Ok)> PingIcmpAsync(
        IPAddress sourceIpAddr,
        string endpoint,
        int interfaceIndex,
        IReadOnlyList<IPAddress>? dnsServers,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            IPAddress? destIp;
            if (IPAddress.TryParse(endpoint, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                destIp = parsed;
            }
            else
            {
                destIp = await AdapterDnsResolver.ResolveIpv4Async(
                    endpoint,
                    sourceIpAddr,
                    interfaceIndex,
                    dnsServers,
                    _timeoutMs,
                    ct);
            }

            if (destIp == null)
                return (endpoint, false);

            bool ok = await Task.Run(() => NativeIcmp.SendEcho(sourceIpAddr, destIp, _timeoutMs), ct);
            return (endpoint, ok);
        }
        catch
        {
            return (endpoint, false);
        }
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends an HTTP GET request bound to the given source IP and validates the response
    /// against the expected content for that endpoint.
    /// For well-known endpoints, validates exact body/status.
    /// For unknown endpoints, applies captive-portal heuristics.
    /// </summary>
    private async Task<bool> ProbeHttpValidated(
        IPAddress sourceIpAddr,
        string sourceIp,
        int interfaceIndex,
        IReadOnlyList<IPAddress>? dnsServers,
        HttpProbeTarget target,
        CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(_timeoutMs);

            var handler = new SocketsHttpHandler
            {
                // Bypass system/localhost proxies so probes test the bound adapter directly
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(_timeoutMs),
                // Disable auto-redirect: a redirect is itself a signal of captive portal
                AllowAutoRedirect = false,
                // Resolve DNS and bind TCP socket to the specific adapter
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var targetIp = await AdapterDnsResolver.ResolveIpv4Async(
                        context.DnsEndPoint.Host,
                        sourceIpAddr,
                        interfaceIndex,
                        dnsServers,
                        _timeoutMs,
                        cancellationToken);

                    if (targetIp == null)
                        throw new InvalidOperationException(
                            $"DNS resolution failed for {context.DnsEndPoint.Host} via {sourceIp}");

                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    AdapterDnsResolver.BindSocketToAdapter(socket, sourceIpAddr, interfaceIndex);
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(targetIp, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };

            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(_timeoutMs)
            };

            // Use GET (not HEAD) so we can read and validate the response body
            using var request = new HttpRequestMessage(HttpMethod.Get, target.Url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);

            // Read body (limit to 2KB — enough for content validation, avoids large payloads)
            using var contentStream = await response.Content.ReadAsStreamAsync(probeCts.Token);
            using var reader = new StreamReader(contentStream);
            var buffer = new char[2048];
            int read = await reader.ReadAsync(buffer.AsMemory(), probeCts.Token);
            string body = new string(buffer, 0, read);

            bool valid;
            string reason;

            if (target.Validator != null)
            {
                // Well-known endpoint: use its specific validator
                valid = target.Validator(response, body);
                reason = valid ? "content validated" : "content mismatch (likely captive portal or proxy)";
            }
            else
            {
                // Unknown endpoint: apply generic captive-portal heuristics
                (valid, reason) = GenericValidate(response, body, target.Url);
            }

            _log($"[Probe] {sourceIp} HTTP {(valid ? "✓" : "✗")} → {target.Url} " +
                 $"[{(int)response.StatusCode}] — {reason}");
            return valid;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _log($"[Probe] {sourceIp} HTTP ✗ → {target.Url} — exception: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Heuristic captive-portal detection for endpoints not in the known-validators map.
    /// Returns (isGenuine, reasonString).
    /// </summary>
    private static (bool valid, string reason) GenericValidate(
        HttpResponseMessage response, string body, string url)
    {
        // Reject redirects — genuine connectivity probes don't redirect
        if ((int)response.StatusCode is >= 300 and < 400)
            return (false, $"unexpected redirect {(int)response.StatusCode} — captive portal suspected");

        // Reject non-2xx (error pages, etc.)
        if (!response.IsSuccessStatusCode)
            return (false, $"non-success status {(int)response.StatusCode}");

        // Reject if the content-type looks like HTML — a connectivity probe should never
        // return HTML unless it's a captive portal landing page
        var ct = response.Content.Headers.ContentType?.MediaType ?? "";
        if (ct.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            return (false, "response is HTML — likely captive portal");

        // Reject if body is suspiciously large (connectivity probes return tiny responses)
        if (body.Length >= 2048)
            return (false, "response body too large (≥2KB) — likely captive portal page");

        return (true, "generic heuristics passed");
    }

    // ── Internal types ────────────────────────────────────────────────────────

    private sealed record HttpProbeTarget(
        string Url,
        Func<HttpResponseMessage, string, bool>? Validator);
}
