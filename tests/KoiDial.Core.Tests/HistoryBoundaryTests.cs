using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class HistoryBoundaryTests
{
    [Theory]
    [InlineData(3,8,5)]
    [InlineData(11,1,4)]
    public void Local_midnight_uses_offset_at_midnight_not_later_in_the_day(int month,int day,int expectedUtcHour)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var later = new DateTimeOffset(2026,month,day,18,0,0,TimeSpan.Zero);
        var midnight = new DateTimeOffset(2026,month,day,expectedUtcHour,0,0,TimeSpan.Zero);
        Assert.Equal(midnight.ToUnixTimeMilliseconds(),LiveTime.LocalDayStartMs(later.ToUnixTimeMilliseconds(),zone));
    }
}
