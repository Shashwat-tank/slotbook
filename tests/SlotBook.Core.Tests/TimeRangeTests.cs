using SlotBook.Core;

namespace SlotBook.Core.Tests;

public class TimeRangeTests
{
    private static DateTime At(int hour) => new(2026, 1, 1, hour, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(9, 10, 10, 11, false)] // touching ends don't overlap (half-open)
    [InlineData(9, 11, 10, 12, true)]
    [InlineData(9, 12, 10, 11, true)]
    [InlineData(10, 11, 9, 10, false)]
    public void Overlaps_is_half_open(int s1, int e1, int s2, int e2, bool expected)
    {
        Assert.Equal(expected, new TimeRange(At(s1), At(e1)).Overlaps(new TimeRange(At(s2), At(e2))));
        Assert.Equal(expected, new TimeRange(At(s2), At(e2)).Overlaps(new TimeRange(At(s1), At(e1))));
    }
}
