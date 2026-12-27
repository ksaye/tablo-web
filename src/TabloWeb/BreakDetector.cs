namespace TabloWeb;

/// <summary>
/// Is this channel in a commercial break? Judged from caption style alone: live television is
/// captioned as it is spoken (roll-up), commercials are captioned beforehand (pop-on). Measured on
/// network football: pop-on 1.5 s after the break began, roll-up 8 s after the game returned.
///
/// Films and most recorded shows are pop-on throughout, so nothing is claimed about a channel until
/// it has shown a steady run of live captions, and a "break" that never ends withdraws the claim.
/// </summary>
public sealed class BreakDetector
{
    public enum State { Unknown, Programme, Break }

    private static readonly TimeSpan LiveRun = TimeSpan.FromSeconds(20);
    private const int LiveLines = 8;
    private static readonly TimeSpan EnterHold = TimeSpan.FromSeconds(3);
    /// <summary>Plenty of commercials carry no captions at all, so silence counts too, but only a long
    /// one: over one football afternoon 6 s made 37 false calls (pauses of up to 14 s or so) against 18
    /// real breaks. At 15 s about 3 of the 37 are left, and no real break is lost.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);
    /// <summary>A gap this long starts the count of live lines over, while nothing is known yet.</summary>
    private static readonly TimeSpan RunGap = TimeSpan.FromSeconds(6);

    /// <summary>A network promo is captioned live-style too (one ran 10 s and passed for the game).</summary>
    private static readonly TimeSpan SteadyAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReturnWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan LongestBreak = TimeSpan.FromMinutes(6);

    private readonly Action<State, State, TimeSpan> _changed;
    private TimeSpan _since, _runStart, _popStart, _lastRoll, _heard;
    private int _run;
    private bool _pop;

    /// <param name="changed">(from, to, how long the old state lasted)</param>
    public BreakDetector(Action<State, State, TimeSpan> changed) => _changed = changed;

    public State Current { get; private set; }

    /// <summary>How long the live captions had been silent when the last break was called (for the log).</summary>
    public TimeSpan Quiet { get; private set; }

    /// <summary>In the programme, and for long enough that it is not just a promo inside a break.</summary>
    public bool Steady { get; private set; }

    /// <summary>Raised when a return from a break has proved steady.</summary>
    public Action? BecameSteady { get; set; }

    /// <summary>Live caption text went by.</summary>
    public void Heard(TimeSpan now)
    {
        _heard = now;
        if (Current == State.Programme && !Steady && now - _since >= SteadyAfter)
        {
            Steady = true;
            BecameSteady?.Invoke();
        }
    }

    /// <param name="live">true for a roll-up command, false for a pop-on one.</param>
    public void Style(bool live, TimeSpan now)
    {
        if (live)
        {
            _pop = false;
            if (_run == 0) _runStart = now;
            _run++;
            // Two lines close together, so one stray command does not end a break.
            if (Current == State.Break && _run >= 2 && now - _lastRoll < ReturnWindow) Set(State.Programme, now);
            else if (Current == State.Unknown && now - _lastRoll >= RunGap) { _run = 1; _runStart = now; }
            else if (Current == State.Unknown && _run >= LiveLines && now - _runStart >= LiveRun) Set(State.Programme, now);
            _lastRoll = now;
            Heard(now);
        }
        else
        {
            _run = 0;
            if (!_pop) { _pop = true; _popStart = now; }
        }
        Tick(now);
    }

    public void Tick(TimeSpan now)
    {
        if (Current == State.Programme
            && ((_pop && now - _popStart >= EnterHold) || now - _heard >= Silence))
        {
            _run = 0;
            Quiet = now - _heard;
            Set(State.Break, now);
        }
        else if (Current == State.Break && now - _since > LongestBreak) { _run = 0; Set(State.Unknown, now); }
    }

    private void Set(State next, TimeSpan now)
    {
        var (old, lasted) = (Current, now - _since);
        Current = next;
        // Out of Unknown it has already shown a 20 s run.
        Steady = next == State.Programme && old == State.Unknown;
        if (next == State.Programme) _heard = now;
        _since = now;
        _changed(old, next, lasted);
    }
}

/// <summary>
/// Where the enlarged pane should be. It leaves a channel that goes to a commercial for one that is
/// not in a break, and then stays there until that one goes to a commercial too: going back as soon as
/// the first one returned felt like bouncing.
/// </summary>
public sealed class BreakSwitcher(Action<int, string> move, int panes = 2) : IDisposable
{
    private readonly object _gate = new();
    private readonly BreakDetector.State[] _state = new BreakDetector.State[panes];
    private readonly bool[] _steady = [.. Enumerable.Repeat(true, panes)];
    private int _at = -1;
    private bool _armed;
    private Timer? _hold;

    /// <summary>Make no moves for a while. What the channels do meanwhile is still noted, and acted
    /// on when the time is up. Asking again starts the time over.</summary>
    public void Hold(TimeSpan time)
    {
        lock (_gate)
        {
            _hold?.Dispose();
            Timer? mine = null;
            mine = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_hold != mine) return;      // held again, or disposed, as this one ran out
                    _hold!.Dispose();
                    _hold = null;
                    Decide();
                }
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _hold = mine;
            mine.Change(time, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose() { lock (_gate) { _hold?.Dispose(); _hold = null; _at = -1; } }

    /// <param name="pane">The pane the viewer enlarged, or -1 for the even split (nothing moves).</param>
    public void Pick(int pane)
    {
        lock (_gate)
        {
            _at = pane;
            // Chosen mid-break: they want to be there. Wait for its next one.
            _armed = pane >= 0 && _state[pane] != BreakDetector.State.Break;
        }
    }

    /// <param name="steady">False for a return that might still be a promo: not enough to leave one
    /// commercial for.</param>
    public void Changed(int pane, BreakDetector.State state, bool steady = true)
    {
        lock (_gate)
        {
            _state[pane] = state;
            _steady[pane] = steady || state != BreakDetector.State.Programme;
            if (_at >= 0 && _state[_at] != BreakDetector.State.Break) _armed = true;
            if (_hold is null) Decide();
        }
    }

    private void Decide()
    {
        if (_at < 0 || !_armed || _state[_at] != BreakDetector.State.Break) return;
        // One known to be live first, then one nothing is known about; the next one along in a tie.
        var next = Enumerable.Range(1, panes - 1).Select(k => (_at + k) % panes)
            .Where(p => _state[p] != BreakDetector.State.Break && _steady[p])
            .OrderByDescending(p => _state[p] == BreakDetector.State.Programme)
            .Cast<int?>().FirstOrDefault();
        if (next is not { } to) return;     // all in a break: wait for whichever is back first
        _at = to;
        move(to, "the big one went to a commercial");
    }
}
