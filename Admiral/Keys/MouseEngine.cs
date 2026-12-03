namespace Admiral;

/// <summary>
/// Plays the SCIMITAR's own button actions from the PC while the mouse is in software mode over its cable.
/// SignalRGB puts it there (wired only: it leaves the mouse alone on the wireless receiver), and then the mouse stops
/// running its stored actions: the side keys, the button behind the wheel and the one underneath only report their
/// state to the computer (usage page 0xFF42, usage 2: <c>00 02</c> + a bitmap by button number) and Windows gets
/// nothing. This reads that report, the same way <see cref="KeyEngine"/> does for the keyboard, and plays what the mouse
/// has stored for the button. Left, right and wheel click still reach Windows on their own and are never touched.
/// In self-operated mode (and over the receiver) the mouse plays its actions itself and the engine does nothing.
/// </summary>
internal sealed class MouseEngine : IDisposable
{
    private const byte StateReport = 0x02;
    /// <summary>Buttons below this (left, right, wheel click) always reach Windows themselves.</summary>
    private const byte FirstPlayed = 3;
    private const int ButtonCount = 17;
    private static readonly TimeSpan ModePoll = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _run;
    private volatile bool _reload = true;
    private bool _softwareMode;
    private Dictionary<byte, KeyAction> _actions = [];
    private bool[] _down = new bool[ButtonCount];
    private readonly Dictionary<byte, KeyEngine.Held> _held = [];

    /// <summary>True while the mouse is in software mode and the engine is playing its buttons.</summary>
    public bool Active { get; private set; }
    public string Status { get; private set; } = "Starting";
    public event Action? StatusChanged;
    public Action<string>? Log { get; set; }
    public bool Running => _run is { IsCompleted: false };

    /// <summary>Log every button press and what was sent (for testing).</summary>
    public bool Verbose { get; set; }

    /// <summary>Play the mouse's buttons in software mode.</summary>
    public bool PlayButtons { get; set; } = true;

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        _run = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_run != null) try { await _run; } catch { /* stopping */ }
        ReleaseAll();
        SetStatus("Off", false);
    }

    /// <summary>Re-read the mouse's actions (after DeckMapper wrote new ones).</summary>
    public void Reload() => _reload = true;

    private void SetStatus(string s, bool active)
    {
        if (s == Status && active == Active) return;
        Status = s;
        Active = active;
        Log?.Invoke("mouse: " + s);
        StatusChanged?.Invoke();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SessionAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) when (e is BragiException or IOException or InvalidOperationException or ObjectDisposedException)
            {
                Log?.Invoke("mouse engine: " + e.Message);
            }
            ReleaseAll();
            _softwareMode = false;
            if (ct.IsCancellationRequested) break;
            SetStatus("Not on its cable: it plays its own buttons", false);
            try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task SessionAsync(CancellationToken ct)
    {
        using var mouse = MouseBragi.Open() ?? throw new IOException("mouse not found");
        using var notify = HidDevice.Open(Bragi.Vid, MouseBragi.PidScimitarSE, MouseBragi.UsagePage, MouseBragi.NotifyUsage)
            ?? throw new IOException("mouse notification channel not found");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = ReadReportsAsync(notify, linked.Token);
        try
        {
            while (!ct.IsCancellationRequested && !reader.IsCompleted)
            {
                // Null = no believable answer this time (SignalRGB's replies got in the way): keep what we had.
                if (await mouse.GetModeAsync() is { } mode)
                {
                    bool software = mode == MouseBragi.ModeHostControlled;
                    if (software && (_reload || !_softwareMode))
                    {
                        await LoadAsync(mouse);
                        _reload = false;
                    }
                    lock (_gate)
                    {
                        if (!software && _softwareMode) ReleaseAllLocked();
                        _softwareMode = software;
                    }
                    if (!software) SetStatus("The mouse plays its own buttons", false);
                    else SetStatus(PlayButtons
                        ? $"Software mode (SignalRGB?): Admiral is playing {_actions.Count} button(s)"
                        : "Software mode (SignalRGB?): mouse buttons are off in Admiral", PlayButtons);
                }
                await Task.WhenAny(reader, Task.Delay(ModePoll, ct));
            }
        }
        finally
        {
            linked.Cancel();
            try { await reader; } catch { /* closing */ }
        }
        if (reader.IsFaulted) throw reader.Exception!.InnerException ?? reader.Exception;
    }

    private async Task LoadAsync(MouseBragi mouse)
    {
        var (buttons, profile) = await MouseStore.LoadAsync(mouse);
        // Only what can be played from the PC: built-in functions (like button 4's) and Web Hub text stay the mouse's job.
        var actions = buttons.Where(b => b.Id >= FirstPlayed && b.Id < ButtonCount
            && b.Action.Kind is ActionKind.Key or ActionKind.Media or ActionKind.Mouse or ActionKind.Macro).ToDictionary(b => b.Id, b => b.Action);
        lock (_gate) _actions = actions;
        Log?.Invoke($"mouse: loaded profile \"{profile}\": " +
            string.Join(", ", actions.OrderBy(a => a.Key).Select(a => $"{a.Key}={a.Value.Describe()}")));
    }

    private async Task ReadReportsAsync(HidDevice notify, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] r;
            try { r = await notify.ReadAsync(ct); }
            catch (OperationCanceledException) { return; }
            // [0, 2, bitmap...]: bit n of the bitmap = button n is down.
            if (r.Length < 5 || r[1] != StateReport) continue;
            var now = new bool[ButtonCount];
            for (int id = 0; id < ButtonCount; id++) now[id] = (r[2 + id / 8] & (1 << (id % 8))) != 0;
            lock (_gate)
            {
                bool play = _softwareMode && PlayButtons;
                for (byte id = FirstPlayed; id < ButtonCount; id++)
                {
                    if (now[id] == _down[id]) continue;
                    if (!now[id]) { if (_held.Remove(id, out var h)) KeyEngine.End(h); }
                    else if (play && _actions.TryGetValue(id, out var action) && KeyEngine.Begin(action) is { } held) _held[id] = held;
                    if (Verbose)
                        Log?.Invoke($"mouse: button {id} {(now[id] ? "down" : "up")}" + (!play ? " (not playing)"
                            : _actions.TryGetValue(id, out var a) ? $" -> {a.Describe()}, SendInput={InputSender.LastResult} err={InputSender.LastError}" : " (no action)"));
                }
                _down = now;
            }
        }
    }

    private void ReleaseAll() { lock (_gate) ReleaseAllLocked(); }

    private void ReleaseAllLocked()
    {
        foreach (var h in _held.Values) KeyEngine.End(h);
        _held.Clear();
        _down = new bool[ButtonCount];
    }

    public void Dispose()
    {
        _cts?.Cancel();
        ReleaseAll();
    }
}
