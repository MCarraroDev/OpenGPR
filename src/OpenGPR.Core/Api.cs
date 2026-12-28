using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenGPR.Core;

/// <summary>Menu order of the original camera type combo (index = numeric value).</summary>
public enum CameraProfile
{
    Auto = 0,
    Hero = 1,
    Hero23 = 2,
    Hero4 = 3,
    Hero5 = 4,
    Hero6 = 5,
    Hero7 = 6,
    Hero8 = 7,
    Hero9 = 8,
    Hero10 = 9,
    Hero11 = 10,
    GoProMax = 11,
    DjiAvc = 12,
    DjiHvc = 13,
    Canon = 14,
    Nokia = 15,
    SonyPmw = 16,
    SonyIlmeFx3 = 17,
    Boblov = 18,
    Panasonic = 19,
    ICatch = 20,
    Sony = 21,
    Insta360 = 22,
    Uniden = 23
}

public sealed class JobOptions
{
    public string SourcePath { get; set; } = "";
    public bool SourceIsImageFile { get; set; } = true;
    public string OutputDirectory { get; set; } = "";
    public CameraProfile Camera { get; set; } = CameraProfile.Auto;
    public string ChipCapacity { get; set; } = "Auto";
    public string ClusterStart { get; set; } = "Auto";
    public string ClusterSize { get; set; } = "Auto";
    public string ReadStart { get; set; } = "All";
    public bool StopOnBlank { get; set; } = true;
    public bool SaveFullImage { get; set; }
    public bool ProcessFrags { get; set; }
    public bool RecoverExfat { get; set; }
    public bool ShowThumbs { get; set; } = true;
    public bool UnallocatedSpaceOnly { get; set; }
}

public sealed class ScanCounters
{
    public int Ftyp { get; set; }
    public int Moov { get; set; }
    public int Mdat { get; set; }
    public int Jpg { get; set; }
    public int Videos { get; set; }
    public int Frames { get; set; }
    public int DuplicateClusters { get; set; }
    /// <summary>Elements found but not yet part of a recovered file; Frames counts the video frames in the same way.</summary>
    public int FtypPending { get; set; }
    public int MoovPending { get; set; }
    public int MdatPending { get; set; }
    public long SectorNumber { get; set; }
    public int ClusterSizeSectors { get; set; }
    public int ClusterStartSector { get; set; }
    public bool Fat32 { get; set; }
    public bool Exfat { get; set; }
    public ScanCounters Clone() => (ScanCounters)MemberwiseClone();
}

public sealed class JobProgress
{
    /// <summary>Text shown in the status line (edit 1016) / status bar.</summary>
    public string StatusText { get; set; } = "";
    /// <summary>One trace line, already formatted without timestamp.</summary>
    public string? TraceLine { get; set; }
    /// <summary>0..100 progress bar percentage.</summary>
    public int Percent { get; set; }
    public ScanCounters Counters { get; set; } = new();
    /// <summary>Optional image file (BMP/PNG/JPG) to show in the preview box (1020).</summary>
    public string? PreviewImagePath { get; set; }
    /// <summary>Camera name as written in the log; empty until it is known.</summary>
    public string DetectedCameraName { get; set; } = "";
    public List<string> ThumbnailPaths { get; set; } = new();
}

public sealed class RecoveredFileInfo
{
    public string Name { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public long Size { get; set; }
    public int Fragments { get; set; }
    public long StartSector { get; set; }
    /// <summary>record+0x168: 1 = OK, 0 = '?'.</summary>
    public int Status { get; set; }
    /// <summary>record+0x1b4: 1 = verified OK, 2 = failed, 0 = '?'.</summary>
    public int Verify { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Frames { get; set; }
    public int LowRes { get; set; }
    public DateTime? Created { get; set; }
    public DateTime? Modified { get; set; }
    public string Md5Hex { get; set; } = "";
    public double? Longitude { get; set; }
    public double? Latitude { get; set; }
    public List<FragmentInfo> Map { get; set; } = new();
}

public sealed class FragmentInfo
{
    public long StartSector { get; set; }
    public int LengthSectors { get; set; }
    public long StartCluster { get; set; }
    public int ClusterCount { get; set; }
}

public enum ClusterCellKind : byte
{
    Free = 0,
    Video = 1,
    LowRes = 2,
    Photo = 3,
    Other = 4,
    Duplicate = 5,
    /// <summary>Elements found by the scan in clusters that no recovered file uses.</summary>
    Ftyp = 6,
    Moov = 7,
    Mdat = 8,
    UnusedFrame = 9
}

public sealed class ClusterMapData
{
    public int ClusterSizeSectors { get; set; }
    public int ClusterStartSector { get; set; }
    public int TotalClusters { get; set; }
    public byte[] States { get; set; } = Array.Empty<byte>();
}

public sealed class JobResult
{
    public bool Completed { get; set; }
    public bool Cancelled { get; set; }
    public string Message { get; set; } = "";
    public string? LogPath { get; set; }
    public List<RecoveredFileInfo> Files { get; set; } = new();
    public ClusterMapData? ClusterMap { get; set; }
}

public sealed class LogJobInfo
{
    public string LogPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public string Camera { get; set; } = "";
    public string InputPath { get; set; } = "";
    public int Format { get; set; }
    public int ClusterStartSectors { get; set; }
    public int ClusterSizeSectors { get; set; }
    public List<RecoveredFileInfo> Files { get; set; } = new();
}

public sealed class CsvExportOptions
{
    public bool Hex { get; set; } = true;
    /// <summary>Append the optional "MD5 hash" and "data_runs" columns to the CSV export.</summary>
    public bool IncludeMd5Columns { get; set; }
}

/// <summary>
/// Binary log reader/writer (gpr_data/log/AAAAMMGG_jobNNNN.log), CSV export, trace and settings paths.
/// </summary>
public static class LogStore
{
    public const int HeaderSize = 0x738;
    public const int RecordSize = 0x9428;
    public const int MaxFragments = 1536;

    private static string _dataDirectory = ResolveDefaultDataDirectory();

    /// <summary>Root equivalent to C:\ProgramData\gpr_data. Override in tests or via OPENGPR_DATA.</summary>
    public static string DataDirectory
    {
        get => _dataDirectory;
        set => _dataDirectory = value;
    }

    public static string LogDirectory => Path.Combine(DataDirectory, "log");
    public static string TempDirectory => Path.Combine(DataDirectory, "temp");
    public static string ExportDirectory => Path.Combine(DataDirectory, "export");

    private static string ResolveDefaultDataDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("OPENGPR_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenGPR", "gpr_data");
        return local;
    }

    public static IReadOnlyList<LogJobInfo> LoadJobs() => LogStoreImpl.LoadJobs();
    public static IReadOnlyList<RecoveredFileInfo> LoadFiles(string logPath) => LogStoreImpl.LoadFiles(logPath);
    public static void ExportCsv(string logPath, string csvPath, CsvExportOptions? options = null) => LogStoreImpl.ExportCsv(logPath, csvPath, options ?? new CsvExportOptions());
    public static void EnsureDirectories() => LogStoreImpl.EnsureDirectories();
    public static void AppendTrace(string message) => LogStoreImpl.AppendTrace(message);
}

/// <summary>Main recovery entry point (scan + recover_hero4black path for GoPro Max / Hero).</summary>
public static class RecoveryEngine
{
    public static JobResult Run(JobOptions options, IProgress<JobProgress>? progress = null, CancellationToken ct = default)
        => RecoveryEngineImpl.Run(options, progress, ct);

    public static Task<JobResult> RunAsync(JobOptions options, IProgress<JobProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => Run(options, progress, ct), ct);
}
