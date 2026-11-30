using NodeRunner.Data.Paths;

namespace NodeRunner.App.World;

// Where the lanes of a GTA V road link lie, as distances to the right of the line from its node to its target: the
// lanes towards the target on the right, those coming back on the left, past half the central reservation; a single
// track keeps to the middle; the lanes of a one-way link spread around the line.
internal static class PathLanes
{
    public const float Width = 5.4f;
    public const float NarrowWidth = 4f;

    public static float LaneWidth(PathLink link) => link.IsNarrowRoad ? NarrowWidth : Width;

    // Middle of lane number lane (0 = nearest the middle of the road) of the lanes towards the target.
    public static float Centre(PathLink link, int lane)
    {
        float width = LaneWidth(link);
        lane = Math.Clamp(lane, 0, Math.Max(link.LanesForward - 1, 0));
        if (link.LanesBackward == 0)
            return (lane - (link.LanesForward - 1) * 0.5f) * width;
        if (link.IsSingleTrack)
            return 0f;
        return link.CentreWidth * 0.5f + (lane + 0.5f) * width;
    }

    // The bands covered by the lanes of both ways (from, to: distances to the right; at least one lane wide).
    public static IEnumerable<(float From, float To)> Bands(PathLink link)
    {
        float width = LaneWidth(link);
        int forward = link.LanesForward, backward = link.LanesBackward;
        if (forward == 0 || backward == 0 || link.IsSingleTrack)
        {
            float half = Math.Max(1, Math.Max(forward, backward)) * width * 0.5f;
            yield return (-half, half);
            yield break;
        }
        float middle = link.CentreWidth * 0.5f;
        yield return (middle, middle + forward * width);
        yield return (-middle - backward * width, -middle);
    }
}
