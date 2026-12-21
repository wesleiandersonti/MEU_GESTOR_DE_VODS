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
    Error,
    RateLimited,
    Restricted,
    Retest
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
    public double? DurationSeconds { get; set; }
    public string DeclaredMediaType { get; set; } = string.Empty;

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
        ItemStatus.RateLimited => "LIMITADO",
        ItemStatus.Restricted => "RESTRITO",
        ItemStatus.Retest => "RETESTAR",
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
    public static List<M3UEntry> Parse(string content) => Parse(content, false);

    // The caller explicitly confirms that the local catalog consists of linear channels.
    public static List<M3UEntry> Parse(string content, bool confirmedLiveList)
    {
        var entries = ParseCore(content);
        foreach (var entry in entries) M3UMediaClassifier.NormalizeImportedCategory(entry, confirmedLiveList);
        return entries;
    }

    private static List<M3UEntry> ParseCore(string content)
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
                DurationSeconds = pending == null ? null : ExtractDuration(pending),
                DeclaredMediaType = pending == null ? string.Empty : ExtractAttribute(pending, "tvg-type") ?? string.Empty,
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

        var entries = ParseCore(content);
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
        foreach (var entry in entries) M3UMediaClassifier.NormalizeImportedCategory(entry);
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

    private static int MetadataEnd(string line)
    {
        bool quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ',' && !quoted) return i;
        }
        return line.Length;
    }

    private static string? ExtractAttribute(string line, string attribute)
    {
        var header = line[..MetadataEnd(line)];
        foreach (Match match in Regex.Matches(header, @"(?:^|\s)([\w-]+)\s*=\s*""([^""]*)"""))
            if (string.Equals(match.Groups[1].Value, attribute, StringComparison.OrdinalIgnoreCase))
                return match.Groups[2].Value;
        return null;
    }

    private static double? ExtractDuration(string line)
    {
        var match = Regex.Match(line, @"^#EXTINF:\s*([-+]?\d+(?:\.\d+)?)(?=\s|,|$)", RegexOptions.IgnoreCase);
        return match.Success && double.TryParse(match.Groups[1].Value,
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out var duration) && double.IsFinite(duration) ? duration : null;
    }

    private static string? ExtractName(string line)
    {
        var comma = MetadataEnd(line);
        return comma + 1 < line.Length ? line[(comma + 1)..].Trim() : null;
    }
}

public enum M3UMediaKind { Unknown, Live, Vod }

public static class M3UMediaClassifier
{
    private const string Unclassified = "Não classificado";
    private static readonly HashSet<string> LiveLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Canais", "Canal", "24 Horas", "Ao Vivo", "Live", "Live TV", "Live-TV", "TV ao vivo",
        "Channel", "Channels", "Linear"
    };
    private static readonly HashSet<string> VodLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "VOD", "Filmes", "Filme", "Film", "Films", "Movies", "Movie", "Series", "Séries",
        "Série", "Serie", "Episode", "Episódio", "Novelas", "TV Shows", "On Demand", "On-Demand"
    };
    // A Movies/Series/Filmes group can be a programming genre on a linear channel.
    private static readonly HashSet<string> ExplicitVodGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "VOD", "On Demand", "On-Demand"
    };
    private static readonly HashSet<string> SeriesLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Series", "Séries", "Série", "Serie", "Episode", "Episódio", "Novelas", "TV Shows"
    };
    private static readonly HashSet<string> FilmGenres = new(StringComparer.OrdinalIgnoreCase)
    {
        "Horror", "Terror", "Adventure", "Aventura", "Mystery", "Mistério", "Animation", "Animação",
        "Sci-Fi", "Science Fiction", "Ficção Científica", "Comedy", "Comédia", "Noir", "Drama",
        "Action", "Ação", "Romance", "Documentary", "Documentário", "Western", "Faroeste", "Thriller",
        "Suspense", "Fantasy", "Fantasia"
    };
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".ogv", ".mkv", ".mov", ".m4v", ".avi", ".mpg", ".mpeg"
    };

    private static string Label(string value) => value.Split(':', 2)[0].Trim();

    private static string[] Labels(M3UEntry entry) =>
        (entry.Category + "|" + entry.SubCategory).Split('|', '>');

    public static M3UMediaKind Classify(M3UEntry entry)
    {
        // Unknown can also be an explicit choice; null alone means automatic.
        if (entry.ManualMediaKind.HasValue) return entry.ManualMediaKind.Value;
        if (string.Equals(entry.Category, Unclassified, StringComparison.OrdinalIgnoreCase))
            return M3UMediaKind.Unknown;

        string declared = entry.DeclaredMediaType.Trim();
        bool live = LiveLabels.Contains(declared), vod = VodLabels.Contains(declared);
        bool unsupportedType = declared.Length > 0 && !live && !vod;
        string[] labels = Labels(entry);
        foreach (var part in labels)
        {
            var label = Label(part);
            live |= LiveLabels.Contains(label);
            vod |= ExplicitVodGroups.Contains(label);
        }
        Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri);
        if (uri != null)
        {
            var segment = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            live |= segment is not null && LiveLabels.Contains(segment);
            vod |= segment is not null && VodLabels.Contains(segment);
        }

        if (live && vod) return M3UMediaKind.Unknown;
        if (unsupportedType) return M3UMediaKind.Unknown;
        if (live) return M3UMediaKind.Live;
        if (vod) return M3UMediaKind.Vod;

        // A finite duration alone is not enough, nor is a generic file extension.
        if (entry.DurationSeconds is double duration && double.IsFinite(duration) && duration > 0 &&
            uri != null && uri.Scheme is ("http" or "https") &&
            VideoExtensions.Contains(Path.GetExtension(uri.AbsolutePath)))
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            bool archiveDownload = uri.Scheme == "https" &&
                string.Equals(uri.Host, "archive.org", StringComparison.OrdinalIgnoreCase) &&
                parts.Length >= 3 && string.Equals(parts[0], "download", StringComparison.OrdinalIgnoreCase);
            if (archiveDownload || labels.Any(part => FilmGenres.Contains(Label(part)) || VodLabels.Contains(Label(part))))
                return M3UMediaKind.Vod;
        }
        return M3UMediaKind.Unknown;
    }

    // Store the import decision in the existing category fields, so SQLite and
    // legacy M3U exports need no migration. The original URL is never modified.
    private static bool HasExplicitVodSignal(M3UEntry entry)
    {
        if (VodLabels.Contains(entry.DeclaredMediaType.Trim()) ||
            Labels(entry).Any(part => ExplicitVodGroups.Contains(Label(part))))
            return true;
        return Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) &&
            uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is string segment &&
            VodLabels.Contains(segment);
    }

    public static void NormalizeImportedCategory(M3UEntry entry, bool confirmedLiveList = false)
    {
        var kind = Classify(entry);
        if (confirmedLiveList)
        {
            if (kind == M3UMediaKind.Vod || HasExplicitVodSignal(entry) ||
                (kind == M3UMediaKind.Unknown && !string.IsNullOrWhiteSpace(entry.DeclaredMediaType)) ||
                string.Equals(entry.Category, Unclassified, StringComparison.OrdinalIgnoreCase))
            {
                // The declared scope conflicts with available evidence: do not silently override it.
                PrefixCategory(entry, Unclassified);
            }
            else
            {
                PrefixCategory(entry, "Canais");
            }
            return;
        }

        if (kind == M3UMediaKind.Unknown)
        {
            // A later load without tvg-type must not turn a conflict into approval.
            if (!string.IsNullOrWhiteSpace(entry.DeclaredMediaType))
                PrefixCategory(entry, Unclassified);
            return;
        }

        if (kind == M3UMediaKind.Live)
        {
            if (!LiveLabels.Contains(entry.Category)) PrefixCategory(entry, "Canais");
            return;
        }

        // Store a canonical VOD label separately from programming genre, including series.
        if (SeriesLabels.Contains(entry.DeclaredMediaType.Trim()) ||
            SeriesLabels.Contains(Label(entry.Category)))
        {
            var original = entry.Category;
            if (SeriesLabels.Contains(Label(original)))
            {
                var separator = original.IndexOf(':');
                original = separator >= 0 ? original[(separator + 1)..].Trim() : "";
            }
            else if (string.Equals(original, "Sem Categoria", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(original, "VOD", StringComparison.OrdinalIgnoreCase))
            {
                original = "";
            }
            var sub = entry.SubCategory;
            if (string.Equals(sub, "Geral", StringComparison.OrdinalIgnoreCase)) sub = "";
            var parts = new[] { original, sub }.Where(v => !string.IsNullOrWhiteSpace(v));
            entry.Category = "VOD";
            entry.SubCategory = "Séries" + (parts.Any() ? " | " + string.Join(" | ", parts) : "");
            entry.GroupTitle = entry.Category + " | " + entry.SubCategory;
        }
        else
        {
            PrefixCategory(entry, "VOD");
        }
    }

    private static void PrefixCategory(M3UEntry entry, string category)
    {
        if (string.Equals(entry.Category, category, StringComparison.OrdinalIgnoreCase)) return;
        string original = entry.Category;
        string sub = entry.SubCategory;
        if (string.Equals(Label(original), category, StringComparison.OrdinalIgnoreCase))
        {
            int separator = original.IndexOf(':');
            original = separator >= 0 ? original[(separator + 1)..].Trim() : "";
        }
        if (string.Equals(original, "Sem Categoria", StringComparison.OrdinalIgnoreCase)) original = "";
        if (string.Equals(sub, "Geral", StringComparison.OrdinalIgnoreCase)) sub = "";
        string combined = string.Join(" | ", new[] { original, sub }.Where(v => !string.IsNullOrWhiteSpace(v)));
        entry.Category = category;
        entry.SubCategory = combined.Length == 0 ? "Geral" : combined;
        entry.GroupTitle = entry.Category + " | " + entry.SubCategory;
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

    public List<M3UEntry> ParseFromString(string content, bool confirmedLiveList = false)
    {
        return M3UParser.Parse(content, confirmedLiveList);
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
    public ItemStatus Status { get; set; } = ItemStatus.Retest;
    public bool IsOnline => Status == ItemStatus.Ok;
    public bool IsConfirmedOffline => Status == ItemStatus.Error;
    public string Details { get; set; } = string.Empty;
}

public class LinkHealthService : IDisposable
{
    private readonly StreamCheckService _checker;
    private readonly bool _ownsChecker;

    public LinkHealthService() : this(new StreamCheckService(), true) { }
    public LinkHealthService(StreamCheckService checker) : this(checker, false) { }
    private LinkHealthService(StreamCheckService checker, bool ownsChecker)
    {
        _checker = checker;
        _ownsChecker = ownsChecker;
    }

    public async Task<LinkCheckResult> CheckAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return new LinkCheckResult { Details = "URL vazia" };
        if (url.StartsWith("[LOCAL]", StringComparison.OrdinalIgnoreCase))
            return new LinkCheckResult { Status = ItemStatus.Ok, Details = "Arquivo local" };
        LinkCheckResult? check = null;
        await _checker.AnalyzeAsync(new[] { new M3UEntry { Url = url } },
            new StreamCheckOptions { MaxParallelism = 1, TimeoutSeconds = 12, RetryCount = 0 },
            result => {
                check = new LinkCheckResult { Status = result.Status, Details = result.Details };
                return Task.CompletedTask;
            }, CancellationToken.None);
        return check ?? new LinkCheckResult { Details = "Sem resultado" };
    }

    public void Dispose()
    {
        if (_ownsChecker) _checker.Dispose();
    }
}
