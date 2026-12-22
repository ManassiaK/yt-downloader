using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

public class LookUpPaceTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    readonly Clock _clock = new();

    static TimeSpan Seconds(double n) => TimeSpan.FromSeconds(n);
    LookUpPace Pace() => new(3, Seconds(10), _clock);

    [Fact]
    public void A_few_go_at_once_and_the_rest_one_after_the_other()
    {
        var pace = Pace();
        Assert.Equal([0, 0, 0, 10, 20], Enumerable.Range(0, 5).Select(_ => pace.Take().TotalSeconds));
        // When the last of those has gone, the next one waits as long again.
        _clock.Now += Seconds(20);
        Assert.Equal(Seconds(10), pace.Take());
    }

    [Fact]
    public void After_a_quiet_time_a_few_can_go_at_once_again_but_never_more()
    {
        var pace = Pace();
        for (int i = 0; i < 3; i++) pace.Take();
        _clock.Now += Seconds(20);
        Assert.Equal([0, 0, 10], Enumerable.Range(0, 3).Select(_ => pace.Take().TotalSeconds));
        _clock.Now += TimeSpan.FromDays(1);
        Assert.Equal([0, 0, 0, 10], Enumerable.Range(0, 4).Select(_ => pace.Take().TotalSeconds));
    }

    [Fact]
    public void A_turn_that_was_waited_for_in_vain_is_the_next_ones()
    {
        var pace = Pace();
        for (int i = 0; i < 3; i++) pace.Take();
        Assert.Equal(Seconds(10), pace.Take());
        pace.GiveBack();
        Assert.Equal(Seconds(10), pace.Take());
    }

    [Fact]
    public void What_does_not_wait_leaves_less_to_go_at_once_but_makes_nothing_wait_longer()
    {
        var pace = Pace();
        pace.Count();
        Assert.Equal([0, 0], Enumerable.Range(0, 2).Select(_ => pace.Take().TotalSeconds));
        for (int i = 0; i < 20; i++) pace.Count();
        Assert.Equal(Seconds(10), pace.Take());
    }

    [Fact]
    public void In_an_hour_YouTube_is_asked_less_often_than_it_allows()
    {
        var (pace, start, asked) = (new LookUpPace(6, Seconds(14), _clock), _clock.Now, 0);
        while (_clock.Now - start < TimeSpan.FromHours(1))
        {
            _clock.Now += pace.Take();
            asked++;
        }
        Assert.InRange(asked, 250, 270);
    }
}
