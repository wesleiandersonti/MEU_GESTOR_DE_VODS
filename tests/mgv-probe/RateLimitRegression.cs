using MeuGestorVODs;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static class RateLimitRegression
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception("RATE-LIMIT REGRESSION: " + message);
        Console.WriteLine("PASS: " + message);
    }

    private static async Task<StreamCheckItemResult[]> Run(StreamCheckService service, Loopback fixture, int count)
    {
        var results = new ConcurrentBag<StreamCheckItemResult>();
        var entries = Enumerable.Range(0, count).Select(i => new M3UEntry {
            Url = fixture.Url + "movie/" + i + ".webm", Name = "Fixture " + i, GroupTitle = "Filmes"
        }).ToList();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await service.AnalyzeAsync(entries, new StreamCheckOptions {
            TimeoutSeconds = 4, MaxParallelism = 10, RetryCount = 1, RetryDelayMilliseconds = 5
        }, result => { results.Add(result); return Task.CompletedTask; }, timeout.Token);
        return results.ToArray();
    }

    internal static async Task VerifyAsync()
    {
        // Real HttpClient, local deterministic HTTP only. Never contacts Wikimedia.
        using (var fixture = new Loopback(_ => 429))
        using (var service = new StreamCheckService())
        {
            var results = await Run(service, fixture, 8);
            Require(results.Length == 8 && results.All(x => !x.IsOnline && x.Status.ToString() == "RateLimited"),
                "HTTP 429 and queued siblings are LIMITED, never OFFLINE");
            Require(fixture.Requests == 1, "first 429 stops same-host queue; no GET fallback or retry");
            var repeated = await Run(service, fixture, 2);
            Require(repeated.All(x => x.Status.ToString() == "RateLimited") && fixture.Requests == 1,
                "Retry-After honored even on another check in same service");
            var row = results[0].Entry;
            row.CheckStatus = results[0].Status;
            row.LastCheckedAt = results[0].CheckedAt;
            row.ManualMediaKind = M3UMediaKind.Vod;
            Require(!OfflineRemovalPolicy.ShouldRemove(row.LastCheckedAt, row.CheckStatus == ItemStatus.Error),
                "limited item protected from removal");
            var item = CatalogSyncItem.FromEntry(row);
            Require(item.reported_status == "NOT_CHECKED" && CatalogSyncProtocol.PrepareMany(new[]{item}).Total == 0,
                "limited classified item cannot be sent to CentralHub");
        }
        using (var fixture = new Loopback(_ => 429))
        using (var service = new StreamCheckService())
        using (var maintenance = new LinkHealthService(service))
        {
            var first = await maintenance.CheckAsync(fixture.Url + "scheduled.webm");
            Require(!first.IsOnline && !first.IsConfirmedOffline && first.Status == ItemStatus.RateLimited,
                "scheduled monitor cannot archive a 429 as offline");
            var manual = await Run(service, fixture, 3);
            Require(manual.All(x => x.Status == ItemStatus.RateLimited) && fixture.Requests == 1,
                "scheduled and manual checker share cooldown");
        }
        using (var fixture = new Loopback(_ => 200))
        using (var service = new StreamCheckService())
        {
            var results = await Run(service, fixture, 3);
            Require(results.All(x => x.IsOnline) && fixture.Requests == 3,
                "HTTP 200 remains ONLINE when host does not impose a limit");
        }
        var scores = new ServerScoreService().Calculate(new[] {
            new M3UEntry { ServerHost = "fixture.invalid", CheckStatus = ItemStatus.Ok, ResponseTimeMs = 30 },
            new M3UEntry { ServerHost = "fixture.invalid", CheckStatus = ItemStatus.RateLimited },
            new M3UEntry { ServerHost = "pending.invalid", CheckStatus = ItemStatus.Retest }
        });
        Require(scores.Count == 1 && scores[0].OnlineLinks == 1 && scores[0].OfflineLinks == 0,
            "inconclusive records do not degrade server availability score");
        using (var fixture = new Loopback(method => method == "HEAD" ? 405 : 429))
        using (var service = new StreamCheckService())
        {
            var results = await Run(service, fixture, 5);
            Require(results.All(x => x.Status.ToString() == "RateLimited") && fixture.Requests == 2,
                "GET 429 after unsupported HEAD blocks retry and remaining queue");
        }
        using (var fixture = new Loopback(method => method == "HEAD" ? 405 : 206))
        using (var service = new StreamCheckService())
        {
            var result = (await Run(service, fixture, 1)).Single();
            Require(result.IsOnline && result.Details == "GET 206" && fixture.Requests == 2,
                "valid partial HTTP response stays ONLINE");
        }
        using (var fixture = new Loopback(_ => 404))
        using (var service = new StreamCheckService())
        {
            var result = (await Run(service, fixture, 1)).Single();
            Require(!result.IsOnline && result.Status == ItemStatus.Error, "confirmed 404 stays OFFLINE");
        }
        using (var fixture = new Loopback(_ => 403))
        using (var service = new StreamCheckService())
        {
            var result = (await Run(service, fixture, 1)).Single();
            Require(!result.IsOnline && result.Status.ToString() == "Restricted", "403 is restricted, not offline");
        }
        using (var fixture = new Loopback(method => method == "HEAD" ? 405 : 416))
        using (var service = new StreamCheckService())
        {
            var result = (await Run(service, fixture, 1)).Single();
            Require(!result.IsOnline && result.Status.ToString() == "Retest", "416 is not proof of availability");
        }
        using (var fixture = new Loopback(_ => 503))
        using (var service = new StreamCheckService())
        {
            var result = (await Run(service, fixture, 1)).Single();
            Require(!result.IsOnline && result.Status.ToString() == "Retest", "503 is temporary, not offline");
        }
    }

    private sealed class Loopback : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<string,int> _respond;
        private readonly Task _worker;
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);
        internal string Url { get; }

        internal Loopback(Func<string,int> respond)
        {
            _respond = respond;
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
            _worker = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (string.IsNullOrEmpty(line)) continue;
                    string? header;
                    do { header = await reader.ReadLineAsync(_cts.Token); } while (!string.IsNullOrEmpty(header));
                    var method = line.Split(' ')[0];
                    Interlocked.Increment(ref _requests);
                    int code = _respond(method);
                    var retry = code == 429 ? "Retry-After: 90\r\n" : "";
                    var range = code == 206 ? "Content-Range: bytes 0-0/1\r\n" : "";
                    var body = code == 206 && method == "GET" ? "x" : "";
                    var payload = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} Fixture\r\n{retry}{range}Content-Type: video/webm\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(payload, _cts.Token);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (SocketException) when (_cts.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _worker.GetAwaiter().GetResult(); }
            finally { _cts.Dispose(); }
        }
    }
}
