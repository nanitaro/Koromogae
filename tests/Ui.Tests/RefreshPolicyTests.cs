using Koromogae.Ui;
using Xunit;

namespace Ui.Tests;

/// <summary>画面の更新タイマーの周期: メーターを動かすのは再生中で画面が見えているときだけ。</summary>
public class RefreshPolicyTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, true, 80)]       // 再生中で見えている: メーターを動かす
    [InlineData(true, false, 500)]     // 再生中でもトレイ・最小化: メーターは見えない
    [InlineData(false, true, 500)]     // 停止中: メーターは動かない
    [InlineData(false, false, 500)]
    public void The_timer_runs_fast_only_while_playing_on_screen(bool running, bool visible, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), RefreshPolicy.Interval(running, visible));
        Assert.Equal(expectedMs == 80, RefreshPolicy.ShowsMeters(running, visible));
    }

    [Fact]
    public void The_status_is_updated_about_every_half_second_at_the_fast_rate()
    {
        // 80ms ごとのタイマーで、約 0.5 秒 (6 回) に 1 回
        var last = T0;
        var due = new List<int>();
        for (int tick = 1; tick <= 12; tick++)
        {
            var now = T0.AddMilliseconds(80 * tick);
            if (RefreshPolicy.StatusDue(last, now))
            {
                due.Add(tick);
                last = now;
            }
        }

        Assert.Equal(new[] { 6, 12 }, due);
    }

    [Fact]
    public void The_status_is_updated_on_every_tick_at_the_slow_rate_even_if_the_timer_fires_a_little_early()
    {
        Assert.True(RefreshPolicy.StatusDue(T0, T0.AddMilliseconds(500)));
        Assert.True(RefreshPolicy.StatusDue(T0, T0.AddMilliseconds(470)));    // タイマーのずれで少し早く来ても飛ばさない
        Assert.False(RefreshPolicy.StatusDue(T0, T0.AddMilliseconds(400)));
    }

    [Fact]
    public void The_first_tick_updates_the_status()
    {
        Assert.True(RefreshPolicy.StatusDue(default, T0));
    }
}
