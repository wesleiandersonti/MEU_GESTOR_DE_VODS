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


// Classification regression: metadata mirrors the public-domain list structure,
// but all URLs are synthetic and no media requests are made.
M3UEntry ParseOne(string metadata, string url) =>
    M3UParser.Parse("#EXTM3U\n#EXTINF:" + metadata + ",Fixture\n" + url).Single();
M3UMediaKind Kind(M3UEntry entry) => M3UMediaClassifier.Classify(entry);
var genres = new[] { "Horror", "Adventure", "Mystery", "Animation", "Horror", "Horror",
    "Sci-Fi", "Horror", "Adventure", "Horror", "Horror", "Horror", "Horror", "Comedy",
    "Comedy", "Comedy", "Comedy", "Comedy", "Adventure", "Noir", "Drama", "Comedy",
    "Horror", "Comedy", "Adventure", "Comedy", "Comedy", "Adventure", "Drama" };
var durations = new[] { 5753, 5320, 4343, 966, 4483, 4979, 5128, 3919, 3753, 4041, 4268, 3582, 4751, 1483, 1221, 1169, 1166, 1147, 4085, 5014, 7371, 1390, 6388, 1210, 4337, 1008, 358, 4241, 4381 };
var sampleCatalog = "#EXTM3U\n" + string.Join("\n", genres.Select((g,i) =>
    $"#EXTINF:{durations[i]} group-title=\"{g}\",Fixture film {i}\nhttps://archive.org/download/mgv-fixture-{i}/movie.mp4"));
var importedFilms = M3UParser.Parse(sampleCatalog);
Check(importedFilms.Count == 29 && importedFilms.All(e => Kind(e) == M3UMediaKind.Vod),
    "29 finite Archive film entries auto classified VOD");
Check(importedFilms[0].Category == "VOD" && importedFilms[0].SubCategory == "Horror",
    "generic VOD classification keeps original genre");
var firstFilm = importedFilms[0];
var storedFilm = new M3UEntry { Url = firstFilm.Url, Category = firstFilm.Category, SubCategory = firstFilm.SubCategory,
    GroupTitle = firstFilm.GroupTitle, Name = firstFilm.Name };
Check(Kind(storedFilm) == M3UMediaKind.Vod, "classification survives legacy SQLite category fields");
Check(PlanEntry(firstFilm).Total == 0, "automatic VOD does not approve untested links");
firstFilm.CheckStatus = ItemStatus.Ok;
firstFilm.LastCheckedAt = DateTime.UtcNow;
Check(PlanEntry(firstFilm).Vod == 1, "tested automatic VOD becomes eligible");
firstFilm.CheckStatus = ItemStatus.RateLimited;
Check(PlanEntry(firstFilm).Total == 0, "automatic VOD does not approve limited link");
Check(Kind(ParseOne("630 tvg-type=\"movie\" group-title=\"Horror\"", "https://example.invalid/film.m3u8")) == M3UMediaKind.Vod,
    "explicit movie type classifies a VOD HLS stream");
// A genre is not the media type: Movies can contain linear TV channels.
var movieChannel = ParseOne("-1 group-title=\"Movies\"", "https://example.invalid/stream.m3u8");
Check(Kind(movieChannel) == M3UMediaKind.Unknown, "Movies genre alone cannot classify a channel as VOD");
Check(Kind(ParseOne("-1 group-title=\"Series\"", "https://example.invalid/stream.m3u8")) == M3UMediaKind.Unknown,
    "Series genre alone cannot classify a channel as VOD");
Check(Kind(ParseOne("650 group-title=\"Movies\"", "https://example.invalid/film.mp4")) == M3UMediaKind.Vod,
    "finite direct movie file with Movie genre remains VOD");
var parseLocalMode = typeof(M3UParser).GetMethod("Parse", new[] { typeof(string), typeof(bool) });
Check(parseLocalMode != null, "explicit LIVE list import mode available");
List<M3UEntry> ConfirmedLiveList(string playlist) =>
    (List<M3UEntry>)parseLocalMode!.Invoke(null, new object[] { playlist, true })!;
var broadcastGenres = new[] { "Entertainment", "Movies", "General", "Comedy", "Animation", "News",
    "Cooking", "Education", "Undefined", "Kids", "Sports", "Movies", "Series" };
var localChannels = "#EXTM3U\n" + string.Join("\n", Enumerable.Range(0,36).Select(i =>
    $"#EXTINF:-1 group-title=\"{broadcastGenres[i % broadcastGenres.Length]}\",Fixture channel {i}\nhttps://example.invalid/ch{i}/stream.m3u8"));
var confirmed = ConfirmedLiveList(localChannels);
Check(confirmed.Count == 36 && confirmed.All(e => Kind(e) == M3UMediaKind.Live && e.Category == "Canais"),
    "36 local entries become LIVE when the owner explicitly declares an all-channel list");
Check(confirmed[1].SubCategory == "Movies" && confirmed[1].Url == "https://example.invalid/ch1/stream.m3u8",
    "LIVE import retains original genre and original link");
Check(Kind(new M3UEntry { Category = confirmed[1].Category, SubCategory = confirmed[1].SubCategory,
    Url = confirmed[1].Url }) == M3UMediaKind.Live, "confirmed LIVE survives legacy persisted fields");
Check(PlanEntry(confirmed[1]).Total == 0, "confirmed LIVE does not bypass checker");
var conflictingMode = ConfirmedLiveList("#EXTM3U\n#EXTINF:-1 tvg-type=\"movie\" group-title=\"Movies\",Conflict\nhttps://example.invalid/movie/u/p/1.mp4").Single();
Check(Kind(conflictingMode) == M3UMediaKind.Unknown, "all-LIVE mode preserves explicit VOD conflicts for manual review");
var filmInLiveList = ConfirmedLiveList("#EXTM3U\n#EXTINF:630 group-title=\"Horror\",Fixture film\nhttps://archive.org/download/test/film.mp4").Single();
Check(Kind(filmInLiveList) == M3UMediaKind.Unknown, "all-LIVE mode does not misclassify a finite direct VOD");
var episode = ParseOne("1200 tvg-type=\"series\" group-title=\"Series: Fixture\"", "https://example.invalid/episode.m3u8");
Check(Kind(episode) == M3UMediaKind.Vod && episode.Category == "VOD" && episode.SubCategory.StartsWith("Séries"), "explicit series becomes VOD with series grouping");
Check(Kind(ParseOne("-1 group-title=\"Movies: Noir\"", "https://example.invalid/film.m3u8")) == M3UMediaKind.Unknown,
    "Movies colon genre alone is not evidence of VOD");
Check(Kind(ParseOne("120.5 group-title=\"Comedy\"", "https://example.invalid/clip.webm?token=fixture")) == M3UMediaKind.Vod,
    "finite duration, recognized genre and direct video classify VOD");
Check(Kind(ParseOne("-1 group-title=\"Comedy\"", "https://example.invalid/clip.mp4")) == M3UMediaKind.Unknown,
    "genre and extension alone are insufficient");
Check(Kind(ParseOne("120 group-title=\"Comedy\"", "https://example.invalid/stream.m3u8")) == M3UMediaKind.Unknown,
    "genre and duration alone do not classify ambiguous HLS");
Check(Kind(ParseOne("120 group-title=\"General\"", "https://example.invalid/stream.mp4")) == M3UMediaKind.Unknown,
    "generic finite MP4 without corroboration remains unknown");
Check(Kind(ParseOne("120 group-title=\"General\"", "https://archive.org.evil.invalid/download/item/file.mp4")) == M3UMediaKind.Unknown,
    "lookalike Archive host cannot confer evidence");
Check(Kind(ParseOne("abc group-title=\"Horror\"", "https://archive.org/download/item/file.mp4")) == M3UMediaKind.Unknown,
    "invalid duration is not evidence");
Check(Kind(ParseOne("120 group-title=\"Live\"", "https://example.invalid/loop.mp4")) == M3UMediaKind.Live,
    "explicit live overrides weak file evidence");
Check(Kind(ParseOne("120 tvg-type=\"movie\" group-title=\"Live\"", "https://example.invalid/loop.mp4")) == M3UMediaKind.Unknown,
    "conflicting explicit LIVE and VOD labels require confirmation");
Check(Kind(ParseOne("120 tvg-type=\"movie\"", "https://example.invalid/live/u/p/1.ts")) == M3UMediaKind.Unknown,
    "explicit movie conflicts with a live URL path");
Check(Kind(ParseOne("120 tvg-type=\"radio\" group-title=\"Comedy\"", "https://example.invalid/audio.mp4")) == M3UMediaKind.Unknown,
    "unhandled radio types cannot be inferred as VOD");
var sourceLive = M3UParser.ParseRemote("#EXTM3U\n#EXTINF:-1 group-title=\"Movies\",Fixture channel\nhttps://example.invalid/channel.m3u8",
    new Uri("https://iptv-org.github.io/iptv/categories/movies.m3u")).Single();
Check(Kind(sourceLive) == M3UMediaKind.Live, "trusted IPTV-org movie channels remain LIVE");
firstFilm.ManualMediaKind = M3UMediaKind.Unknown;
Check(Kind(firstFilm) == M3UMediaKind.Unknown, "manual UNKNOWN remains authoritative");

var conflict = ParseOne("120 tvg-type=\"movie\" group-title=\"Canais\"", "https://example.invalid/live/u/p/1.ts");
Check(Kind(conflict) == M3UMediaKind.Unknown &&
      Kind(new M3UEntry { Url = conflict.Url, Category = conflict.Category, SubCategory = conflict.SubCategory }) == M3UMediaKind.Unknown,
    "explicit conflict stays unknown after SQLite-style reload");
Check(Kind(ParseOne("-1 not-tvg-type=\"movie\"", "https://example.invalid/playlist.m3u8")) == M3UMediaKind.Unknown,
    "lookalike attribute does not establish media type");
var fakeTitle = M3UParser.Parse("#EXTM3U\n#EXTINF:-1,Fixture tvg-type=\"movie\"\nhttps://example.invalid/playlist.m3u8").Single();
Check(Kind(fakeTitle) == M3UMediaKind.Unknown, "title text does not establish media type");
var quotedGroup = ParseOne("120 group-title=\"Horror, Comedy\" tvg-type=\"movie\"", "https://example.invalid/playlist.m3u8");
Check(Kind(quotedGroup) == M3UMediaKind.Vod && quotedGroup.SubCategory == "Horror, Comedy", "quoted comma preserves metadata and genre");
Check(Kind(ParseOne("0 group-title=\"Horror\"", "https://archive.org/download/item/file.mp4")) == M3UMediaKind.Unknown,
    "zero duration does not establish finite VOD");
Check(Kind(ParseOne("200 group-title=\"General\"", "https://archive.org/download/item/file.mp4")) == M3UMediaKind.Vod,
    "finite direct Archive video has corroborating source evidence");
var archivedReload = M3UParser.Parse("#EXTM3U\n#EXTINF:-1 group-title=\"VOD | Horror\",Fixture\n" + firstFilm.Url).Single();
Check(Kind(archivedReload) == M3UMediaKind.Vod && archivedReload.SubCategory == "Horror",
    "legacy M3U export/reimport preserves type and genre");
await RateLimitRegression.VerifyAsync();

// VLC launch contract: no real process or network access during automated tests.
var vlcType = typeof(M3UEntry).Assembly.GetType("MeuGestorVODs.VlcPlayback");
Check(vlcType != null, "VLC playback service is available");
var vlcBuilder = vlcType!.GetMethod("BuildStartInfo", new[] { typeof(string), typeof(IEnumerable<M3UEntry>) });
Check(vlcBuilder != null, "VLC launch plan builder is available");
const string fixtureVlc = @"C:\Program Files\VideoLAN\VLC\vlc.exe";
System.Diagnostics.ProcessStartInfo BuildVlc(IEnumerable<M3UEntry> entries, string exe = fixtureVlc)
{
    try { return (System.Diagnostics.ProcessStartInfo)vlcBuilder!.Invoke(null, new object[] { exe, entries })!; }
    catch (System.Reflection.TargetInvocationException e) when (e.InnerException is InvalidOperationException invalid) { throw invalid; }
}
bool RejectVlc(IEnumerable<M3UEntry> entries, string exe = fixtureVlc)
{
    try { _ = BuildVlc(entries, exe); return false; }
    catch (InvalidOperationException) { return true; }
}
var vlcPending = new M3UEntry { IsSelected = true, Url = "https://example.invalid/film%20one.mp4?token=Fixture%2F&x=1", CheckStatus = ItemStatus.Retest };
var vlcOnline = new M3UEntry { IsSelected = true, Url = "https://example.invalid/channel.m3u8", CheckStatus = ItemStatus.Ok };
var vlcUnmarked = new M3UEntry { IsSelected = false, Url = "https://example.invalid/unselected.mp4" };
var vlcPlan = BuildVlc(new[] { vlcPending, vlcUnmarked, vlcOnline, vlcPending });
Check(vlcPlan.FileName == fixtureVlc && !vlcPlan.UseShellExecute && vlcPlan.Arguments.Length == 0,
    "VLC uses absolute executable and individual process arguments, not a shell");
Check(vlcPlan.ArgumentList.SequenceEqual(new[] { "--no-one-instance", "--qt-recentplay-filter=.*", vlcPending.Url, vlcOnline.Url }),
    "VLC receives marked URLs in order, exactly once, including pending links");
Check(vlcPending.CheckStatus == ItemStatus.Retest && vlcOnline.CheckStatus == ItemStatus.Ok && vlcPending.LastCheckedAt == null,
    "VLC playback preparation does not change checker state");
Check(RejectVlc(new[] { vlcUnmarked }), "VLC refuses an empty marked selection");
foreach (var unsafeUrl in new[] { "--sout=file", ":sout=file", "vlc://quit", "file:///C:/Windows/system.ini",
    "https://example.invalid/x\n:sout=file", "https://example.invalid/x\r\n#EXTVLCOPT:sout=file", "https://example.invalid/x\0y",
    "https://example.invalid/\" --sout=file" })
{
    Check(RejectVlc(new[] { vlcOnline, new M3UEntry { IsSelected = true, Url = unsafeUrl } }),
        "VLC rejects selected non-media options, local files and injected URL syntax");
}
Check(RejectVlc(new[] { vlcOnline }, "vlc.exe"), "VLC rejects relative executable lookup");
Check(RejectVlc(new[] { vlcOnline }, @"C:\Windows\notepad.exe"), "VLC refuses other executable names");
var veryLong = new M3UEntry { IsSelected = true, Url = "https://example.invalid/" + new string('a', 30000) };
Check(RejectVlc(new[] { veryLong }), "VLC safely rejects an oversized command without partial playback");
var vlc29 = Enumerable.Range(1,29).Select(i => new M3UEntry {
    IsSelected = true, Url = "https://example.invalid/film" + i + ".mp4"
}).ToArray();
Check(BuildVlc(vlc29).ArgumentList.Count == 31, "VLC receives all 29 marked films in one playlist launch");
