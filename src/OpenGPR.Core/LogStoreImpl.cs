using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace OpenGPR.Core;

internal static class LogStoreImpl
{
    private static readonly Lock TraceLock = new();
    private static string? _traceDirectory, _tracePath;

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(LogStore.LogDirectory);
        Directory.CreateDirectory(LogStore.TempDirectory);
        Directory.CreateDirectory(LogStore.ExportDirectory);
    }

    public static IReadOnlyList<LogJobInfo> LoadJobs()
    {
        var jobs = new List<LogJobInfo>();
        if (!Directory.Exists(LogStore.LogDirectory)) return jobs;
        foreach (string path in Directory.GetFiles(LogStore.LogDirectory, "*.log").Order(StringComparer.OrdinalIgnoreCase))
        {
            // One damaged or locked log must not hide the others.
            try { jobs.Add(LoadJob(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return jobs;
    }

    public static IReadOnlyList<RecoveredFileInfo> LoadFiles(string logPath) => LoadJob(logPath).Files;

    private static LogJobInfo LoadJob(string path)
    {
        var (header, records) = Read(path);
        return new LogJobInfo
        {
            LogPath = path, FileName = Path.GetFileName(path),
            StartTime = LogRecord.ToDate(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8))) ?? default,
            EndTime = LogRecord.ToDate(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(0x10))) ?? default,
            Camera = LogRecord.GetText(header, 0x124, 0x40), InputPath = LogRecord.GetText(header, 0x164, 0x120),
            Format = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x284)),
            ClusterStartSectors = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x2A0)),
            ClusterSizeSectors = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x2E8)),
            Files = records.Select(r => r.ToInfo()).ToList(),
        };
    }

    private static (byte[] Header, List<LogRecord> Records) Read(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = new byte[LogStore.HeaderSize];
        if (f.ReadAtLeast(header, header.Length, false) < header.Length || BinaryPrimitives.ReadInt32LittleEndian(header) != LogStore.HeaderSize)
            throw new InvalidDataException("Not a gpr64 log: " + path);
        var records = new List<LogRecord>();
        while (true)
        {
            var data = new byte[LogStore.RecordSize];
            if (f.ReadAtLeast(data, data.Length, false) < data.Length) return (header, records);
            records.Add(new LogRecord(data));
        }
    }

    public static void ExportCsv(string logPath, string csvPath, CsvExportOptions options)
    {
        string Num(long v) => options.Hex ? v.ToString("x") : v.ToString(CultureInfo.InvariantCulture);
        string NonZero(uint v) => v == 0 ? "" : Num(v);
        static string Date(long t) => LogRecord.ToDate(t)?.ToString("yyyy-MM-dd  HH:mm:ss", CultureInfo.InvariantCulture) ?? "";

        var records = Read(logPath).Records;
        using var w = new StreamWriter(csvPath, false, Encoding.Latin1) { NewLine = "\r\n" };
        w.WriteLine("\"index\",\"status\",\"size\",\"full filename\",\"filename\",\"extension\",\"verify\",\"horizontal\",\"vertical\"," +
                    "\"frames\",\"fragments\",\"start sector\",\"create date\",\"modify date\"" + (options.IncludeMd5Columns ? ",\"MD5 hash\",\"data_runs\"" : ""));
        foreach (var r in records)
        {
            var fields = new List<string>
            {
                Num(r.Index),
                r.Status switch { 1 => "OK", 0x0C => "Status", 0x0D => "Rec'vd", 0x11 => "Directory", 0x17 => "Fragmented recovered", _ => "?" },
                Num(r.Size), r.FullPath, Path.GetFileName(r.FullPath), r.Extension,
            };
            // gpr64 leaves the column out for any other value.
            if (r.Verify <= 2) fields.Add(r.Verify switch { 0 => "?", 1 => "OK", _ => "Fail" });
            fields.AddRange([r.Width == 0 ? "" : Num(r.Width >> 16), r.Height == 0 ? "" : Num(r.Height >> 16), NonZero(r.Frames),
                Num(r.FragmentCount), Num(r.StartSector), Date(r.Created), Date(r.Modified)]);

            var line = new StringBuilder(string.Join(",", fields.Select(s => $"\"{s}\"")));
            if (options.IncludeMd5Columns)
            {
                line.Append($",\"{Convert.ToHexString(r.Md5)}\"");
                for (int i = 0; i < Math.Min(r.FragmentCount, LogStore.MaxFragments); i++)
                {
                    var f = r.GetFragment(i);
                    line.Append($",\"{Num(f.StartSector)}\",\"{Num(f.LengthSectors)}\"");
                    if (line.Length >= 0x1781) break; // gpr64 truncates long lines here
                }
            }
            w.WriteLine(line);
        }
    }

    public static void AppendTrace(string message)
    {
        lock (TraceLock)
        {
            if (_traceDirectory != LogStore.LogDirectory) StartTrace();
            File.AppendAllText(_tracePath!, $"{DateTime.Now:HH:mm:ss} - {message}\r\n", Encoding.Latin1);
        }
    }

    // trace1..trace9 rotate once per process: the one after the most recently written is replaced.
    private static void StartTrace()
    {
        Directory.CreateDirectory(LogStore.LogDirectory);
        string PathOf(int n) => Path.Combine(LogStore.LogDirectory, $"trace{n}.txt");
        int last = Enumerable.Range(1, 9).Where(n => File.Exists(PathOf(n))).DefaultIfEmpty(9).MaxBy(n => File.GetLastWriteTimeUtc(PathOf(n)));
        _tracePath = PathOf(last % 9 + 1);
        _traceDirectory = LogStore.LogDirectory;
        File.WriteAllText(_tracePath, $"{DateTime.Now:HH:mm:ss} - {BuildInfo.Version}\r\n{DateTime.Now:HH:mm:ss} - {DateTime.Now:yyyy-MM-dd  HH:mm:ss}\r\n");
    }
}

/// <summary>Writes the log of one job: header 0x738, then record i at 0x738 + i * 0x9428.</summary>
internal sealed class JobLog : IDisposable
{
    private readonly FileStream _file;
    private readonly byte[] _header = new byte[LogStore.HeaderSize];
    private int _count;

    public string FilePath => _file.Name;

    public JobLog(string inputPath, string camera, bool exfat, long clusterStart, long clusterSize)
    {
        LogStoreImpl.EnsureDirectories();
        int number = Directory.GetFiles(LogStore.LogDirectory, "*_job*.log")
            .Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f).Split("_job")[^1], out int n) ? n + 1 : 0).DefaultIfEmpty(0).Max();
        _file = new FileStream(Path.Combine(LogStore.LogDirectory, $"{DateTime.Now:yyyyMMdd}_job{number:0000}.log"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

        BinaryPrimitives.WriteInt32LittleEndian(_header, LogStore.HeaderSize);
        BinaryPrimitives.WriteInt64LittleEndian(_header.AsSpan(8), LogRecord.Now());
        LogRecord.SetText(_header, 0x164, 0x120, inputPath);
        SetScan(camera, exfat, clusterStart, clusterSize);
    }

    public void SetScan(string camera, bool exfat, long clusterStart, long clusterSize)
    {
        LogRecord.SetText(_header, 0x124, 0x40, camera);
        BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(0x284), exfat ? 2 : 1);
        BinaryPrimitives.WriteInt64LittleEndian(_header.AsSpan(0x2A0), clusterStart);
        BinaryPrimitives.WriteInt64LittleEndian(_header.AsSpan(0x2E8), clusterSize);
        WriteHeader();
    }

    public void Append(LogRecord r)
    {
        r.LoggedAt = r.Accessed = LogRecord.Now();
        r.Extension = Path.GetExtension(r.FullPath).TrimStart('.');
        r.Index = _count++;
        Update(r);
    }

    public void Update(LogRecord r)
    {
        _file.Position = LogStore.HeaderSize + (long)r.Index * LogStore.RecordSize;
        _file.Write(r.Data);
        WriteHeader();
    }

    private void WriteHeader()
    {
        BinaryPrimitives.WriteInt64LittleEndian(_header.AsSpan(0x10), LogRecord.Now());
        _file.Position = 0;
        _file.Write(_header);
        _file.Flush();
    }

    public void Dispose()
    {
        WriteHeader();
        _file.Dispose();
    }
}
