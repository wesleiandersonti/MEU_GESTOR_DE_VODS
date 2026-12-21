using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MeuGestorVODs;

public sealed class StreamCheckOptions
{
    public int TimeoutSeconds { get; set; } = 6;
    public int MaxParallelism { get; set; } = 48;
    public int RetryCount { get; set; } = 1;
    public int RetryDelayMilliseconds { get; set; } = 250;
}

public sealed class StreamCheckItemResult
{
    public M3UEntry Entry { get; init; } = new M3UEntry();
    public string NormalizedUrl { get; init; } = string.Empty;
    public string ServerHost { get; init; } = string.Empty;
    public ItemStatus Status { get; init; }
    public bool IsOnline { get; init; }
    public double ResponseTimeMs { get; init; }
    public string Details { get; init; } = string.Empty;
    public DateTime CheckedAt { get; init; } = DateTime.Now;
}

public class StreamCheckService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, HostGate> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(1);

    private sealed class HostGate
    {
        internal readonly SemaphoreSlim Mutex = new(1, 1);
        internal DateTimeOffset NextRequestAt;
        internal DateTimeOffset PauseUntil;
        internal ItemStatus PauseStatus;
        internal string PauseReason = string.Empty;
    }

    private readonly record struct ProbeReply(HttpStatusCode Code, double LatencyMs,
        DateTimeOffset? RetryAfter);

    public StreamCheckService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxConnectionsPerServer = 1,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        _httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "MeuGestorVODs-StreamChecker/1.0");
    }

    public async Task AnalyzeAsync(
        IReadOnlyList<M3UEntry> entries,
        StreamCheckOptions options,
        Func<StreamCheckItemResult, Task> onResult,
        CancellationToken cancellationToken)
    {
        // Parallelize distinct hosts, never individual links on the same host.
        // A 429 defers the rest of that host in this run; unrelated hosts continue.
        var groups = entries.GroupBy(e => TryGetHost(UrlProbeSanitizer.Sanitize(e.Url)),
            StringComparer.OrdinalIgnoreCase);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism),
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(groups, parallelOptions, async (group, token) =>
        {
            StreamCheckItemResult? deferred = null;
            foreach (var entry in group)
            {
                token.ThrowIfCancellationRequested();
                StreamCheckItemResult result;
                if (deferred != null)
                {
                    var url = UrlProbeSanitizer.Sanitize(entry.Url);
                    result = BuildResult(entry, DuplicateDetectionService.NormalizeUrl(url), group.Key,
                        deferred.Status, 0, "ADIADO sem requisicao: " + deferred.Details);
                }
                else
                {
                    result = await CheckOneAsync(entry, options, token);
                    if (result.Status == ItemStatus.RateLimited ||
                        (result.Status == ItemStatus.Retest && result.Details.Contains("pausa do servidor", StringComparison.Ordinal)))
                        deferred = result;
                }
                await onResult(result);
            }
        });
    }

    private async Task<StreamCheckItemResult> CheckOneAsync(M3UEntry entry, StreamCheckOptions options, CancellationToken token)
    {
        var url = UrlProbeSanitizer.Sanitize(entry.Url);
        var normalized = DuplicateDetectionService.NormalizeUrl(url);
        var host = TryGetHost(url);
        if (!UrlProbeSanitizer.TryGetHttpProbeUri(url, out _, out _))
            return BuildResult(entry, normalized, host, ItemStatus.Retest, 0, "URL ou protocolo nao suportado");

        var gate = _hosts.GetOrAdd(host, _ => new HostGate());
        await gate.Mutex.WaitAsync(token);
        try
        {
            if (gate.PauseUntil > DateTimeOffset.UtcNow)
                return BuildResult(entry, normalized, host, gate.PauseStatus, 0,
                    "ADIADO sem requisicao: " + gate.PauseReason);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var head = await ProbeAsync(url, HttpMethod.Head, gate, options, token);
                    if (MustPause(head))
                        return Paused(entry, normalized, host, "HEAD", head, gate);
                    if (IsSuccess(head.Code))
                        return BuildResult(entry, normalized, host, ItemStatus.Ok, head.LatencyMs, $"HEAD {(int)head.Code}");
                    if (ShouldFallbackToGet(head.Code))
                    {
                        var get = await ProbeAsync(url, HttpMethod.Get, gate, options, token);
                        if (MustPause(get))
                            return Paused(entry, normalized, host, "GET", get, gate);
                        return BuildResult(entry, normalized, host, Classify(get.Code), get.LatencyMs, $"GET {(int)get.Code}");
                    }
                    return BuildResult(entry, normalized, host, Classify(head.Code), head.LatencyMs, $"HEAD {(int)head.Code}");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (attempt >= Math.Max(0, options.RetryCount))
                        return BuildResult(entry, normalized, host, ItemStatus.Retest, 0, "Timeout");
                }
                catch (HttpRequestException ex)
                {
                    if (attempt >= Math.Max(0, options.RetryCount))
                        return BuildResult(entry, normalized, host, ItemStatus.Retest, 0, "Falha HTTP: " + ex.HttpRequestError);
                }
                if (options.RetryDelayMilliseconds > 0)
                    await Task.Delay(options.RetryDelayMilliseconds, token);
            }
        }
        finally { gate.Mutex.Release(); }
    }

    private async Task<ProbeReply> ProbeAsync(string url, HttpMethod method, HostGate gate,
        StreamCheckOptions options, CancellationToken token)
    {
        var wait = gate.NextRequestAt - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
        gate.NextRequestAt = DateTimeOffset.UtcNow + MinRequestInterval;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2, options.TimeoutSeconds)));
        using var request = new HttpRequestMessage(method, url);
        if (method == HttpMethod.Get)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 4095);
        var sw = Stopwatch.StartNew();
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        sw.Stop();
        DateTimeOffset? retry = response.Headers.RetryAfter?.Date;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            try { retry = DateTimeOffset.UtcNow + delta; }
            catch (ArgumentOutOfRangeException) { retry = DateTimeOffset.MaxValue; }
        }
        return new ProbeReply(response.StatusCode, sw.Elapsed.TotalMilliseconds, retry);
    }

    private static bool MustPause(ProbeReply reply) =>
        reply.Code is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    private StreamCheckItemResult Paused(M3UEntry entry, string normalized, string host, string method,
        ProbeReply reply, HostGate gate)
    {
        var status = reply.Code == HttpStatusCode.TooManyRequests ? ItemStatus.RateLimited : ItemStatus.Retest;
        var now = DateTimeOffset.UtcNow;
        var minimum = now.AddMinutes(1);
        // If no Retry-After is given, choose a conservative five-minute cooldown.
        var until = reply.RetryAfter ?? now.AddMinutes(5);
        if (until < minimum) until = minimum;
        var details = $"{method} {(int)reply.Code}; pausa do servidor ate {until:O}";
        gate.PauseUntil = until;
        gate.PauseStatus = status;
        gate.PauseReason = details;
        return BuildResult(entry, normalized, host, status, reply.LatencyMs, details);
    }

    private static bool IsSuccess(HttpStatusCode code) => (int)code >= 200 && (int)code < 300;

    private static ItemStatus Classify(HttpStatusCode code)
    {
        if (IsSuccess(code)) return ItemStatus.Ok;
        return code switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => ItemStatus.Error,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ItemStatus.Restricted,
            HttpStatusCode.TooManyRequests => ItemStatus.RateLimited,
            _ => ItemStatus.Retest
        };
    }

    // Confirm a HEAD 404 with a bounded GET, and support servers that reject HEAD.
    // Never send a follow-up request to bypass 401/403/429 or a temporary 5xx.
    private static bool ShouldFallbackToGet(HttpStatusCode status) =>
        status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented or HttpStatusCode.NotFound;

    private static StreamCheckItemResult BuildResult(M3UEntry entry, string normalized, string host,
        ItemStatus status, double latencyMs, string details) => new()
    {
        Entry = entry,
        NormalizedUrl = normalized,
        ServerHost = host,
        Status = status,
        IsOnline = status == ItemStatus.Ok,
        ResponseTimeMs = latencyMs,
        Details = details,
        CheckedAt = DateTime.Now
    };

    private static string TryGetHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "desconhecido";

    public void Dispose() => _httpClient.Dispose();
}

public class DuplicateDetectionService
{
    private static readonly HashSet<string> VolatileQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "auth", "expires", "exp", "sig", "signature", "session", "sessionid", "userid", "uid", "ts"
    };

    public int MarkDuplicates(IReadOnlyList<M3UEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;

        foreach (var entry in entries)
        {
            var normalized = NormalizeUrl(entry.Url);
            entry.NormalizedUrl = normalized;

            if (!seen.Add(normalized))
            {
                entry.IsDuplicate = true;
                duplicates++;
            }
            else
            {
                entry.IsDuplicate = false;
            }
        }

        return duplicates;
    }

    public static string NormalizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url.Trim();
        }

        var basePart = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (string.IsNullOrWhiteSpace(uri.Query))
        {
            return basePart.ToLowerInvariant();
        }

        var query = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2))
            .Where(parts => parts.Length > 0 && !VolatileQueryKeys.Contains(parts[0]))
            .Select(parts => parts.Length == 2 ? $"{parts[0]}={parts[1]}" : parts[0])
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (query.Length == 0)
        {
            return basePart.ToLowerInvariant();
        }

        return $"{basePart.ToLowerInvariant()}?{string.Join("&", query)}";
    }
}

public class ServerScoreService
{
    public List<ServerScoreResult> Calculate(IReadOnlyList<M3UEntry> entries)
    {
        var result = entries
            .Where(e => (e.CheckStatus == ItemStatus.Ok || e.CheckStatus == ItemStatus.Error) && !string.IsNullOrWhiteSpace(e.ServerHost) && !string.Equals(e.ServerHost, "desconhecido", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.ServerHost, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var total = group.Count();
                var online = group.Count(x => x.CheckStatus == ItemStatus.Ok);
                var offline = total - online;
                var avg = group.Where(x => x.ResponseTimeMs > 0).Select(x => x.ResponseTimeMs).DefaultIfEmpty(0).Average();
                var successRate = total == 0 ? 0 : (double)online / total * 100.0;
                var latencyScore = avg <= 0 ? 0 : Math.Max(0, 100 - (avg / 6.0));
                var score = Math.Round(successRate * 0.75 + latencyScore * 0.25, 1);

                return new ServerScoreResult
                {
                    Host = group.Key,
                    TotalLinks = total,
                    OnlineLinks = online,
                    OfflineLinks = offline,
                    SuccessRate = Math.Round(successRate, 1),
                    AverageResponseMs = Math.Round(avg, 1),
                    Score = score,
                    Quality = ToQuality(score)
                };
            })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.TotalLinks)
            .ToList();

        return result;
    }

    private static ServerQuality ToQuality(double score)
    {
        if (score >= 85) return ServerQuality.Excelente;
        if (score >= 70) return ServerQuality.Bom;
        if (score >= 50) return ServerQuality.Regular;
        return ServerQuality.Ruim;
    }
}
