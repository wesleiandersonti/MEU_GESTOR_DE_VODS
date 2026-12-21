using MeuGestorVODs;
using System.Text.Json;

static void Check(bool ok,string name) {
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS: "+name);
}
var fixture = new CatalogSyncItem("https://example.invalid/source/1?token=Fixture%2F%3D&x=1",
    "Test","Lab","LIVE","ONLINE");
var all = Enumerable.Range(0,11592).Select(i => fixture with {
    url="https://example.invalid/source/"+i+"?token=Fixture%2F%3D&x=1",
    kind=i%2==0?"LIVE":"VOD"
}).ToList();
all.Add(all[0]);
all.Add(fixture with {reported_status="OFFLINE"});
all.Add(fixture with {reported_status="NOT_CHECKED"});
all.Add(fixture with {kind="UNKNOWN"});
all.Add(fixture with {url="file:///tmp/test"});
var p=CatalogSyncProtocol.PrepareMany(all);
Check(p.Total==11592&&p.Batches.Count==58&&p.Batches.Last().Count==192,"11,592 synthetic items split into 58 batches");
Check(p.Duplicates==1&&p.Excluded==3&&p.Invalid==1&&p.Marked==11597,"exact filtering and cross-batch dedup");
Check(p.Batches.All(x=>x.Count<=200&&x.Body.Length<=1048576)&&p.Batches.Select(x=>x.Id).Distinct().Count()==58,
      "batch count, byte size and distinct IDs");
using(var j=JsonDocument.Parse(p.Batches[0].Body)) {
    Check(j.RootElement.GetProperty("items")[0].GetProperty("url").GetString()==all[0].url,"exact URL retained");
}
var large=Enumerable.Range(0,200).Select(i=>fixture with {url="https://example.invalid/"+i+"?"+new string('&',7000)});
var lp=CatalogSyncProtocol.PrepareMany(large);
Check(lp.Total==200&&lp.Batches.Count>1&&lp.Batches.All(x=>x.Body.Length<=1048576),"encoded byte limit splits large items");
var r=new CatalogSyncRun(p);
var current=r.Current;
bool invalid=false;
try { r.Acknowledge(current, 0,0,false); } catch(InvalidOperationException) { invalid=true; }
Check(invalid&&r.NextIndex==0&&ReferenceEquals(r.Current,current),"invalid receipt never advances the plan");
r.Acknowledge(current,100,100,false);
Check(r.Confirmed==200&&r.NextIndex==1&&r.Current.Id!=current.Id,"advance only after valid receipt");
var pending=r.Current;
Check(ReferenceEquals(r.Current,pending)&&r.Current.Id==pending.Id,"pending batch reused unchanged");
r.Acknowledge(pending,0,pending.Count,true);
Check(r.Replayed==1&&r.Confirmed==400,"idempotent receipt accounted exactly once");
var empty=CatalogSyncProtocol.PrepareMany(new[]{fixture with {reported_status="BLOCKED"}});
Check(empty.Total==0&&empty.Batches.Count==0,"no batch for rejected entries");

var list = M3UParser.ParseRemote("#EXTM3U\n#EXTINF:-1 group-title=\"Teste\",Canal\n#EXTVLCOPT:http-user-agent=Fixture\nhttps://example.invalid/live/u/p/1.ts\n#EXTINF:-1,Filme\nhttps://example.invalid/movie/u/p/2.mp4\n#EXTINF:-1,Incerto\nhttps://example.invalid/playlist.m3u8", new Uri("https://example.invalid/index.m3u"));
Check(list.Count == 3, "M3U with intervening directives");
Check(M3UMediaClassifier.Classify(list[0]) == M3UMediaKind.Live &&
      M3UMediaClassifier.Classify(list[1]) == M3UMediaKind.Vod &&
      M3UMediaClassifier.Classify(list[2]) == M3UMediaKind.Unknown, "conservative classification");
Check(M3UParser.Parse("<html>\nhttps://example.invalid/index.m3u\n</html>").Count == 0, "HTML never becomes a playlist");
var hls = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhttps://example.invalid/seg1.ts\n#EXTINF:6,\nhttps://example.invalid/seg2.ts";
var original = "https://example.invalid/channel.m3u8?key=Fixture%2F";
var manifest = M3UParser.ParseRemote(hls, new Uri("https://example.invalid/redirected.m3u8"), original);
Check(manifest.Count == 1 && manifest[0].Url == original &&
      M3UMediaClassifier.Classify(manifest[0]) == M3UMediaKind.Unknown &&
      M3UParser.Parse(hls).Count == 0, "HLS segments not imported, exact original URL retained");
Check(!OfflineRemovalPolicy.ShouldRemove(null, true) &&
       OfflineRemovalPolicy.ShouldRemove(DateTime.UtcNow, true) &&
       !OfflineRemovalPolicy.ShouldRemove(DateTime.UtcNow, false), "only checked offline removed");
var connection = new CatalogConnection("https://example.invalid:8443", new string('a', 64));
Check(connection.BatchesUrl.AbsoluteUri == "https://example.invalid:8443/centralhub/api/gestor-vods/v1/catalog/batches", "configurable HTTPS origin");
foreach (var address in new[] { "http://example.invalid", "https://user:pass@example.invalid", "https://example.invalid/?secret=x", "https://example.invalid/#fragment", "https://example.invalid/bad" })
{
    bool rejected = false;
    try { _ = new CatalogConnection(address, new string('a', 64)); }
    catch (CatalogSyncException) { rejected = true; }
    Check(rejected, "unsafe base rejected");
}

// Exercise the exact UI-to-CentralHub mapping, rather than a manually constructed wire fixture.
var directHls = manifest.Single();
var changed = new List<string?>();
directHls.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
directHls.CheckStatus = ItemStatus.Ok;
directHls.LastCheckedAt = DateTime.UtcNow;
CatalogSyncPlan PlanEntry(M3UEntry entry) => CatalogSyncProtocol.PrepareMany(new[] { CatalogSyncItem.FromEntry(entry) });
Check(PlanEntry(directHls).Total == 0, "ONLINE unknown HLS is excluded before manual classification");
directHls.ManualMediaKind = M3UMediaKind.Live;
var classifiedLive = PlanEntry(directHls);
Check(classifiedLive.Total == 1 && classifiedLive.Live == 1 && directHls.MediaKindText == "LIVE (manual)",
      "manual LIVE HLS becomes eligible");
using (var json = JsonDocument.Parse(classifiedLive.Batches.Single().Body))
{
    var item = json.RootElement.GetProperty("items")[0];
    Check(item.GetProperty("url").GetString() == original && item.GetProperty("kind").GetString() == "LIVE" &&
          item.GetProperty("reported_status").GetString() == "ONLINE", "LIVE payload keeps original URL and checker result");
}
Check(changed.Contains(nameof(M3UEntry.MediaKindText)), "classification updates WPF binding");
directHls.ManualMediaKind = M3UMediaKind.Vod;
Check(PlanEntry(directHls).Vod == 1 && directHls.MediaKindText == "VOD (manual)", "manual VOD classification");
directHls.CheckStatus = ItemStatus.Error;
Check(PlanEntry(directHls).Total == 0, "manual classification cannot approve OFFLINE");
directHls.CheckStatus = ItemStatus.Ok;
directHls.LastCheckedAt = null;
Check(PlanEntry(directHls).Total == 0, "manual classification cannot approve untested item");
directHls.LastCheckedAt = DateTime.UtcNow;
directHls.CheckStatus = ItemStatus.Checking;
Check(PlanEntry(directHls).Total == 0, "manual classification cannot approve checking item");
directHls.CheckStatus = ItemStatus.Ok;
directHls.ManualMediaKind = M3UMediaKind.Unknown;
Check(PlanEntry(directHls).Total == 0, "explicit UNKNOWN excludes ONLINE item");
list[0].ManualMediaKind = M3UMediaKind.Unknown;
Check(M3UMediaClassifier.Classify(list[0]) == M3UMediaKind.Unknown, "manual UNKNOWN overrides known automatic LIVE");
list[0].ManualMediaKind = null;
Check(M3UMediaClassifier.Classify(list[0]) == M3UMediaKind.Live, "restore automatic known LIVE");
directHls.ManualMediaKind = null;
Check(M3UMediaClassifier.Classify(directHls) == M3UMediaKind.Unknown, "restore automatic unknown HLS");
Check(directHls.Url == original && directHls.CheckStatus == ItemStatus.Ok,
      "classification does not change source URL or checker status");

await RateLimitRegression.VerifyAsync();
