namespace OpenGPR.Core;

/// <summary>Source cluster of each cluster of an output file, as gpr64 tracks it.</summary>
internal sealed class FileMap(int clusterSectors, long origin)
{
    private const int MaxFragments = 0x5FF;
    private readonly List<long> _sectors = [];

    public IReadOnlyList<long> Sectors => _sectors;

    /// <summary>
    /// Records a cluster written at `position` and forgets everything after it. A position past the end is appended
    /// without a gap, so after a missing chunk the map no longer matches the file: gpr64's logs show the same.
    /// </summary>
    public void Set(long sector, long position, long count = 1)
    {
        if (count > 0x20000) count = 0x100;
        long index = position / (clusterSectors * SectorSource.SectorSize);
        if (index < _sectors.Count) _sectors.RemoveRange((int)index, _sectors.Count - (int)index);
        for (long i = 0; i < count; i++) _sectors.Add(sector + i * clusterSectors);
    }

    public List<FragmentInfo> ToFragments()
    {
        var fragments = new List<FragmentInfo>();
        foreach (long s in _sectors)
        {
            if (fragments.Count > 0 && fragments[^1] is var last && last.StartSector + last.LengthSectors == s)
            {
                last.LengthSectors += clusterSectors;
                last.ClusterCount++;
                continue;
            }
            if (fragments.Count == MaxFragments) fragments.RemoveAt(MaxFragments - 1); // the last place is overwritten
            fragments.Add(new FragmentInfo { StartSector = s, LengthSectors = clusterSectors, StartCluster = (s - origin) / clusterSectors, ClusterCount = 1 });
        }
        return fragments;
    }
}
