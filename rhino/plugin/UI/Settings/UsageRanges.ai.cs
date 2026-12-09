using Eto.Drawing;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal static class UsageRanges
{
    public static IReadOnlyList<Segment<UsageRange>> Segments { get; } =
    [
        Segment(UsageRange.Today, Localization.LocalizeString("Today", 494)),
        Segment(UsageRange.Week, Localization.LocalizeString("Week", 495)),
        Segment(UsageRange.Month, Localization.LocalizeString("Month", 496)),
        Segment(UsageRange.AllTime, Localization.LocalizeString("All time", 497)),
    ];

    public static SegmentedPicker<UsageRange> Picker() => new(Segments, UsageRange.Week);

    private static Segment<UsageRange> Segment(UsageRange range, string label)
        => new(range, label, SegmentIcon.None, new SegmentStyle.Neutral());
}
