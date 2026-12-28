namespace OpenGPR.Core;

/// <summary>A file being recovered, with its log record and the position of the moov atom found in stage 3.</summary>
internal sealed class OutputFile
{
    private string _path = "";

    public LogRecord Record { get; } = new();
    public FileMap Map { get; }
    public long MoovOffset { get; set; }
    public long MoovSize { get; set; }
    public long MdatSize { get; set; }

    /// <summary>The real path: the record stores it in Latin-1 and cuts it to 0x143 characters.</summary>
    public string Path
    {
        get => _path;
        private set => Record.FullPath = _path = value;
    }

    public OutputFile(string path, long startSector, FileMap map)
    {
        Path = path;
        Map = map;
        Record.StartSector = startSector;
    }

    public void ChangeExtension(string extension)
    {
        string target = System.IO.Path.ChangeExtension(Path, extension);
        File.Move(Path, target, overwrite: true);
        Path = target;
    }

    /// <summary>Copies the media dates of the record to the file; the output must be closed.</summary>
    public void SetFileDates()
    {
        if (Record.Created > 0) File.SetCreationTimeUtc(Path, DateTime.FromFileTimeUtc(Record.Created));
        if (Record.Modified > 0) File.SetLastWriteTimeUtc(Path, DateTime.FromFileTimeUtc(Record.Modified));
    }

    public RecoveredFileInfo ToInfo()
    {
        RecoveredFileInfo info = Record.ToInfo();
        info.OutputPath = Path;
        info.Name = System.IO.Path.GetFileName(Path);
        return info;
    }
}
