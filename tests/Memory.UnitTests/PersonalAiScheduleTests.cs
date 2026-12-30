using Memory.Application;

namespace Memory.UnitTests;

public sealed class PersonalAiScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 31, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Monthly_skips_missing_dates_and_excludes_the_current_slot()
    {
        var s = new PersonalAiSettings { Time = "09:00", Frequency = "Monthly", Days = [31] };
        var next = PersonalAiSchedule.Next(s, Start);
        Assert.Equal(new[] { 3, 5, 7 }, next.Select(x => x.Month));
        Assert.All(next, x => Assert.Equal(1, x.Hour));
    }

    [Fact]
    public void Custom_uses_local_weekdays_and_preserves_trigger_minutes()
    {
        var s = new PersonalAiSettings { Frequency = "Custom", Days = [0, 2], Time = "00:12" };
        Assert.Equal(Start.AddHours(15).AddMinutes(12), PersonalAiSchedule.Next(s, Start)[0]);
        Assert.Throws<PersonalAiException>(() => PersonalAiSchedule.Next(s with { Days = [7] }, Start));
        Assert.Throws<PersonalAiException>(() => PersonalAiSchedule.Next(s with { Projects = ["sHaRed"] }, Start));
        Assert.Throws<PersonalAiException>(() => PersonalAiSchedule.Next(s with { Projects = ["*"] }, Start));
        Assert.Throws<PersonalAiException>(() => PersonalAiSchedule.Next(s with { TimeZone = "No/SuchZone" }, Start));
    }

    [Fact]
    public void Dst_skips_missing_minutes_and_only_fires_once_when_clock_repeats()
    {
        var s = new PersonalAiSettings { TimeZone = "America/New_York", Time = "02:30" };
        var spring = new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(spring.AddHours(7), PersonalAiSchedule.Next(s, spring)[0]);
        var fall = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        s.Time = "01:30";
        var first = PersonalAiSchedule.Next(s, fall)[0];
        Assert.Equal(fall.AddMinutes(330), first);
        Assert.Equal(first.AddHours(25), PersonalAiSchedule.Next(s, first)[0]);
    }

    [Fact]
    public void Unknown_price_blocks_spending_caps_and_limits_are_inclusive()
    {
        var s = new PersonalAiSettings { RunUsd = 1, MonthUsd = 10 };
        Assert.False(PersonalAiSchedule.CanReserve(s, new(10, null), 0, 0, 0, 0));
        Assert.False(PersonalAiSchedule.CanReserve(s, new(10, 1), 0, 0, 0, null));
        Assert.True(PersonalAiSchedule.CanReserve(s, new(10, 1), 0, 0, 0, 9));
        Assert.False(PersonalAiSchedule.CanReserve(s, new(10, 1), 0, 0, 0, 9.01m));
        Assert.False(PersonalAiSchedule.CanReserve(s, new(10, 1), s.RunTokens - 9, 0, 0, 0));
    }
}
