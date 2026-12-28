using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static OpenGPR.Core.Bytes;

namespace OpenGPR.Core;

/// <summary>Stage 2: photos and WAV files, assumed to be contiguous.</summary>
internal sealed partial class Reconstructor
{
    private const int MaxPhotoClusters = 0x200;

    /// <summary>Called with the path of each complete JPEG.</summary>
    public Action<string>? PhotoSaved { get; init; }

    private void SavePhotosAndAudio()
    {
        for (int i = 0; i < scan.Atoms.Count && !ct.IsCancellationRequested; i++)
        {
            Atom atom = scan.Atoms[i];
            if (atom.Type is AtomType.Jpeg or AtomType.Thumbnail or AtomType.Tiff) Guard(() => SavePhoto(atom));
            else if (atom.Type == AtomType.Riff) Guard(() => SaveAudio(i));
        }
    }

    private void SavePhoto(Atom atom)
    {
        trace("save jpeg");
        // A JPEG holds two smaller ones, so its end is the third end marker; raw photos have none.
        var (extension, endMarkers) = atom.Type switch { AtomType.Jpeg => (".jpg", 3), AtomType.Thumbnail => (".thm", 1), _ => (".gpr", 0) };
        string path = Path.Combine(outputDirectory, $"recover_thumb_{_photoNumber++}{extension}");
        status("Stage 2 of 5 : Save JPEGS & RAW : " + path, 0);
        var file = new OutputFile(path, atom.Sector, new FileMap(_sectors, scan.Origin));
        LogRecord r = file.Record;
        using (var output = new HashedFile(path, create: true))
        {
            long position = 0, sector = atom.Sector, end = -1;
            for (int k = 0; k < MaxPhotoClusters && sector < scan.Capacity && end < 0; k++, sector += _sectors)
            {
                source.Read(_buffer, sector, _sectors);
                if (StartsAnotherFile(_buffer, k == 0)) break;
                Write(output, file, sector, position);
                if (k == 0) r.Modified = ReadExifDate(_buffer);
                for (int p = 0; endMarkers > 0 && end < 0; p += 2)
                {
                    int hit = _buffer.AsSpan(p).IndexOf(JpegEnd);
                    if (hit < 0) break;
                    p += hit;
                    r.Status = r.Verify = 1;
                    if (--endMarkers == 0) end = position + p + 2;
                }
                position += _size;
            }
            r.Size = end < 0 ? position : end;
            output.FinishHash().CopyTo(r.Md5);
        }
        Finish(file);
        if (atom.Type == AtomType.Jpeg && r.Status == 1) PhotoSaved?.Invoke(path);
        trace("save jpeg completed");
    }

    private static bool StartsAnotherFile(byte[] b, bool first)
    {
        if ((Is(b, 4, "ftyp"u8) && !Is(b, 4, "ftypcrx "u8)) || Is(b, 4, "moov"u8) || Is(b, 4, "mdat"u8)) return true;
        return !first && (IsTiff(b, 0) || (BE32(b, 0) == 0xFFD8FFE1 && IsTiff(b, 12)));

        static bool IsTiff(byte[] b, int o) => Is(b, o, "II*\0"u8) || Is(b, o, "MM\0*"u8);
    }

    [GeneratedRegex(@"2\d{3}:\d\d:\d\d \d\d:\d\d:\d\d")]
    private static partial Regex ExifDate { get; }

    // Zero when there is no valid date.
    private static long ReadExifDate(byte[] b)
    {
        string text = Encoding.Latin1.GetString(b, 0, Math.Min(b.Length, 0x1000));
        string? date = ExifDate.Matches(text).LastOrDefault()?.Value;
        return DateTime.TryParseExact(date, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime d) ? d.ToFileTimeUtc() : 0;
    }

    // The first cluster comes from the RIFF atom, the others from the data clusters that follow it in the scan.
    private void SaveAudio(int index)
    {
        trace("save wav");
        string path = Path.Combine(outputDirectory, $"recover_wav_{_photoNumber++}.wav");
        status("Stage 2 of 5 : Save WAV : " + path, 0);
        var file = new OutputFile(path, scan.Atoms[index].Sector, new FileMap(_sectors, scan.Origin));
        using (var output = new HashedFile(path, create: true))
        {
            CopyCluster(output, file, scan.Atoms[index].Sector, 0);
            long position = _size;
            file.Record.Size = LE32(_buffer, 4);
            foreach (Atom data in scan.Atoms.Skip(index + 1).Where(a => a.Type == AtomType.WavData))
            {
                if (position > file.Record.Size) break;
                CopyCluster(output, file, data.Sector, position);
                position += _size;
            }
            output.FinishHash().CopyTo(file.Record.Md5);
        }
        Finish(file);
        trace("save wav - completed");
    }

    private void Finish(OutputFile file)
    {
        file.Record.SetFragments(file.Map.ToFragments());
        file.SetFileDates();
        log.Append(file.Record);
        Files.Add(file);
        MarkClusters(file);
        scan.Counters.Jpg = _photoNumber;
    }
}
