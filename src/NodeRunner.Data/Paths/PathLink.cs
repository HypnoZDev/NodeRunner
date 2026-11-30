namespace NodeRunner.Data.Paths;

// A one-way connection from a node to another node (possibly in a neighbouring area).
public readonly record struct PathLink(PathNodeId Target, byte Flags0, byte Flags1, byte Flags2, byte Length)
{
    public int LanesForward => (Flags2 >> 5) & 7;

    public int LanesBackward => (Flags2 >> 2) & 7;

    public bool IsShortcut => (Flags2 & 0x02) != 0;
    public bool DontUseForNavigation => (Flags2 & 0x01) != 0;
    public bool IsNarrowRoad => (Flags1 & 0x02) != 0;

    // Width of the central reservation between the two ways (metres, same value on the link back); 15 = single track,
    // both ways on the middle of the road (mostly alleys, car parks, dirt roads).
    public int CentreWidth => Flags1 >> 4;
    public bool IsSingleTrack => CentreWidth == 15;
}
