// OpenGPR test harness. Uso: dotnet run --project tests/OpenGPR.Tests [-- nomeTest ...]
// I test self_* non richiedono file esterni. Gli altri usano fixture private (immagini_test/ e artefatti/), cercate in
// OPENGPR_FIXTURES oppure risalendo dalle cartelle correnti; senza fixture risultano SKIP.
// Il log viene letto con un parser proprio, indipendente da quello del Core. Le cartelle dei test falliti restano su disco.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenGPR.Core;

const int Block = 32768, Header = 0x738, Rec = 0x9428, MaxFrag = 1536;
const int VideoLen = 65_800_278, ProxyLen = 2_904_193;

string? root = FindRoot();
string P(params string[] parts) => Path.Combine([root!, .. parts]);

FileExp V(string md5, params int[] bad) => new("recover_0.360", "video", md5, bad);
FileExp Px(string name, string md5, params int[] bad) => new(name, "proxy", md5, bad);
int[] drops = [1104, 1472, 1473, 1474, 1840];

TestCase[] cases =
[
    new("1", "1_contiguo", "Auto", 21, [V("1462de1aac7636d455894f089fd1645c")]),
    new("2", "2_due_frammenti", "Auto", 22, [V("1fe018c46fcd08a0d96de6eb32a528cf", 1008)]),
    new("3", "3_interlacciato", "Auto", 23, [V("20d7079f6de95c9ca3fd09236f48a3b0", drops), Px("recover_1.mp4", "e1814dde22c90aa778d8637aa04f56c6", 32, 50, 64)]),
    new("4", "4_senza_moov", "Auto", 24, [Px("recover_0.mp4", "a7c10fffeae18b8a03ddbd9d353b49d8", 32, 64)]),
    new("5", "5_senza_proxy", "Auto", 25, [V("d180e1980049cf41ebd31468737358e1", drops)]),
    new("6", "6_fuori_ordine", "Auto", 26, [V("2b5841ae8687b042883cc9f078f0dd9c", 1008)]),
    new("7", "7_cluster_mancante", "Auto", 27, [V("0176310d1fef0bea2029bce111c3b93a", Enumerable.Range(672, 9).ToArray())]),
    new("3_2", "3_interlacciato", "256", 28, [V("70af2e2d00872ee034b9a855327bc199"), Px("recover_1.mp4", "3a000cf1d55a1dc012271d6d5f853aca")]),
    new("4_2", "4_senza_moov", "256", 29, [Px("recover_0.mp4", "c5ae7837fced6460d3d442b35011208e")]),
];

var originals = new Dictionary<string, byte[]>();
var results = new List<(string Name, bool Ok)>();
int skipped = 0;
string workRoot = Path.Combine(Path.GetTempPath(), "opengpr_test_" + Guid.NewGuid().ToString("N")[..8]);

Console.WriteLine($"Core {BuildInfo.Version}  fixture={root ?? "(assenti)"}  lavoro={workRoot}");

Check("self_log_roundtrip", SelfLogRoundTrip);
Check("self_ExportCsv", SelfCsv);
Check("self_immagine_di_rumore", SelfNoise);
Check("self_input_non_validi", SelfBadInput);
Fixture("unit_mappe_json", UnitMaps);
Fixture("unit_log_originali_parser_harness", UnitReferenceLogs);
Fixture("unit_LogStore_LoadFiles_originali", UnitLoadFiles);
Fixture("unit_LogStore_LoadJobs", UnitLoadJobs);
Fixture("unit_ExportCsv_vs_gpr64", UnitCsv);
foreach (var c in cases) Fixture(c.Name, t => Acceptance(c, t));

int failed = results.Count(r => !r.Ok);
Console.WriteLine($"\nRIEPILOGO: {results.Count - failed} PASS, {failed} FAIL su {results.Count}, {skipped} SKIP");
if (failed > 0) Console.WriteLine("FAIL: " + string.Join(", ", results.Where(r => !r.Ok).Select(r => r.Name)));
if (results.Count == 0) Console.WriteLine("Nessun test corrisponde al filtro.");
return failed == 0 && results.Count > 0 ? 0 : 1;

bool Selected(string name) => args.Length == 0 || args.Contains(name, StringComparer.OrdinalIgnoreCase);

void Fixture(string name, Action<Report> body)
{
    if (root != null) Check(name, body);
    else if (Selected(name)) { skipped++; Console.WriteLine($"SKIP {name} (fixture assenti)"); }
}

void Check(string name, Action<Report> body)
{
    if (!Selected(name)) return;
    var t = new Report(Path.Combine(workRoot, name));
    try { body(t); }
    catch (Exception e)
    {
        var x = e is AggregateException a ? a.InnerException! : e;
        t.Errors.Add($"eccezione {x.GetType().Name}: {x.Message}");
        if (x is not NotImplementedException) t.Errors.Add(x.StackTrace ?? "");
        t.Errors.AddRange(t.Trace.TakeLast(15).Select(l => "trace: " + l));
    }
    bool ok = t.Errors.Count == 0;
    results.Add((name, ok));
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    foreach (var e in t.Errors) Console.WriteLine("     " + e);
    foreach (var i in t.Info) Console.WriteLine("     info: " + i);
    if (!Directory.Exists(t.Dir)) return;
    if (ok) Directory.Delete(t.Dir, true);
    else Console.WriteLine("     cartella: " + t.Dir);
}

void Acceptance(TestCase c, Report t)
{
    string img = P("immagini_test", c.Image + ".img"), outDir = Path.Combine(t.Dir, "out");
    Directory.CreateDirectory(outDir);
    LogStore.DataDirectory = Path.Combine(t.Dir, "gpr_data");
    string imgMd5 = Md5(File.ReadAllBytes(img));

    var options = new JobOptions
    {
        SourcePath = img, SourceIsImageFile = true, OutputDirectory = outDir, Camera = CameraProfile.GoProMax,
        ClusterSize = c.ClusterSize, ClusterStart = "Auto", ReadStart = "All", StopOnBlank = true,
    };
    var progress = new SyncProgress(p => { if (p.TraceLine != null) lock (t.Trace) t.Trace.Add(p.TraceLine); });
    using var cts = new CancellationTokenSource();
    var task = RecoveryEngine.RunAsync(options, progress, cts.Token);
    if (!task.Wait(TimeSpan.FromMinutes(5))) { cts.Cancel(); t.Errors.Add("timeout: Run non termina entro 5 minuti"); return; }
    JobResult res = task.Result;

    t.Eq("JobResult.Completed", true, res.Completed);
    t.Eq("JobResult.Cancelled", false, res.Cancelled);
    t.Eq("immagine sorgente invariata (md5)", imgMd5, Md5(File.ReadAllBytes(img)));

    // file recuperati
    var all = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
    var recovered = all.Where(f => Path.GetFileName(f).StartsWith("recover_", StringComparison.OrdinalIgnoreCase)
                                   && !Path.GetFileName(f).StartsWith("recover_thumb", StringComparison.OrdinalIgnoreCase)).ToList();
    t.Eq("file recover_* in output", Join(c.Files.Select(f => f.Name)), Join(recovered.Select(Path.GetFileName)));
    foreach (var f in c.Files)
    {
        var path = recovered.FirstOrDefault(x => Path.GetFileName(x).Equals(f.Name, StringComparison.OrdinalIgnoreCase));
        if (path == null) continue; // gia' segnalato sopra
        byte[] got = File.ReadAllBytes(path), want = Original(f.Kind);
        t.Eq($"{f.Name} dimensione", want.Length, got.Length);
        var bad = BadBlocks(want, got);
        if (bad.SequenceEqual(f.Bad)) continue;
        t.Errors.Add($"{f.Name} blocchi 32K errati: atteso [{Ranges(f.Bad)}] ottenuto [{Ranges(bad)}]");
        foreach (int b in bad.Except(f.Bad).Take(5))
        {
            int o = b * Block, i = o;
            while (i < o + Block && i < want.Length && i < got.Length && want[i] == got[i]) i++;
            t.Errors.Add($"  blocco {b}: primo byte diverso offset {i}: atteso {Hex(want, i)} ottenuto {Hex(got, i)}");
        }
    }

    // copia 2gb_image
    int grid = c.ClusterSize == "256" ? 131072 : Block;
    var copies = all.Where(f => Path.GetFileName(f).StartsWith("2gb_image_") && f.EndsWith(".img")).ToList();
    t.Eq("numero 2gb_image_*.img", 1, copies.Count);
    if (copies.Count == 1)
    {
        byte[] copy = File.ReadAllBytes(copies[0]), src = File.ReadAllBytes(img);
        t.Eq("2gb_image dimensione", src.Length - grid, copy.Length);
        if (copy.Length <= src.Length && !copy.AsSpan().SequenceEqual(src.AsSpan(0, copy.Length))) t.Errors.Add("2gb_image non e' il prefisso dell'immagine");
    }
    var other = all.Except(recovered).Except(copies).Select(f => Path.GetRelativePath(outDir, f)).ToList();
    if (other.Count > 0) t.Info.Add($"altri {other.Count} file in output: {Join(other.Take(8))}");

    // log
    var logs = Directory.Exists(LogStore.LogDirectory) ? Directory.GetFiles(LogStore.LogDirectory, "*.log") : [];
    t.Eq("numero log in LogDirectory", 1, logs.Length);
    if (logs.Length != 1) return;
    t.Eq("JobResult.LogPath", Path.GetFullPath(logs[0]), res.LogPath == null ? "(null)" : Path.GetFullPath(res.LogPath));
    var mine = Parse(logs[0]);
    var reference = Parse(ReferenceLog(c.Job));
    t.Eq("log: record", Join(c.Files.Select(f => f.Name)), Join(mine.Records.Select(r => r.Name)));
    t.Eq("log: camera", reference.Camera, mine.Camera);
    t.Eq("log: cluster size (settori)", reference.ClusterSize, mine.ClusterSize);
    t.Eq("log: cluster start (settori)", reference.ClusterStart, mine.ClusterStart);
    t.Eq("log: formato", reference.Format, mine.Format);

    foreach (var f in c.Files)
    {
        var m = mine.Records.FirstOrDefault(r => r.Name == f.Name);
        var o = reference.Records.First(r => r.Name == f.Name);
        if (m == null) continue;
        t.Eq($"log {f.Name} md5", f.Md5, m.Md5);
        CompareRecord(t, $"log {f.Name}", o, m);
        t.Eq($"log {f.Name} status", 1, m.Status);
        t.Eq($"log {f.Name} verify", 1, m.Verify);
        if (!o.Map.SequenceEqual(m.Map))
        {
            int i = Enumerable.Range(0, Math.Min(o.Map.Count, m.Map.Count)).FirstOrDefault(k => o.Map[k] != m.Map[k], Math.Min(o.Map.Count, m.Map.Count));
            t.Info.Add($"{f.Name} mappa diversa dall'originale: voci {o.Map.Count}/{m.Map.Count}, prima differenza {i}: " +
                       $"atteso {(i < o.Map.Count ? o.Map[i] : null)} ottenuto {(i < m.Map.Count ? m.Map[i] : null)}");
        }
        var j = res.Files.FirstOrDefault(x => Path.GetFileName(x.Name) == f.Name);
        if (j == null) t.Errors.Add($"JobResult.Files: manca {f.Name}");
        else CompareRecord(t, $"JobResult {f.Name}", m, FromInfo(j));
    }
    var loaded = LogStore.LoadFiles(logs[0]);
    t.Eq("LoadFiles(log clone): record", mine.Records.Count, loaded.Count);
    foreach (var (m, l) in mine.Records.Zip(loaded)) CompareRecord(t, $"LoadFiles {m.Name}", m, FromInfo(l));
    var jobs = LogStore.LoadJobs();
    t.Eq("LoadJobs dopo il run", 1, jobs.Count);

    if (t.Errors.Count > 0)
        foreach (var r in mine.Records)
            t.Info.Add($"record clone: {r.Name} size={r.Size} frag={r.Fragments} start={r.Start} status={r.Status} verify={r.Verify} " +
                       $"{r.Width}x{r.Height} frames={r.Frames} md5={r.Md5} mappa={string.Join(" ", r.Map.Take(4))}");
}

void CompareRecord(Report t, string what, LogRec want, LogRec got)
{
    t.Eq(what + " name", want.Name, got.Name);
    t.Eq(what + " size", want.Size, got.Size);
    t.Eq(what + " fragments", want.Fragments, got.Fragments);
    t.Eq(what + " startSector", want.Start, got.Start);
    t.Eq(what + " status", want.Status, got.Status);
    t.Eq(what + " verify", want.Verify, got.Verify);
    t.Eq(what + " width", want.Width, got.Width);
    t.Eq(what + " height", want.Height, got.Height);
    t.Eq(what + " frames", want.Frames, got.Frames);
    t.Eq(what + " md5", want.Md5, got.Md5.ToLowerInvariant());
}

LogRec FromInfo(RecoveredFileInfo f) => new(Path.GetFileName(f.Name), f.Size, f.Fragments, f.StartSector, f.Status, f.Verify,
    f.Width, f.Height, f.Frames, f.Md5Hex.ToLowerInvariant(),
    f.Map.Select(m => new Frag(m.StartSector, m.LengthSectors, m.StartCluster, m.ClusterCount)).ToList());

// ---- test self-contained ----

static long Ft(int year, int month, int day, int hour, int min, int sec) =>
    new DateTime(year, month, day, hour, min, sec, DateTimeKind.Utc).ToFileTimeUtc();

static LogFile SampleLog() => new(Ft(2026, 1, 2, 3, 0, 0), Ft(2026, 1, 2, 4, 0, 0), "GoPro Max", @"C:\in\card.img", 2, 0x8000, 0x100,
[
    new("recover_0.360", 0x1234567, 2, 0x8000, 1, 1, 1920, 1080, 30, "000102030405060708090a0b0c0d0e0f",
        [new(0x8000, 0x40, 0, 1), new(0x9000, 0x80, 16, 2)]),
    new("recover_1.mp4", 100, 1, 0x20000, 0, 0, 0, 0, 0, new string('f', 32), [new(0x20000, 0x40, 512, 1)]),
]);

// Scrittore indipendente dal Core: header 0x738, poi un record 0x9428 per file.
static void WriteLog(string path, LogFile log)
{
    var d = new byte[Header + log.Records.Count * Rec];
    void I32(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(o), v);
    void I64(int o, long v) => BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(o), v);
    void Str(int o, string v) => Encoding.Latin1.GetBytes(v, d.AsSpan(o));
    I32(0, Header); I64(8, log.StartFt); I64(16, log.EndFt); Str(0x124, log.Camera); Str(0x164, log.Source);
    I32(0x284, log.Format); I32(0x2A0, log.ClusterStart); I32(0x2E8, log.ClusterSize);
    for (int n = 0; n < log.Records.Count; n++)
    {
        var f = log.Records[n];
        int r = Header + n * Rec;
        I32(r, Rec); I32(r + 8, n); Str(r + 0x0C, @"C:\out\" + f.Name);
        I64(r + 0x150, f.Size); I64(r + 0x160, f.Start); I32(r + 0x168, f.Status);
        Str(r + 0x188, Path.GetExtension(f.Name).TrimStart('.'));
        I32(r + 0x1AC, f.Fragments); I32(r + 0x1B4, f.Verify);
        if (n == 0) { I64(r + 0x1B8, Ft(2026, 1, 2, 3, 4, 5)); I64(r + 0x1C0, Ft(2026, 1, 2, 3, 5, 6)); }
        Convert.FromHexString(f.Md5).CopyTo(d, r + 0x1E0);
        I32(r + 0x9204, f.Width << 16); I32(r + 0x9208, f.Height << 16); I32(r + 0x920C, f.Frames);
        for (int i = 0; i < f.Map.Count; i++)
        {
            I64(r + 0x1F8 + 8 * i, f.Map[i].StartSector); I32(r + 0x31F8 + 4 * i, f.Map[i].LengthSectors);
            I64(r + 0x49F8 + 8 * i, f.Map[i].StartCluster); I32(r + 0x79F8 + 4 * i, f.Map[i].ClusterCount);
        }
    }
    File.WriteAllBytes(path, d);
}

void SelfLogRoundTrip(Report t)
{
    LogStore.DataDirectory = Path.Combine(t.Dir, "gpr_data");
    t.Eq("LoadJobs senza cartella log", 0, LogStore.LoadJobs().Count);
    Directory.CreateDirectory(LogStore.LogDirectory);
    var want = SampleLog();
    string path = Path.Combine(LogStore.LogDirectory, "20260102_job0000.log");
    WriteLog(path, want);
    File.WriteAllText(Path.Combine(LogStore.LogDirectory, "20260102_job0001.log"), "non un log");

    void Records(string what, IReadOnlyList<LogRec> got)
    {
        t.Eq(what + " record", want.Records.Count, got.Count);
        foreach (var (w, g) in want.Records.Zip(got))
        {
            CompareRecord(t, $"{what} {w.Name}", w, g);
            if (!w.Map.SequenceEqual(g.Map)) t.Errors.Add($"{what} {w.Name}: mappa diversa");
        }
    }
    Records("parser harness", Parse(path).Records);
    Records("LoadFiles", LogStore.LoadFiles(path).Select(FromInfo).ToList());

    var jobs = LogStore.LoadJobs();
    t.Eq("LoadJobs (il log danneggiato e' ignorato)", 1, jobs.Count);
    if (jobs.Count != 1) return;
    var j = jobs[0];
    Records("LoadJobs", j.Files.Select(FromInfo).ToList());
    t.Eq("Camera", want.Camera, j.Camera);
    t.Eq("InputPath", want.Source, j.InputPath);
    t.Eq("Format", want.Format, j.Format);
    t.Eq("ClusterStartSectors", want.ClusterStart, j.ClusterStartSectors);
    t.Eq("ClusterSizeSectors", want.ClusterSize, j.ClusterSizeSectors);
    t.Eq("StartTime", new DateTime(2026, 1, 2, 3, 0, 0), j.StartTime);
    t.Eq("EndTime", new DateTime(2026, 1, 2, 4, 0, 0), j.EndTime);
    t.Eq("Created", new DateTime(2026, 1, 2, 3, 4, 5), j.Files[0].Created);
}

void SelfCsv(Report t)
{
    Directory.CreateDirectory(t.Dir);
    string log = Path.Combine(t.Dir, "a.log"), csv = Path.Combine(t.Dir, "a.csv");
    WriteLog(log, SampleLog());
    const string head = "\"index\",\"status\",\"size\",\"full filename\",\"filename\",\"extension\",\"verify\",\"horizontal\",\"vertical\",\"frames\",\"fragments\",\"start sector\",\"create date\",\"modify date\"";
    const string row0 = @"""0"",""OK"",""1234567"",""C:\out\recover_0.360"",""recover_0.360"",""360"",""OK"",""780"",""438"",""1e"",""2"",""8000"",""2026-01-02  03:04:05"",""2026-01-02  03:05:06""";
    const string row1 = @"""1"",""?"",""64"",""C:\out\recover_1.mp4"",""recover_1.mp4"",""mp4"",""?"","""","""","""",""1"",""20000"","""",""""";

    void Lines(string what, CsvExportOptions? options, params string[] want)
    {
        LogStore.ExportCsv(log, csv, options);
        var got = File.ReadAllLines(csv, Encoding.Latin1);
        t.Eq(what, string.Join("\n", want), string.Join("\n", got));
    }
    Lines("default", null, head, row0, row1);
    Lines("con MD5", new() { IncludeMd5Columns = true }, head + ",\"MD5 hash\",\"data_runs\"",
        row0 + ",\"000102030405060708090A0B0C0D0E0F\",\"8000\",\"40\",\"9000\",\"80\"",
        row1 + $",\"{new string('F', 32)}\",\"20000\",\"40\"");

    LogStore.ExportCsv(log, csv, new() { Hex = false });
    var dec = File.ReadAllLines(csv, Encoding.Latin1);
    t.Eq("decimale: size e start sector", true, dec[1].Contains("\"19088743\"") && dec[1].Contains("\"32768\""));

    // 1536 frammenti: la riga si ferma appena supera 0x1781 caratteri.
    var big = SampleLog().Records[0] with { Fragments = MaxFrag, Map = Enumerable.Range(0, MaxFrag).Select(i => new Frag(0x8000 + i * 64, 64, i, 1)).ToList() };
    WriteLog(log, SampleLog() with { Records = [big] });
    LogStore.ExportCsv(log, csv, new() { IncludeMd5Columns = true });
    int length = File.ReadAllLines(csv, Encoding.Latin1)[1].Length;
    if (length < 0x1781 || length >= 0x1781 + 16) t.Errors.Add($"data_runs troncato male: riga di {length} caratteri");
}

void SelfNoise(Report t)
{
    string img = Path.Combine(t.Dir, "rumore.img"), outDir = Path.Combine(t.Dir, "out");
    Directory.CreateDirectory(outDir);
    LogStore.DataDirectory = Path.Combine(t.Dir, "gpr_data");
    var noise = new byte[4 << 20];
    new Random(12345).NextBytes(noise);
    File.WriteAllBytes(img, noise);

    var res = RecoveryEngine.Run(new JobOptions { SourcePath = img, OutputDirectory = outDir });
    t.Eq("Completed", true, res.Completed);
    t.Eq("Cancelled", false, res.Cancelled);
    t.Eq("JobResult.Files", 0, res.Files.Count);
    t.Eq("file recover_*", 0, Directory.GetFiles(outDir, "recover_*", SearchOption.AllDirectories).Length);
    t.Eq("log creato", true, File.Exists(res.LogPath));
    t.Eq("immagine sorgente invariata (md5)", Md5(noise), Md5(File.ReadAllBytes(img)));
}

void SelfBadInput(Report t)
{
    Directory.CreateDirectory(t.Dir);
    LogStore.DataDirectory = Path.Combine(t.Dir, "gpr_data");
    string img = Path.Combine(t.Dir, "a.img"), missing = Path.Combine(t.Dir, "manca.img");
    File.WriteAllBytes(img, new byte[65536]);
    foreach (var (what, source, output) in new[] { ("input mancante", missing, t.Dir), ("output relativo", img, "out"), ("output su un file", img, img) })
    {
        var res = RecoveryEngine.Run(new JobOptions { SourcePath = source, OutputDirectory = output });
        t.Eq(what + ": Completed", false, res.Completed);
        t.Eq(what + ": Message presente", true, res.Message.Length > 0);
    }
    try { LogStore.LoadFiles(img); t.Errors.Add("LoadFiles su un non-log: nessuna eccezione"); }
    catch (InvalidDataException) { }
}

// ---- test unitari su fixture ----

void UnitMaps(Report t)
{
    foreach (var image in cases.Select(c => c.Image).Distinct())
    {
        var (size, map) = ReadMap(image);
        using var s = File.OpenRead(P("immagini_test", image + ".img"));
        t.Eq($"{image}: lunghezza = cluster * voci", (long)size * map.Count, s.Length);
        var buf = new byte[size];
        for (int i = 0; i < map.Count; i++)
        {
            s.ReadExactly(buf);
            if (Md5(buf) != map[i].Md5) { t.Errors.Add($"{image}: md5 cluster {i} diverso dal JSON"); break; }
        }
    }
    t.Eq("originale video", VideoLen, Original("video").Length);
    t.Eq("originale proxy", ProxyLen, Original("proxy").Length);
    t.Eq("originale video md5 (findings/md5.md 3.3)", "44918e7c63168df0f56c9f58251d206e", Md5(Original("video")));
}

void UnitReferenceLogs(Report t)
{
    foreach (var c in cases)
    {
        var log = Parse(ReferenceLog(c.Job));
        t.Eq($"job{c.Job} record", Join(c.Files.Select(f => f.Name)), Join(log.Records.Select(r => r.Name)));
        foreach (var f in c.Files) t.Eq($"job{c.Job} {f.Name} md5", f.Md5, log.Records.FirstOrDefault(r => r.Name == f.Name)?.Md5);
    }
    t.Eq("LogStore.HeaderSize", Header, LogStore.HeaderSize);
    t.Eq("LogStore.RecordSize", Rec, LogStore.RecordSize);
    t.Eq("LogStore.MaxFragments", MaxFrag, LogStore.MaxFragments);
}

void UnitLoadFiles(Report t)
{
    foreach (int job in cases.Select(c => c.Job).Prepend(19).Append(20).Order())
    {
        var mine = Parse(ReferenceLog(job)).Records;
        var core = LogStore.LoadFiles(ReferenceLog(job));
        t.Eq($"job{job} record", mine.Count, core.Count);
        foreach (var (m, l) in mine.Zip(core))
        {
            var g = FromInfo(l);
            CompareRecord(t, $"job{job} {m.Name}", m, g);
            if (!m.Map.SequenceEqual(g.Map)) t.Errors.Add($"job{job} {m.Name}: mappa diversa (voci {m.Map.Count}/{g.Map.Count})");
        }
    }
}

void UnitLoadJobs(Report t)
{
    LogStore.DataDirectory = Path.Combine(t.Dir, "gpr_data");
    Directory.CreateDirectory(LogStore.LogDirectory);
    var sources = Enumerable.Range(19, 11).Select(ReferenceLog).ToList();
    foreach (var s in sources) File.Copy(s, Path.Combine(LogStore.LogDirectory, Path.GetFileName(s)));
    var jobs = LogStore.LoadJobs();
    t.Eq("job letti", sources.Count, jobs.Count);
    foreach (var s in sources)
    {
        var name = Path.GetFileName(s);
        var j = jobs.FirstOrDefault(x => Path.GetFileName(x.LogPath) == name);
        if (j == null) { t.Errors.Add("manca " + name); continue; }
        var h = Parse(s);
        t.Eq(name + " Camera", h.Camera, j.Camera);
        t.Eq(name + " InputPath", h.Source, j.InputPath);
        t.Eq(name + " Format", h.Format, j.Format);
        t.Eq(name + " ClusterSizeSectors", h.ClusterSize, j.ClusterSizeSectors);
        t.Eq(name + " ClusterStartSectors", h.ClusterStart, j.ClusterStartSectors);
        t.Eq(name + " record", h.Records.Count, j.Files.Count);
        foreach (var (label, ft, got) in new[] { ("StartTime", h.StartFt, j.StartTime), ("EndTime", h.EndFt, j.EndTime) })
            if (got != DateTime.FromFileTime(ft) && got != DateTime.FromFileTimeUtc(ft))
                t.Errors.Add($"{name} {label}: atteso {DateTime.FromFileTime(ft):O} ottenuto {got:O}");
    }
}

// Riferimento: gli export CSV reali di gpr64 (opzioni di default: esadecimale).
void UnitCsv(Report t)
{
    Directory.CreateDirectory(t.Dir);
    var refs = Directory.GetFiles(P("artefatti", "export"), "files_*.csv");
    if (refs.Length == 0) t.Errors.Add("nessun CSV di riferimento");
    foreach (var csv in refs)
    {
        var job = Path.GetFileNameWithoutExtension(csv)["files_".Length..];
        var output = Path.Combine(t.Dir, job + ".csv");
        LogStore.ExportCsv(P("artefatti", "gpr_data", "log", job + ".log"), output);
        string[] want = File.ReadAllLines(csv, Encoding.Latin1), got = File.ReadAllLines(output, Encoding.Latin1);
        var diff = Enumerable.Range(0, Math.Max(want.Length, got.Length))
            .Where(i => i >= want.Length || i >= got.Length || want[i] != got[i]).ToList();
        if (diff.Count == 0) continue;
        int k = diff[0];
        t.Errors.Add($"{job}: {diff.Count} righe diverse su {want.Length}; riga {k + 1}");
        t.Errors.Add("  atteso:   " + (k < want.Length ? want[k] : "(fine file)"));
        t.Errors.Add("  ottenuto: " + (k < got.Length ? got[k] : "(fine file)"));
    }
}

// ---- supporto ----

(int Cluster, List<(string Kind, int Index, string Md5)> Map) ReadMap(string image)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(P("immagini_test", image + ".json")));
    var map = doc.RootElement.GetProperty("mappa").EnumerateArray()
        .Select(e => (e[0].GetString()!, e[1].GetInt32(), e[2].GetString()!)).ToList();
    return (doc.RootElement.GetProperty("cluster").GetInt32(), map);
}

byte[] Original(string kind)
{
    if (originals.TryGetValue(kind, out var cached)) return cached;
    string image = kind == "video" ? "1_contiguo" : "3_interlacciato";
    var (size, map) = ReadMap(image);
    var img = File.ReadAllBytes(P("immagini_test", image + ".img"));
    var data = map.Select((e, pos) => (e, pos)).Where(x => x.e.Kind == kind).OrderBy(x => x.e.Index)
        .SelectMany(x => img.Skip(x.pos * size).Take(size)).Take(kind == "video" ? VideoLen : ProxyLen).ToArray();
    return originals[kind] = data;
}

string ReferenceLog(int job) => P("artefatti", job >= 28 ? "test2" : "test", $"20261228_job00{job}.log");

static LogFile Parse(string path)
{
    var d = File.ReadAllBytes(path);
    if (d.Length < Header || (d.Length - Header) % Rec != 0 || BinaryPrimitives.ReadInt32LittleEndian(d) != Header)
        throw new InvalidDataException($"log malformato: {path}, {d.Length} byte");
    static string Str(ReadOnlySpan<byte> s) { int n = s.IndexOf((byte)0); return Encoding.Latin1.GetString(n < 0 ? s : s[..n]); }
    int I32(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o));
    long I64(int o) => BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(o));
    int U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));
    var records = new List<LogRec>();
    for (int r = Header; r < d.Length; r += Rec)
    {
        var map = new List<Frag>();
        for (int i = 0; i < MaxFrag && I32(r + 0x31F8 + 4 * i) != 0; i++)
            map.Add(new(I64(r + 0x1F8 + 8 * i), I32(r + 0x31F8 + 4 * i), I64(r + 0x49F8 + 8 * i), I32(r + 0x79F8 + 4 * i)));
        var full = Str(d.AsSpan(r + 0x0C, 0x140));
        records.Add(new(full[(full.LastIndexOf('\\') + 1)..], I64(r + 0x150), I32(r + 0x1AC), I64(r + 0x160), I32(r + 0x168), I32(r + 0x1B4),
            U16(r + 0x9206), U16(r + 0x920A), I32(r + 0x920C), Convert.ToHexStringLower(d, r + 0x1E0, 16), map));
    }
    return new(I64(8), I64(16), Str(d.AsSpan(0x124, 0x40)), Str(d.AsSpan(0x164, 0x120)), I32(0x284), I32(0x2A0), I32(0x2E8), records);
}

static List<int> BadBlocks(byte[] a, byte[] b)
{
    var bad = new List<int>();
    for (int o = 0; o < Math.Max(a.Length, b.Length); o += Block)
        if (!Slice(a, o).SequenceEqual(Slice(b, o))) bad.Add(o / Block);
    return bad;
    static ReadOnlySpan<byte> Slice(byte[] x, int o) => o >= x.Length ? default : x.AsSpan(o, Math.Min(Block, x.Length - o));
}

static string Ranges(IReadOnlyList<int> v)
{
    var parts = new List<string>();
    for (int i = 0, j; i < v.Count; i = j + 1)
    {
        for (j = i; j + 1 < v.Count && v[j + 1] == v[j] + 1; j++) { }
        parts.Add(i == j ? $"{v[i]}" : $"{v[i]}-{v[j]}");
    }
    var s = string.Join(",", parts.Take(30));
    return parts.Count > 30 ? $"{s},... ({v.Count} blocchi)" : s;
}

static string Hex(byte[] d, int o) => o >= d.Length ? "(fine file)" : Convert.ToHexStringLower(d, o, Math.Min(8, d.Length - o));
static string Md5(byte[] d) => Convert.ToHexStringLower(MD5.HashData(d));
static string Join(IEnumerable<string?> v) => string.Join(",", v.Order(StringComparer.OrdinalIgnoreCase));

static string? FindRoot()
{
    static bool Has(string d) => Directory.Exists(Path.Combine(d, "immagini_test")) && Directory.Exists(Path.Combine(d, "artefatti"));
    var env = Environment.GetEnvironmentVariable("OPENGPR_FIXTURES");
    // Una variabile sbagliata deve fallire, non trasformare i test in SKIP.
    if (!string.IsNullOrWhiteSpace(env))
        return Has(env) ? Path.GetFullPath(env) : throw new DirectoryNotFoundException("OPENGPR_FIXTURES senza immagini_test/ e artefatti/: " + env);
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            if (Has(d.FullName)) return d.FullName;
    return null;
}

record FileExp(string Name, string Kind, string Md5, int[] Bad);
record TestCase(string Name, string Image, string ClusterSize, int Job, FileExp[] Files);
record struct Frag(long StartSector, int LengthSectors, long StartCluster, int ClusterCount);
record LogRec(string Name, long Size, int Fragments, long Start, int Status, int Verify, int Width, int Height, int Frames, string Md5, List<Frag> Map);
record LogFile(long StartFt, long EndFt, string Camera, string Source, int Format, int ClusterStart, int ClusterSize, List<LogRec> Records);

sealed class Report(string dir)
{
    public string Dir { get; } = dir;
    public List<string> Errors { get; } = new();
    public List<string> Info { get; } = new();
    public List<string> Trace { get; } = new();
    public void Eq<T>(string what, T want, T got)
    {
        if (!EqualityComparer<T>.Default.Equals(want, got)) Errors.Add($"{what}: atteso {want} ottenuto {got}");
    }
}

// Progress<T> consegnerebbe in modo asincrono: le ultime righe di trace andrebbero perse.
sealed class SyncProgress(Action<JobProgress> handler) : IProgress<JobProgress>
{
    public void Report(JobProgress value) => handler(value);
}
