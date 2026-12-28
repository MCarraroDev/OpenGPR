namespace OpenGPR.Core;

/// <summary>
/// Chooses where a chunk starts among the markers, from its offset in the cluster. Order and distances decide which
/// clusters end up in the file, so the steps follow gpr64 exactly.
/// </summary>
/// <param name="header">Bytes between a marker and its sample: 16 for the "GP" list, 0 for the primary one.</param>
internal sealed class CandidateSearch(MarkerList markers, uint header)
{
    private const long Far = 0x10000000000;

    public long SectorOf(int marker) => markers.At(marker).Sector;

    private uint SampleOffset(int i) => markers.At(i).Offset + header;

    private static bool Near(uint wanted, uint found) =>
        found == wanted || found == ((wanted + 7) & ~7u) || found == wanted + 0x24 || found == wanted + 0x28 || found == wanted + 0x2C;

    /// <summary>Returns the index of the best marker or -1.</summary>
    /// <param name="offsets">Offsets in the cluster of the wanted chunk and of the two video chunks after it (0 = none).</param>
    /// <param name="near">Sector of the previous chunk.</param>
    public int Find((uint Chunk, uint Next, uint Second) offsets, long near, uint length, bool includeUsed)
    {
        var (a, b, c) = offsets;
        int first = markers.FirstFrom(near);
        if (first < markers.Count && markers.At(first).Sector > near && first != 0) first--;

        // Close to the previous chunk, exact offset, followed by the next chunk. Used markers are accepted here.
        for (int k = 0; k < 0x50; k++)
            if (SampleOffset(first + k) == a)
                for (int l = 1; l < 0x40; l++)
                    if (SampleOffset(first + k + l) == b) return first + k;

        for (int k = 0; k < 0x50; k++)
            if (Near(a, SampleOffset(first + k))) return first + k;

        return FindByLength(a, b, near, length, includeUsed) ?? FindByOffsets(a, b, c, near, includeUsed);
    }

    // Null when nothing matches, so that the last step runs.
    private int? FindByLength(uint a, uint b, long near, uint length, bool includeUsed)
    {
        uint high = (length + 7) & ~7u, low = high - 7;
        if (low <= 0x400) return null;
        int? best = null;
        long bestDistance = Far;
        for (int i = 0; i < markers.Count; i++)
        {
            ref readonly Marker m = ref markers.At(i);
            if ((m.Flags & Marker.Used) != 0 && !includeUsed) continue;
            if (!(low <= m.Length + 0x10 && m.Length <= high) && m.Length != length) continue;
            if (!Near(a, m.Offset + header)) continue;
            best ??= -1;
            for (int l = 1; l < 0x30; l++)
                if (Near(b, SampleOffset(i + l)))
                {
                    if (markers.At(i + l).Sector - near < 0x20000) return i;
                    break;
                }
            long distance = near < m.Sector ? (m.Sector - near) * 16 : near - m.Sector; // going back costs less
            if (distance < bestDistance) (bestDistance, best) = (distance, i);
        }
        return best;
    }

    private int FindByOffsets(uint a, uint b, uint c, long near, bool includeUsed)
    {
        for (int window = 0x10; window < 0x80; window += 0x10)
        {
            int best = -1;
            bool found = false;
            long bestDistance = Far;
            for (int i = 0; i < markers.Count; i++)
            {
                ref readonly Marker m = ref markers.At(i);
                uint y = m.Offset + header;
                if (y != a && y != a + 0x24 && y != a + 0x28) continue;
                if ((m.Flags & Marker.Used) != 0 && !includeUsed) continue;
                if (b != 0)
                {
                    int l = 1;
                    while (l < window && !Near(b, SampleOffset(i + l))) l++;
                    if (c != 0)
                        while (l < window && !Near(c, SampleOffset(i + l))) l++;
                    if (l == window) continue;
                }
                found = true;
                long distance = Math.Abs(m.Sector - near);
                if (distance < bestDistance) (bestDistance, best) = (distance, i);
            }
            if (found) return best;
        }
        return -1;
    }

    /// <summary>Last resort: the closest marker with a similar offset or the same length, used or not.</summary>
    public int FindNearest(uint a, uint length, long near)
    {
        int best = -1;
        long bestDistance = Far;
        for (int i = 0; i < markers.Count; i++)
        {
            ref readonly Marker m = ref markers.At(i);
            if (!Near(a, m.Offset + header) && length - m.Length is not (0 or 0x24 or 0x28 or 0x2C)) continue;
            long distance = Math.Abs(m.Sector - near);
            if (distance < bestDistance) (bestDistance, best) = (distance, i);
        }
        return best;
    }
}
