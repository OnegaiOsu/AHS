using AHS.Server.Playback;

namespace AHS.Tests.Server;

/// <summary>What playback knows of itself, moment by moment: which answers, Stops and crashes count, and which come too late.</summary>
public sealed class PlayStateTests
{
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly PlayState _state;

    public PlayStateTests() => _state = new PlayState(() => _now);

    private DateTime After(double seconds) => _now = _now.AddSeconds(seconds);

    /// <summary>The output is open in this host, and it is given what is made of this.</summary>
    private void Load(int host = 1, string made = "a", double seconds = 1)
    {
        _state.Opening();
        _state.Opened(48000, host);
        _state.Loading();
        After(seconds);
        _state.HasLoaded(made, "mix");
    }

    private void Play(int host = 1, double from = 0)
    {
        if (!_state.Has("a")) Load(host);
        Assert.True(_state.Started(from, host, _state.Stops));
    }

    private void Answer(bool playing, double position = 0, int rate = 48000, int host = 1, bool previewing = false, int? changes = null) =>
        _state.Answered(playing, previewing, position, rate, host, changes ?? _state.Changes);

    /// <summary>The host goes down, and is started and loaded again.</summary>
    private void CrashAndBack(int host, double load = 1)
    {
        Assert.True(_state.ComesBack());
        Load(host, seconds: load);
        Assert.True(_state.Started(_state.Position, host, _state.Stops));
    }

    /// <summary>The host goes down, and once more as it is loaded again.</summary>
    private void Fall(int host)
    {
        Assert.True(_state.ComesBack());
        _state.Opened(48000, host);
        _state.Loading();
        After(1);
        _state.HasNotLoaded("a", fell: true);
    }

    [Fact]
    public void A_status_asked_before_a_Play_or_a_Stop_says_nothing_about_what_is_heard_after_it()
    {
        int before = _state.Changes;
        Play(from: 5);
        Answer(playing: false, changes: before);
        Assert.True(_state.Playing);
        before = _state.Changes;
        Answer(playing: true, position: 7, changes: before);
        Assert.Equal(7, _state.Position);
        Play(from: 2);
        Answer(playing: true, position: 8, changes: before);
        Assert.Equal(2, _state.Position);                       // a crash now goes on from here
        Answer(playing: false);
        Assert.False(_state.Playing);                           // and this is the song's end
    }

    [Fact]
    public void Only_the_host_the_song_was_started_in_says_that_it_ended()
    {
        Play();
        Answer(playing: false, host: 2);
        Assert.True(_state.Playing);
        Assert.True(_state.PlaysElsewhere(2));
        Assert.False(_state.PlaysElsewhere(1));
        Answer(playing: false);
        Assert.False(_state.PlaysElsewhere(2));
    }

    [Fact]
    public void A_Stop_while_the_host_is_told_to_start_wins()
    {
        Load();
        int stops = _state.Stops;
        _state.Stop();
        Assert.False(_state.Started(0, 1, stops));
        Assert.False(_state.Playing);
        _state.StartedSample("s", stops);
        Assert.Equal((Heard.Nothing, null), _state.Now);
        _state.StartedSample("s", _state.Stops);
        Assert.Equal((Heard.Sample, "s"), _state.Now);
        Answer(playing: false, previewing: true);
        Assert.Equal((Heard.Sample, "s"), _state.Now);
        Answer(playing: false);
        Assert.Equal((Heard.Nothing, null), _state.Now);
    }

    [Fact]
    public void It_is_quiet_from_the_end_of_the_last_sound_on_and_never_while_one_is_on_its_way()
    {
        Assert.Null(_state.QuietFor);                           // the output was never open
        Load();
        Assert.Null(_state.QuietFor);
        _state.Quiet();                                         // it was loaded for nothing to be heard yet
        After(3);
        Assert.Equal(3, _state.QuietFor?.TotalSeconds);
        Play();
        _state.Quiet();
        After(30);
        Assert.Null(_state.QuietFor);
        Answer(playing: false);
        After(2);
        Assert.Equal(2, _state.QuietFor?.TotalSeconds);
        _state.StartedSample("long", _state.Stops);
        After(30);
        Assert.Null(_state.QuietFor);
        Answer(playing: false);
        Assert.Equal(0, _state.QuietFor?.TotalSeconds);
    }

    [Fact]
    public void What_the_host_has_goes_with_the_host_the_rate_and_a_render()
    {
        Load();
        Assert.True(_state.Has("a"));
        Assert.False(_state.Has("b"));
        Assert.True(_state.Opened(48000, 1));
        Assert.True(_state.Has("a"));
        Assert.False(_state.Opened(44100, 1));
        Assert.False(_state.Has("a"));
        Assert.Equal("", _state.Mix);
        Load(host: 2);
        Assert.False(_state.Opened(48000, 3));
        Assert.False(_state.Has("a"));
        Load(host: 3);
        _state.Render();
        Assert.False(_state.Has("a"));
        Answer(playing: true, position: 9, host: 3);            // the render's
        Assert.Equal(0, _state.Position);
        _state.Rendered();
        Assert.Equal(Held.Nothing, _state.Held);
    }

    /// <summary>The render may have had an engine of its own, and the output is still open then: it is let go as after a Stop.</summary>
    [Fact]
    public void After_a_render_the_output_counts_as_open_until_it_is_let_go()
    {
        Load();
        Answer(playing: false, rate: 44100);                    // it runs at another rate by itself
        After(60);
        _state.Render();
        _state.Rendered();
        Assert.True(_state.OutputOpen);
        Assert.Equal(0, _state.QuietFor?.TotalSeconds);
        After(21);
        Assert.Equal(21, _state.QuietFor?.TotalSeconds);
        _state.Released();
        Assert.False(_state.OutputOpen);
        _state.Render();
        _state.Rendered();
        Assert.False(_state.OutputOpen);
    }

    [Fact]
    public void Another_rate_while_it_loads_makes_what_is_loaded_useless()
    {
        _state.Opened(48000, 1);
        _state.Loading();
        Answer(playing: false, rate: 44100);
        _state.HasLoaded("a", "mix");
        Assert.Equal(Held.Moved, _state.Held);
        Assert.False(_state.Has("a"));
        // A status from before the output was opened anew is about the old rate.
        int before = _state.Changes;
        Load();
        Assert.False(_state.Opened(44100, 1));
        Answer(playing: false, rate: 48000, changes: before);
        Assert.Equal(Held.Nothing, _state.Held);
    }

    [Fact]
    public void What_could_not_be_loaded_is_tried_again_when_it_changed_or_after_a_while()
    {
        _state.Opened(48000, 1);
        _state.Loading();
        _state.HasNotLoaded("a", fell: false);
        Assert.True(_state.JustFailed("a"));
        Assert.False(_state.JustFailed("b"));
        After(3);
        Assert.False(_state.JustFailed("a"));
    }

    [Fact]
    public void The_fourth_crash_in_a_row_ends_it_and_a_minute_of_playing_on_starts_the_count_again()
    {
        Play();
        for (int host = 2; host <= 4; host++) CrashAndBack(host);
        Assert.False(_state.ComesBack());
        Assert.Equal(4, _state.GaveUpAfter);
        Assert.False(_state.Playing);
        _state.Stop();
        Assert.Equal(4, _state.GaveUpAfter);                    // still to be said
        _state.Afresh();
        Assert.Equal(0, _state.GaveUpAfter);
        Play(4);
        for (int host = 5; host <= 14; host++) { CrashAndBack(host); After(61); }
        Assert.Equal(0, _state.GaveUpAfter);
    }

    [Fact]
    public void The_time_it_takes_to_load_is_not_time_it_played_on()
    {
        Play();
        for (int host = 2; host <= 4; host++) { CrashAndBack(host, load: 100); After(5); }
        Assert.False(_state.ComesBack());
        Assert.Equal(4, _state.GaveUpAfter);
    }

    [Fact]
    public void After_a_second_fall_it_waits_for_word_of_the_cause()
    {
        Play();
        Fall(2);
        Assert.True(_state.FellAgain);
        _state.Told(_now.AddSeconds(-5));                       // of the crash before
        Assert.False(_state.ComesBack());
        Assert.True(_state.FellAgain);
        Assert.True(_state.WasLoading(_now));
        _state.LeftOne();
        Assert.False(_state.FellAgain);
        CrashAndBack(3);
        _state.Told(_now);                                      // nothing is waited for now
        Assert.True(_state.Playing);
        Assert.False(_state.WasLoading(_now));

        Fall(4);
        _state.Told(_now);
        Assert.Equal((false, 4), (_state.Playing, _state.GaveUpAfter));
    }

    [Fact]
    public void Without_a_word_playback_ends_after_a_while()
    {
        Play();
        Fall(2);
        After(9.9);
        Assert.False(_state.ComesBack());
        Assert.True(_state.FellAgain);
        After(0.1);
        Assert.False(_state.ComesBack());
        Assert.Equal((false, false, 2), (_state.FellAgain, _state.Playing, _state.GaveUpAfter));
    }

    [Fact]
    public void Stop_or_a_sample_ends_the_wait_too()
    {
        Play();
        Fall(2);
        _state.Stop();
        Assert.Equal((false, 0), (_state.FellAgain, _state.GaveUpAfter));
        _state.Afresh();
        Play(3);
        Fall(4);
        _state.StartedSample("s", _state.Stops);
        Assert.Equal((false, 0), (_state.FellAgain, _state.GaveUpAfter));
    }

    [Fact]
    public void Word_of_the_cause_may_come_before_the_load_is_seen_to_have_failed()
    {
        Play();
        Assert.True(_state.ComesBack());
        _state.Opened(48000, 2);
        _state.Loading();
        After(1);
        Assert.True(_state.WasLoading(_now));
        _state.LeftOne();
        _state.HasNotLoaded("a", fell: true);
        Assert.False(_state.FellAgain);                         // it goes on without that one
        Assert.True(_state.GoesWithout());
        Assert.False(_state.GoesWithout());                     // once for each load
        CrashAndBack(3);
        Assert.True(_state.Playing);
    }

    [Fact]
    public void A_fall_over_an_edit_while_it_plays_is_a_first_crash()
    {
        Play();
        CrashAndBack(2);
        _state.Loading();
        _state.HasNotLoaded("b", fell: true);
        Assert.False(_state.FellAgain);
        Assert.True(_state.ComesBack());
    }

    [Fact]
    public void A_crash_long_after_the_load_or_of_a_load_that_ended_well_is_not_the_loads()
    {
        Load();
        Assert.False(_state.WasLoading(_now));
        _state.Loading();
        After(1);
        _state.HasNotLoaded("a", fell: true);
        Assert.True(_state.WasLoading(_now.AddSeconds(3)));
        Assert.False(_state.WasLoading(_now.AddSeconds(3.1)));
        Assert.False(_state.WasLoading(_now.AddSeconds(-1.1)));
        _state.Loading();
        _state.HasNotLoaded("a", fell: false);
        Assert.False(_state.WasLoading(_now));
    }
}
