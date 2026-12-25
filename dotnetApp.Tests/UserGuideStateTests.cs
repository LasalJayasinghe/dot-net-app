using dotnetApp.Domain.Entities;

namespace dotnetApp.Tests;

/// <summary>When the welcome guide opens by itself, and what each way of leaving it does.</summary>
public class UserGuideStateTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_new_user_sees_the_guide()
    {
        var state = new UserGuideState { UserId = "u1" };
        Assert.True(state.ShouldShow);
        Assert.Equal(UserGuideState.StatusNew, state.Status);
    }

    [Fact]
    public void Show_later_keeps_it_coming_back()
    {
        var state = new UserGuideState { UserId = "u1" };
        state.Record(UserGuideState.StatusLater, Now);
        Assert.True(state.ShouldShow);
        Assert.True(state.ShowOnStart);
    }

    [Theory]
    [InlineData(UserGuideState.StatusCompleted)]
    [InlineData(UserGuideState.StatusSkipped)]
    public void Completing_or_skipping_stops_it_and_turns_the_preference_off(string status)
    {
        var state = new UserGuideState { UserId = "u1" };
        state.Record(status, Now);
        Assert.False(state.ShouldShow);
        Assert.False(state.ShowOnStart);
        Assert.Equal(status, state.Status);
    }

    [Fact]
    public void Completing_records_when()
    {
        var state = new UserGuideState { UserId = "u1" };
        state.Record(UserGuideState.StatusCompleted, Now);
        Assert.Equal(Now, state.CompletedAt);
    }

    [Fact]
    public void Turning_the_preference_off_stops_it_even_if_never_seen()
    {
        var state = new UserGuideState { UserId = "u1" };
        state.SetShowOnStart(false, Now);
        Assert.False(state.ShouldShow);
    }

    [Fact]
    public void Turning_it_back_on_after_finishing_shows_it_next_visit_and_keeps_the_completion_date()
    {
        var state = new UserGuideState { UserId = "u1" };
        state.Record(UserGuideState.StatusCompleted, Now);
        state.SetShowOnStart(true, Now.AddDays(1));
        Assert.True(state.ShouldShow);
        Assert.Equal(UserGuideState.StatusNew, state.Status);
        Assert.Equal(Now, state.CompletedAt);
    }

    [Fact]
    public void Show_later_from_a_replay_turns_the_preference_back_on()
    {
        var state = new UserGuideState { UserId = "u1" };
        state.Record(UserGuideState.StatusSkipped, Now);
        state.Record(UserGuideState.StatusLater, Now);
        Assert.True(state.ShouldShow);
    }

    [Fact]
    public void An_unknown_status_is_refused()
    {
        var state = new UserGuideState { UserId = "u1" };
        Assert.Throws<ArgumentOutOfRangeException>(() => state.Record("new", Now));
    }
}
