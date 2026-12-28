using System.ComponentModel;

namespace OpenGPR.Core;

internal static class RecoveryEngineImpl
{
    public static JobResult Run(JobOptions options, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        var job = new Job(options, progress, ct);
        try
        {
            job.Run();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            job.Result.Message = e.Message;
        }
        return job.Result;
    }

    private sealed class Job(JobOptions options, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        private ScanCounters _counters = new();
        private string _status = "", _camera = CameraName(options.Camera);
        private int _percent;

        public JobResult Result { get; } = new();

        public void Run()
        {
            if (options.SourceIsImageFile && !File.Exists(options.SourcePath)) throw new FileNotFoundException("Source image not found: " + options.SourcePath);
            if (!Path.IsPathFullyQualified(options.OutputDirectory)) throw new ArgumentException("The save location must be a full path.");
            // Writing to the card being recovered would destroy its data.
            if (!options.SourceIsImageFile && Path.GetFullPath(options.OutputDirectory).StartsWith(options.SourcePath.Replace(@"\\.\", ""), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Recover drive and output path are the same drive.");
            if (options.Camera is not (CameraProfile.Auto or CameraProfile.Hero) && !IsSupported(options.Camera))
                throw new NotSupportedException(Unsupported);

            Directory.CreateDirectory(options.OutputDirectory);
            using var source = new SectorSource(options.SourcePath, options.SourceIsImageFile);
            var scan = new Scanner(source, options);
            scan.ReadGeometry();
            _counters = scan.Counters;
            using var log = new JobLog(options.SourceIsImageFile ? options.SourcePath : "", _camera, _counters.Exfat, scan.Origin, scan.ClusterSectors);
            Result.LogPath = log.FilePath;

            if (options.SourceIsImageFile) Trace(options.SourcePath);
            if (options.RecoverExfat && _counters.Exfat) Trace("exFAT logical recovery is not available, the raw scan is used");
            Trace("Starting to scan");
            Trace($"cluster_size : 0x{scan.ClusterSectors:x}");
            Trace($"Scan size sectors : 0x{scan.Capacity:x}");
            Status("Starting to scan", 0);
            Scan(scan);
            Status("Stage 1 of 5 : Initial chip scanning completed", 100);
            CountPending(scan);

            if (ct.IsCancellationRequested) Result.Cancelled = true;
            else if (_counters is { Ftyp: 0, Moov: 0, Mdat: 0 })
            {
                Result.Message = "No video sections found - probably not a video memory chip";
                Trace(Result.Message);
                Result.Completed = true;
            }
            else Recover(source, scan, log);
            Status(Result.Cancelled ? "Recovery cancelled" : "Recovery complete", 100);
        }

        private void Scan(Scanner scan)
        {
            string OutputPath(string kind) => Path.Combine(options.OutputDirectory, $"{kind}_image_{DateTime.Now:yyyyMMdd}.img");
            using var partial = File.Create(OutputPath("2gb"));
            using var full = options.SaveFullImage && !options.SourceIsImageFile ? File.Create(OutputPath("full")) : null;
            scan.Run(partial, full, sector =>
            {
                _counters.SectorNumber = sector;
                Status("Stage 1 of 5 : Scanning", (int)(sector * 100 / scan.Capacity));
            }, ct);
        }

        private void Recover(SectorSource source, Scanner scan, JobLog log)
        {
            CameraProfile camera = options.Camera;
            if (camera == CameraProfile.Auto) camera = scan.DetectCamera();
            if (camera == CameraProfile.Hero && scan.HasGoProHeaders) camera = CameraProfile.Hero4;
            _camera = options.Camera == CameraProfile.Auto && camera == CameraProfile.Hero4 ? "Hero 4-11/Max" : CameraName(camera);
            log.SetScan(_camera, _counters.Exfat, scan.Origin, scan.ClusterSectors);
            if (!IsSupported(camera))
            {
                Trace(Result.Message = camera == CameraProfile.Auto ? "Camera type not determined" : Unsupported);
                return;
            }
            Trace(camera switch
            {
                CameraProfile.Hero4 => "Recover Hero 4", CameraProfile.Hero5 => "Recover Hero 5",
                CameraProfile.DjiAvc => "Recover DJI AVC", _ => "Recover Hero 6/7/8/9/10/11/Max",
            });
            if (options.ProcessFrags) Trace("Process frags and partial files is not available");

            var reconstructor = new Reconstructor(source, scan, log, options.OutputDirectory, Trace, (text, percent) =>
            {
                if (text != _status) CountPending(scan);
                Status(text, percent);
            }, ct)
            {
                PhotoSaved = path => { if (options.ShowThumbs) Report(previewPath: path); }
            };
            reconstructor.Run();

            CountPending(scan);
            Result.Files = reconstructor.Files.Select(f => f.ToInfo()).ToList();
            Result.ClusterMap = BuildClusterMap(scan, reconstructor.Files);
            Result.Cancelled = ct.IsCancellationRequested;
            Result.Completed = !Result.Cancelled && reconstructor.Problems.Count == 0;
            Result.Message = string.Join(Environment.NewLine, reconstructor.Problems.Distinct());
        }

        private void CountPending(Scanner scan)
        {
            int Pending(AtomType type) => scan.Atoms.Count(a => a.Type == type && !a.Used);
            (_counters.FtypPending, _counters.MoovPending, _counters.MdatPending) = (Pending(AtomType.Ftyp), Pending(AtomType.Moov), Pending(AtomType.Mdat));
            int frames = 0;
            for (int i = 0; i < scan.Primary.Count; i++)
                if (scan.Primary.At(i) is { Type: Marker.AccessUnit or Marker.Nal } m && (m.Flags & Marker.Used) == 0) frames++;
            _counters.Frames = frames;
        }

        private static ClusterMapData BuildClusterMap(Scanner scan, List<OutputFile> files)
        {
            int size = scan.ClusterSectors;
            var states = new byte[Math.Min((scan.Capacity - scan.Origin) / size, Array.MaxLength)];
            void Set(long sector, ClusterCellKind kind)
            {
                long i = (sector - scan.Origin) / size;
                if (sector >= scan.Origin && i < states.Length) states[i] = (byte)kind;
            }

            for (int i = 0; i < scan.Primary.Count; i++) Set(scan.Primary.At(i).Sector, ClusterCellKind.UnusedFrame);
            for (int i = 0; i < scan.GoPro.Count; i++) Set(scan.GoPro.At(i).Sector, ClusterCellKind.UnusedFrame);
            foreach (long sector in scan.DuplicateSectors) Set(sector, ClusterCellKind.Duplicate);
            foreach (Atom a in scan.Atoms)
                if (a.Type is AtomType.Ftyp or AtomType.Moov or AtomType.Mdat)
                    Set(a.Sector, a.Type == AtomType.Ftyp ? ClusterCellKind.Ftyp : a.Type == AtomType.Moov ? ClusterCellKind.Moov : ClusterCellKind.Mdat);
            foreach (OutputFile file in files.Where(f => f.Record.Status == 1))
            {
                ClusterCellKind kind = Path.GetExtension(file.Path) switch
                {
                    ".jpg" or ".thm" or ".gpr" or ".wav" => ClusterCellKind.Photo,
                    ".lrv" => ClusterCellKind.LowRes,
                    _ => ClusterCellKind.Video,
                };
                foreach (long sector in file.Map.Sectors) Set(sector, kind);
            }
            return new ClusterMapData { ClusterSizeSectors = size, ClusterStartSector = (int)scan.Origin, TotalClusters = states.Length, States = states };
        }

        private void Status(string text, int percent)
        {
            (_status, _percent) = (text, percent);
            Report();
        }

        private void Trace(string line)
        {
            LogStoreImpl.AppendTrace(line);
            Report(line);
        }

        private void Report(string? traceLine = null, string? previewPath = null) => progress?.Report(new JobProgress
        {
            StatusText = _status, Percent = _percent, TraceLine = traceLine, PreviewImagePath = previewPath,
            DetectedCameraName = _camera, Counters = _counters.Clone(),
        });

        private string Unsupported => "Camera type not implemented yet: " + _camera;
    }

    // These share one recovery routine in gpr64; the other cameras have their own.
    private static bool IsSupported(CameraProfile camera) => camera is >= CameraProfile.Hero4 and <= CameraProfile.DjiAvc;

    private static string CameraName(CameraProfile camera) => camera switch
    {
        CameraProfile.Auto => "",
        CameraProfile.Hero23 => "Hero 2 / hero 3",
        CameraProfile.GoProMax => "GoPro Max",
        CameraProfile.DjiAvc => "DJI AVC",
        CameraProfile.DjiHvc => "DJI HVC",
        CameraProfile.SonyPmw => "Sony PMW",
        CameraProfile.SonyIlmeFx3 => "Sony ILME-FX30",
        CameraProfile.ICatch => "iCatch",
        >= CameraProfile.Hero4 and <= CameraProfile.Hero11 => "Hero " + (4 + camera - CameraProfile.Hero4),
        _ => camera.ToString(),
    };
}
