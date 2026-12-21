using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace MeuGestorVODs;

internal sealed record CatalogSyncItem(string url, string name, string category, string kind, string reported_status)
{
    // This is the single entry-to-wire mapping used by both the UI and synthetic tests.
    internal static CatalogSyncItem FromEntry(M3UEntry entry) => new(
        entry.Url, entry.Name, entry.GroupTitle ?? "",
        M3UMediaClassifier.Classify(entry) switch
        {
            M3UMediaKind.Live => "LIVE",
            M3UMediaKind.Vod => "VOD",
            _ => "UNKNOWN"
        },
        entry.LastCheckedAt == null ? "NOT_CHECKED" : entry.CheckStatus switch
        {
            ItemStatus.Ok => "ONLINE",
            ItemStatus.Error => "OFFLINE",
            _ => "NOT_CHECKED"
        });
}

internal sealed record CatalogSyncBatch(
    string Id, byte[] Body, int Count, int Live, int Vod, int Unknown, int Duplicates);

internal sealed record CatalogSyncPlan(
    IReadOnlyList<CatalogSyncBatch> Batches, int Marked, int Excluded, int Invalid,
    int Duplicates, int Total, int Live, int Vod);

internal sealed class CatalogSyncRun
{
    public CatalogSyncRun(CatalogSyncPlan plan) { Plan = plan; }
    public CatalogSyncPlan Plan { get; }
    public int NextIndex { get; private set; }
    public int Inserted { get; private set; }
    public int Updated { get; private set; }
    public int Replayed { get; private set; }
    public int Confirmed => Inserted + Updated;
    public bool Complete => NextIndex == Plan.Batches.Count;
    public CatalogSyncBatch Current => Plan.Batches[NextIndex];

    public void Acknowledge(CatalogSyncBatch batch, int inserted, int updated, bool replayed)
    {
        // Never advance an uncertain or mismatched batch.
        if (Complete || !ReferenceEquals(Current, batch) ||
            inserted < 0 || updated < 0 || (long)inserted + updated != batch.Count)
            throw new InvalidOperationException("Confirmação de lote incompatível.");
        Inserted += inserted;
        Updated += updated;
        if (replayed) Replayed++;
        NextIndex++;
    }
}

internal static class CatalogSyncProtocol
{
    public const int MaxBatchItems = 200;
    public const int MaxBodyBytes = 1048576;
    private const int MaxPlanItems = 50000;
    private const long MaxPlanBytes = 128L * 1024 * 1024;

    private static bool MetadataOk(string value, bool optional) =>
        value != null && Encoding.UTF8.GetByteCount(value) <= 512 &&
        (optional || !string.IsNullOrWhiteSpace(value)) &&
        !value.Contains("://", StringComparison.Ordinal) &&
        !value.Any(c => c < 32 || c == 127);

    public static bool IsApproved(CatalogSyncItem item) =>
        item.reported_status == "ONLINE" && item.kind is ("LIVE" or "VOD");

    private static bool IsValid(CatalogSyncItem x) =>
        IsApproved(x) && !string.IsNullOrEmpty(x.url) &&
        Encoding.UTF8.GetByteCount(x.url) <= 8192 &&
        !x.url.Any(c => c <= 32 || c == 127) &&
        Uri.TryCreate(x.url, UriKind.Absolute, out var uri) &&
        !string.IsNullOrEmpty(uri.Host) &&
        uri.Scheme is ("http" or "https" or "rtmp" or "rtsp" or "udp") &&
        MetadataOk(x.name, false) && MetadataOk(x.category, true);

    public static CatalogSyncPlan PrepareMany(IEnumerable<CatalogSyncItem> selected)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = new List<CatalogSyncItem>(MaxBatchItems);
        var batches = new List<CatalogSyncBatch>();
        // Reserve enough for the JSON object, batch identifier, braces and separators.
        int estimated = 256;
        long totalBytes = 0;
        int marked = 0, excluded = 0, invalid = 0, duplicates = 0, total = 0, live = 0, vod = 0;

        void Flush()
        {
            if (current.Count == 0) return;
            string id = Guid.NewGuid().ToString("N");
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { batch_id = id, items = current });
            if (body.Length > MaxBodyBytes || current.Count > MaxBatchItems)
                throw new InvalidOperationException("Lote excedeu os limites de segurança.");
            totalBytes += body.Length;
            if (totalBytes > MaxPlanBytes)
                throw new InvalidOperationException("Seleção muito grande em bytes; divida em seleções menores.");
            int lc = current.Count(x => x.kind == "LIVE");
            int vc = current.Count - lc;
            batches.Add(new CatalogSyncBatch(id, body, current.Count, lc, vc, 0, 0));
            current.Clear();
            estimated = 256;
        }

        foreach (var x in selected)
        {
            marked++;
            if (marked > 100000)
                throw new InvalidOperationException("Seleção excessiva; divida em etapas.");
            if (!IsApproved(x)) { excluded++; continue; }
            if (!IsValid(x)) { invalid++; continue; }
            if (!seen.Add(x.url)) { duplicates++; continue; }

            // Preserve precisely the original string, never Uri.AbsoluteUri.
            int bytes = JsonSerializer.SerializeToUtf8Bytes(x).Length + 1;
            if (bytes + 256 > MaxBodyBytes) { invalid++; continue; }
            if (current.Count == MaxBatchItems || estimated + bytes > MaxBodyBytes) Flush();
            current.Add(x);
            estimated += bytes;
            total++;
            if (x.kind == "LIVE") live++; else vod++;
            if (total > MaxPlanItems)
                throw new InvalidOperationException("Máximo de 50 mil links distintos por sincronização.");
        }
        Flush();
        return new CatalogSyncPlan(batches.AsReadOnly(), marked, excluded, invalid,
            duplicates, total, live, vod);
    }
}