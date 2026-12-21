using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MeuGestorVODs;

public enum ItemStatus
{
    Checking,
    Ok,
    Error
}

public enum ServerQuality
{
    Excelente,
    Bom,
    Regular,
    Ruim
}

public class ServerScoreResult
{
    public string Host { get; set; } = string.Empty;
    public int TotalLinks { get; set; }
    public int OnlineLinks { get; set; }
    public int OfflineLinks { get; set; }
    public double SuccessRate { get; set; }
    public double AverageResponseMs { get; set; }
    public double Score { get; set; }
    public ServerQuality Quality { get; set; } = ServerQuality.Regular;
}

public class M3UEntry : INotifyPropertyChanged
{
    private bool _isSelected;
    private ItemStatus _checkStatus = ItemStatus.Error;
    private bool _isDuplicate;
    private string _normalizedUrl = string.Empty;
    private string _serverHost = string.Empty;
    private double _responseTimeMs;
    private DateTime? _lastCheckedAt;
    private string _checkDetails = string.Empty;
    private M3UMediaKind? _manualMediaKind;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string GroupTitle { get; set; } = string.Empty;
    public string Category { get; set; } = "Sem Categoria";
    public string SubCategory { get; set; } = "Geral";
    public string LogoUrl { get; set; } = string.Empty;
    public string TvgId { get; set; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }

    public ItemStatus CheckStatus
    {
        get => _checkStatus;
        set
        {
            if (_checkStatus == value) return;
            _checkStatus = value;
            OnPropertyChanged(nameof(CheckStatus));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsOnline));
        }
    }

    public bool IsDuplicate
    {
        get => _isDuplicate;
        set
        {
            if (_isDuplicate == value) return;
            _isDuplicate = value;
            OnPropertyChanged(nameof(IsDuplicate));
            OnPropertyChanged(nameof(DuplicateText));
        }
    }

    public string NormalizedUrl
    {
        get => _normalizedUrl;
        set
        {
            if (_normalizedUrl == value) return;
            _normalizedUrl = value;
            OnPropertyChanged(nameof(NormalizedUrl));
        }
    }

    public string ServerHost
    {
        get => _serverHost;
        set
        {
            if (_serverHost == value) return;
            _serverHost = value;
            OnPropertyChanged(nameof(ServerHost));
        }
    }

    public double ResponseTimeMs
    {
        get => _responseTimeMs;
        set
        {
            if (Math.Abs(_responseTimeMs - value) < 0.01) return;
            _responseTimeMs = value;
            OnPropertyChanged(nameof(ResponseTimeMs));
        }
    }

    public DateTime? LastCheckedAt
    {
        get => _lastCheckedAt;
        set
        {
            if (_lastCheckedAt == value) return;
            _lastCheckedAt = value;
            OnPropertyChanged(nameof(LastCheckedAt));
        }
    }

    public string CheckDetails
    {
        get => _checkDetails;
        set
        {
            if (_checkDetails == value) return;
            _checkDetails = value;
            OnPropertyChanged(nameof(CheckDetails));
        }
    }

    public bool IsOnline => CheckStatus == ItemStatus.Ok;
    public string DuplicateText => IsDuplicate ? "Sim" : "Nao";
    public string StatusText => CheckStatus switch
    {
        ItemStatus.Checking => "CHECKING",
        ItemStatus.Ok => "ONLINE",
        ItemStatus.Error => "OFFLINE",
        _ => "-"
    };

    // Explicit override is scoped to the currently loaded entry. It is not a checker result.
    [System.Text.Json.Serialization.JsonIgnore]
    public M3UMediaKind? ManualMediaKind
    {
        get => _manualMediaKind;
        set
        {
            if (value.HasValue && !Enum.IsDefined(value.Value))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_manualMediaKind == value) return;
            _manualMediaKind = value;
            OnPropertyChanged(nameof(ManualMediaKind));
            OnPropertyChanged(nameof(MediaKindText));
        }
    }

    public string MediaKindText => M3UMediaClassifier.Classify(this) switch
    {
        M3UMediaKind.Live => ManualMediaKind.HasValue ? "LIVE (manual)" : "LIVE",
        M3UMediaKind.Vod => ManualMediaKind.HasValue ? "VOD (manual)" : "VOD",
        _ => "Não classificado"
    };
    public string GroupDisplay => $"{Category} | {SubCategory}";
    public string GroupKey => $"{Category}|{SubCategory}";

    public string SanitizedName
    {
        get
        {
            var name = Name;
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }

            return string.IsNullOrWhiteSpace(name) ? "unknown" : name;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public static class M3UParser
{
    public static List<M3UEntry> Parse(string content)
    {
        var entries = new List<M3UEntry>();
        if (IsHtmlDocument(content) || IsHlsManifest(content)) return entries;
        var lines = content.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        var fallbackIndex = 1;
        string? pending = null;
        string? extGroup = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim().TrimStart('\uFEFF').Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pending = line;
                extGroup = null;
                continue;
            }
            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase) && pending != null)
            {
                extGroup = line.Substring(8).Trim();
                continue;
            }
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            if (!LooksLikeStreamUrl(line))
            {
                pending = null;
                extGroup = null;
                continue;
            }

            var rawGroup = pending == null ? string.Empty : ExtractAttribute(pending, "group-title");
            if (string.IsNullOrWhiteSpace(rawGroup)) rawGroup = extGroup ?? string.Empty;
            var (category, subCategory, groupDisplay) = ParseGroupTitle(rawGroup);
            var tvgId = pending == null ? string.Empty : ExtractAttribute(pending, "tvg-id") ?? string.Empty;
            var name = pending == null ? null : ExtractAttribute(pending, "tvg-name");
            if (string.IsNullOrWhiteSpace(name) && pending != null) name = ExtractName(pending);
            if (string.IsNullOrWhiteSpace(name)) name = $"Stream {fallbackIndex++}";

            entries.Add(new M3UEntry
            {
                Url = line,
                Id = string.IsNullOrWhiteSpace(tvgId) ? Guid.NewGuid().ToString("N")[..8] : tvgId,
                TvgId = tvgId,
                Name = name,
                GroupTitle = groupDisplay,
                Category = category,
                SubCategory = subCategory,
                LogoUrl = pending == null ? string.Empty : ExtractAttribute(pending, "tvg-logo") ?? string.Empty
            });
            pending = null;
            extGroup = null;
        }
        return entries;
    }

    public static bool IsHtmlDocument(string content)
    {
        var start = content.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return Regex.IsMatch(start, @"^(?:<!doctype\s+html\b|<html\b|<head\b|<body\b)", RegexOptions.IgnoreCase);
    }

    private static bool IsHlsManifest(string content)
    {
        return content.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(content, @"(?im)^\s*#EXT-X-(?:STREAM-INF|I-FRAME-STREAM-INF|TARGETDURATION|MEDIA-SEQUENCE|PLAYLIST-TYPE|ENDLIST)(?:[:\s]|$)");
    }

    public static List<M3UEntry> ParseRemote(string content, Uri? source, string? originalUrl = null)
    {
        if (IsHtmlDocument(content))
            throw new InvalidDataException("A URL retornou uma pagina HTML. Informe uma playlist M3U direta.");

        // An HLS manifest describes one stream, not a catalog of individual segments.
        // Keep the original address and do not infer LIVE/VOD from a .m3u8 extension.
        if (IsHlsManifest(content))
        {
            string? address = originalUrl ?? source?.OriginalString;
            if (address == null || !Uri.TryCreate(address, UriKind.Absolute, out var manifest) ||
                manifest.Scheme is not ("http" or "https"))
                throw new InvalidDataException("Informe a URL original do manifesto HLS.");
            return new List<M3UEntry> { new()
            {
                Id = Guid.NewGuid().ToString("N")[..8], Name = "Stream HLS", Url = address,
                Category = "Sem Categoria", SubCategory = "Geral", GroupTitle = "Sem Categoria | Geral"
            } };
        }

        var entries = Parse(content);
        if (entries.Count == 0)
            throw new InvalidDataException("A resposta nao contem links M3U validos. A lista atual foi preservada.");

        if (source != null && source.Scheme == "https" &&
            string.Equals(source.Host, "iptv-org.github.io", StringComparison.OrdinalIgnoreCase) &&
            source.AbsolutePath.StartsWith("/iptv/", StringComparison.OrdinalIgnoreCase) &&
            source.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Category, "Canais", StringComparison.OrdinalIgnoreCase)) continue;
                var original = entry.Category;
                if (!string.Equals(entry.SubCategory, "Geral", StringComparison.OrdinalIgnoreCase))
                    original += " | " + entry.SubCategory;
                entry.Category = "Canais";
                entry.SubCategory = original;
                entry.GroupTitle = "Canais | " + original;
            }
        }
        return entries;
    }

    private static bool LooksLikeStreamUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        return uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("rtmp", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("udp", StringComparison.OrdinalIgnoreCase);
    }

    private static (string category, string subCategory, string groupDisplay) ParseGroupTitle(string rawGroupTitle)
    {
        var value = (rawGroupTitle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return ("Sem Categoria", "Geral", "Sem Categoria | Geral");
        }

        var primarySeparator = value.Contains('|') ? '|' : value.Contains('>') ? '>' : '\0';
        if (primarySeparator != '\0')
        {
            var parts = value.Split(primarySeparator, StringSplitOptions.RemoveEmptyEntries)
                             .Select(p => p.Trim())
                             .Where(p => !string.IsNullOrWhiteSpace(p))
                             .ToArray();
            if (parts.Length >= 2)
            {
                var category = parts[0];
                var subCategory = string.Join(" | ", parts.Skip(1));
                return (category, subCategory, $"{category} | {subCategory}");
            }
        }

        return (value, "Geral", $"{value} | Geral");
    }

    private static string? ExtractAttribute(string line, string attribute)
    {
        var pattern = $"{attribute}=\"([^\"]*)\"";
        var match = Regex.Match(line, pattern, RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ExtractName(string line)
    {
        bool quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ',' && !quoted && i + 1 < line.Length)
                return line[(i + 1)..].Trim();
        }
        return null;
    }
}

public enum M3UMediaKind { Unknown, Live, Vod }

public static class M3UMediaClassifier
{
    private static readonly HashSet<string> LiveLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Canais", "24 Horas", "Ao Vivo", "Live", "Live TV", "TV ao vivo", "Channels"
    };
    private static readonly HashSet<string> VodLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "VOD", "Filmes", "Movies", "Movie", "Series", "Séries", "Novelas", "TV Shows"
    };

    public static M3UMediaKind Classify(M3UEntry entry)
    {
        // Unknown can also be an explicit choice; null alone means automatic.
        if (entry.ManualMediaKind.HasValue) return entry.ManualMediaKind.Value;
        bool live = false, vod = false;
        foreach (var part in (entry.Category + "|" + entry.SubCategory).Split('|', '>'))
        {
            var label = part.Trim();
            live |= LiveLabels.Contains(label);
            vod |= VodLabels.Contains(label);
        }

        // The canonical category set by a trusted live catalog is explicit.
        if (string.Equals(entry.Category, "Canais", StringComparison.OrdinalIgnoreCase))
            return M3UMediaKind.Live;

        if (Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri))
        {
            foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(1))
            {
                live |= segment.Equals("live", StringComparison.OrdinalIgnoreCase) ||
                        segment.Equals("channel", StringComparison.OrdinalIgnoreCase) ||
                        segment.Equals("channels", StringComparison.OrdinalIgnoreCase);
                vod |= segment.Equals("movie", StringComparison.OrdinalIgnoreCase) ||
                       segment.Equals("movies", StringComparison.OrdinalIgnoreCase) ||
                       segment.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                       segment.Equals("vod", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (live == vod) return M3UMediaKind.Unknown;
        return live ? M3UMediaKind.Live : M3UMediaKind.Vod;
    }
}

public class M3UService : IDisposable
{
    private readonly HttpClient _httpClient;

    public M3UService()
    {
        _httpClient = new HttpClient();
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "MeuGestorVODs/1.0");
    }

    public async Task<List<M3UEntry>> LoadFromUrlAsync(string url)
    {
        using var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsStringAsync();
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) &&
            !content.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A URL retornou uma pagina HTML. Informe uma playlist M3U direta.");

        return M3UParser.ParseRemote(content, response.RequestMessage?.RequestUri, url);
    }

    public List<M3UEntry> ParseFromString(string content)
    {
        return M3UParser.Parse(content);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public class DownloadService : IDisposable
{
    private readonly HttpClient _httpClient;

    public DownloadService()
    {
        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    }

    public class DownloadProgressInfo
    {
        public double Percent { get; set; }
        public long DownloadedBytes { get; set; }
        public long TotalBytes { get; set; }
        public double SpeedBytesPerSecond { get; set; }
    }

    public Task DownloadFileAsync(string url, string outputPath, IProgress<double> progress)
    {
        return DownloadFileAsync(url, outputPath, progress, CancellationToken.None, null);
    }

    public Task DownloadFileAsync(string url, string outputPath, IProgress<DownloadProgressInfo> progress, CancellationToken cancellationToken, ManualResetEventSlim? pauseGate)
    {
        return DownloadFileCoreAsync(url, outputPath, progress, cancellationToken, pauseGate, null);
    }

    public Task DownloadFileAsync(
        string url,
        string outputPath,
        IProgress<DownloadProgressInfo> progress,
        CancellationToken cancellationToken,
        ManualResetEventSlim? globalPauseGate,
        ManualResetEventSlim? itemPauseGate)
    {
        return DownloadFileCoreAsync(url, outputPath, progress, cancellationToken, globalPauseGate, itemPauseGate);
    }

    public async Task DownloadFileAsync(
        string url,
        string outputPath,
        IProgress<double> progress,
        CancellationToken cancellationToken,
        ManualResetEventSlim? pauseGate)
    {
        var richProgress = new Progress<DownloadProgressInfo>(p => progress.Report(p.Percent));
        await DownloadFileCoreAsync(url, outputPath, richProgress, cancellationToken, pauseGate, null);
    }

    private async Task DownloadFileCoreAsync(
        string url,
        string outputPath,
        IProgress<DownloadProgressInfo> progress,
        CancellationToken cancellationToken,
        ManualResetEventSlim? globalPauseGate,
        ManualResetEventSlim? itemPauseGate)
    {
        var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1L;
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[81920];
        long totalRead = 0;
        var startedAt = DateTime.UtcNow;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            globalPauseGate?.Wait(cancellationToken);
            itemPauseGate?.Wait(cancellationToken);

            var read = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            totalRead += read;

            var elapsedSeconds = Math.Max((DateTime.UtcNow - startedAt).TotalSeconds, 0.001);
            var speed = totalRead / elapsedSeconds;
            var percent = totalBytes > 0 ? (double)totalRead / totalBytes * 100d : 0d;

            progress.Report(new DownloadProgressInfo
            {
                Percent = percent,
                DownloadedBytes = totalRead,
                TotalBytes = totalBytes,
                SpeedBytesPerSecond = speed
            });
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public class LinkCheckResult
{
    public bool IsOnline { get; set; }
    public string Details { get; set; } = string.Empty;
}

public class LinkHealthService : IDisposable
{
    private readonly HttpClient _httpClient;

    public LinkHealthService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };

        _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "MeuGestorVODs-LinkChecker/1.0");
    }

    public async Task<LinkCheckResult> CheckAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new LinkCheckResult { IsOnline = false, Details = "URL vazia" };
        }

        if (url.StartsWith("[LOCAL]", StringComparison.OrdinalIgnoreCase))
        {
            return new LinkCheckResult { IsOnline = true, Details = "Arquivo local" };
        }

        var probeUrl = UrlProbeSanitizer.Sanitize(url);
        if (string.IsNullOrWhiteSpace(probeUrl))
        {
            return new LinkCheckResult { IsOnline = false, Details = "URL invalida" };
        }

        if (!UrlProbeSanitizer.TryGetHttpProbeUri(probeUrl, out _, out _))
        {
            return new LinkCheckResult { IsOnline = false, Details = "Protocolo nao suportado" };
        }

        try
        {
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, probeUrl);
            using var headResponse = await _httpClient.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead);
            if ((int)headResponse.StatusCode < 400)
            {
                return new LinkCheckResult { IsOnline = true, Details = $"HEAD {(int)headResponse.StatusCode}" };
            }

            if (headResponse.StatusCode == HttpStatusCode.MethodNotAllowed ||
                headResponse.StatusCode == HttpStatusCode.NotImplemented)
            {
                using var getRequest = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                using var getResponse = await _httpClient.SendAsync(getRequest, HttpCompletionOption.ResponseHeadersRead);
                if ((int)getResponse.StatusCode < 400)
                {
                    return new LinkCheckResult { IsOnline = true, Details = $"GET {(int)getResponse.StatusCode}" };
                }

                return new LinkCheckResult { IsOnline = false, Details = $"GET {(int)getResponse.StatusCode}" };
            }

            return new LinkCheckResult { IsOnline = false, Details = $"HEAD {(int)headResponse.StatusCode}" };
        }
        catch (Exception ex)
        {
            return new LinkCheckResult { IsOnline = false, Details = ex.Message };
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
