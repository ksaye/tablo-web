using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TabloWeb;

/// <summary>
/// Closed captions for one multi-view pane, for drawing under it while it is the small one.
///
/// Broadcast captions are EIA-608 bytes in the MPEG-2 video's user data. The mosaic ffmpeg already
/// receives that video, so it hands a stream-copied second output to a loopback socket here — no
/// extra tuner, no extra traffic from the Tablo, no second decode. The text goes to a small file
/// that a drawtext filter in the same ffmpeg re-reads (see MosaicManager.BuildSpotlightFilter).
/// </summary>
public sealed class PaneCaptions : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Cea608Text _text = new();
    private readonly object _gate = new();
    private readonly Timer _idle;
    private bool _visible;
    private string _written = " ";
    private DateTime _lastChange = DateTime.UtcNow;

    public string TextFile { get; }
    public int Port { get; }

    /// <summary>Old words left on screen through a break or a dead feed are worse than none.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(12);

    /// <param name="breaks">Fed the caption style as it goes by; see BreakDetector.</param>
    public PaneCaptions(string textFile, BreakDetector? breaks = null)
    {
        if (breaks is not null)
        {
            _text.Style = live => breaks.Style(live, _clock.Elapsed);
            _text.LiveText = () => breaks.Heard(_clock.Elapsed);
        }
        TextFile = textFile;
        Replace(textFile, " ");       // drawtext refuses to start without it
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _idle = new Timer(_ => { lock (_gate) { Tick(breaks); Publish(); } }, null, 1000, 1000);
        _ = Task.Run(ReadAsync);
    }

    /// <summary>Captions show only while this pane is the small one.</summary>
    public bool Visible { set { lock (_gate) { _visible = value; Publish(); } } }

    private async Task ReadAsync()
    {
        var buf = new byte[1 << 16];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var stream = client.GetStream();
                var parser = new Mpeg2Captions((a, b) => _text.Feed(a, b));
                int n;
                while ((n = await stream.ReadAsync(buf, _cts.Token)) > 0)
                {
                    lock (_gate)
                    {
                        parser.Push(buf.AsSpan(0, n));
                        if (_text.TakeChanged()) { _lastChange = DateTime.UtcNow; Publish(); }
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch { /* the connection dropped; ffmpeg's fifo muxer reconnects */ }
        }
    }

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    private void Tick(BreakDetector? breaks)
    {
        try { breaks?.Tick(_clock.Elapsed); }
        catch { /* on a timer: see Publish */ }
    }

    private void Publish()
    {
        if (_cts.IsCancellationRequested) return;
        try
        {
            var text = _visible && DateTime.UtcNow - _lastChange < StaleAfter ? _text.Render() : "";
            if (text.Length == 0) text = " ";
            if (text == _written) return;
            Replace(TextFile, text);
            _written = text;
        }
        catch { /* session directory going away, say. This runs on a timer, where anything thrown
                   would end the whole service; captions are never worth that. */ }
    }

    /// <summary>
    /// drawtext may read at any moment and must never find the file missing, empty or half written:
    /// it treats that as fatal, and the picture would stop. On Linux a rename does it. Windows
    /// refuses to rename over a file that is open and briefly locks it while it does, so there the
    /// text is written in place, padded with spaces to a fixed size and never truncated.
    /// </summary>
    internal static void Replace(string file, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            var bytes = new byte[1024];
            Array.Fill(bytes, (byte)' ');
            var data = Encoding.UTF8.GetBytes(text);
            data.AsSpan(0, Math.Min(data.Length, bytes.Length)).CopyTo(bytes);
            using var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            f.Write(bytes);
            return;
        }
        File.WriteAllText(file + ".tmp", text);
        File.Move(file + ".tmp", file, overwrite: true);
    }

    public void Dispose()
    {
        lock (_gate) { if (_cts.IsCancellationRequested) return; _cts.Cancel(); }
        _idle.Dispose();
        _listener.Stop();
    }
}

/// <summary>Pulls the field-1 EIA-608 byte pairs out of an MPEG-2 elementary stream, in display
/// order (B-pictures arrive after the picture they are shown before).</summary>
public sealed class Mpeg2Captions(Action<byte, byte> onPair)
{
    private readonly List<byte> _unit = new(4096);
    private uint _window = 0xFFFFFFFF;
    private bool _collect;
    private List<(byte, byte)> _anchor = [];
    private List<(byte, byte)> _current = [];
    private int _anchorRef = -1;

    public void Push(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            _window = (_window << 8) | b;
            if ((_window & 0xFFFFFF00) == 0x00000100)
            {
                if (_collect) Unit();
                _unit.Clear();
                _unit.Add(b);
                _collect = b is 0x00 or 0xB2;      // picture header, user data; slices are skipped
            }
            else if (_collect)
            {
                if (_unit.Count < 4096) _unit.Add(b); else _collect = false;
            }
        }
    }

    private void Unit()
    {
        var u = _unit;
        if (u[0] == 0x00 && u.Count >= 3)
        {
            var tref = (u[1] << 2) | (u[2] >> 6);
            if (((u[2] >> 3) & 7) == 3) { _current = []; _isB = true; return; }
            _isB = false;
            if (tref == _anchorRef) { _current = _anchor; return; }   // second field, same picture
            Emit(_anchor);
            _anchor = _current = [];
            _anchorRef = tref;
        }
        else if (u[0] == 0xB2 && u.Count > 8 && u[1] == 'G' && u[2] == 'A' && u[3] == '9' && u[4] == '4'
                 && u[5] == 3 && (u[6] & 0x40) != 0)
        {
            var count = u[6] & 0x1F;
            for (var i = 0; i < count && 8 + i * 3 + 2 < u.Count; i++)
            {
                var o = 8 + i * 3;
                if ((u[o] & 7) == 4) _current.Add((u[o + 1], u[o + 2]));   // valid, field 1
            }
            if (_isB) { Emit(_current); _current = []; }
        }
    }

    private bool _isB;

    private void Emit(List<(byte, byte)> pairs)
    {
        foreach (var (a, b) in pairs) onPair((byte)(a & 0x7F), (byte)(b & 0x7F));
    }
}

/// <summary>
/// EIA-608 channel CC1 to plain wrapped text. Position, colour and the 32-column screen are
/// ignored: the words are re-wrapped for a narrow box. Live captions (roll-up) scroll; prepared
/// ones (pop-on) replace each other, as they do on a normal set.
/// </summary>
public sealed class Cea608Text(int columns = 23, int maxLines = 6)
{
    private enum Mode { None, RollUp, PopOn, PaintOn }

    private const string Special = "®°½¿™¢£♪à èâêîôû";
    private const string ExtA = "ÁÉÓÚÜü‘¡*'—©℠•“”ÀÂÇÈÊËëÎÏïÔÙùÛ«»";
    private const string ExtB = "ÃãÍÌìÒòÕõ{}\\^_|~ÄäÖöß¥¤|ÅåØø┌┐└┘";

    private Mode _mode;
    private bool _ours = true;
    private (byte, byte) _lastControl;
    private readonly StringBuilder _shown = new();
    private readonly StringBuilder _hidden = new();
    private bool _changed;

    /// <summary>Told of every caption-style command: true = live roll-up, false = prepared pop-on.</summary>
    public Action<bool>? Style { get; set; }

    /// <summary>Told whenever live caption text arrives.</summary>
    public Action? LiveText { get; set; }

    public bool TakeChanged() { var c = _changed; _changed = false; return c; }

    public void Feed(byte a, byte b)
    {
        if (a == 0 && b == 0) return;
        if (a is >= 0x10 and <= 0x1F)
        {
            // Control codes are sent twice; act on the first.
            if (_lastControl == (a, b)) { _lastControl = default; return; }
            _lastControl = (a, b);
            _ours = (a & 8) == 0;                   // CC1, not CC2
            if (_ours) Control(a, b);
            return;
        }
        _lastControl = default;
        if (a is > 0 and < 0x10 || !_ours) return;
        Put(Basic(a));
        Put(Basic(b));
    }

    private void Control(byte a, byte b)
    {
        if (b >= 0x40) { Space(); return; }         // cursor to a row: a word break
        switch (a)
        {
            case 0x11 when b is >= 0x30 and <= 0x3F: Put(Special[b - 0x30]); return;
            case 0x11: Space(); return;             // mid-row style change occupies a column
            // Extended characters follow a plain stand-in for older decoders, which they replace.
            case 0x12 when b >= 0x20: Back(); Put(ExtA[b - 0x20]); return;
            case 0x13 when b >= 0x20: Back(); Put(ExtB[b - 0x20]); return;
            case 0x14 or 0x15: break;
            default: return;
        }
        switch (b)
        {
            case 0x20: _mode = Mode.PopOn; Style?.Invoke(false); break;
            case 0x21: Back(); break;
            case 0x25 or 0x26 or 0x27:
                if (_mode != Mode.RollUp) { _shown.Clear(); _changed = true; }
                _mode = Mode.RollUp;
                Style?.Invoke(true);
                break;
            case 0x29: _mode = Mode.PaintOn; break;
            case 0x2A or 0x2B: _mode = Mode.None; break;     // text service, not captions
            case 0x2C:
                if (_mode != Mode.RollUp) { _shown.Clear(); _changed = true; }
                break;
            case 0x2D: Space(); break;
            case 0x2E: _hidden.Clear(); break;
            case 0x2F:
                _mode = Mode.PopOn;
                _shown.Clear().Append(_hidden);
                _hidden.Clear();
                _changed = true;
                break;
        }
    }

    private StringBuilder Target => _mode == Mode.PopOn ? _hidden : _shown;

    private void Put(char c)
    {
        if (c == '\0' || _mode == Mode.None) return;
        if (_mode == Mode.RollUp) LiveText?.Invoke();
        var t = Target;
        if (c == ' ') { Space(); return; }
        t.Append(c);
        // Drop whole old lines, never re-wrap: the text on screen must not reshuffle.
        if (t.Length > 4000) { var keep = Wrap(t.ToString(), columns).TakeLast(maxLines); t.Clear().AppendJoin('\n', keep); }
        if (_mode != Mode.PopOn) _changed = true;
    }

    private void Space()
    {
        var t = Target;
        if (_mode != Mode.None && t.Length > 0 && t[^1] is not (' ' or '\n')) t.Append(' ');
    }

    private void Back()
    {
        var t = Target;
        if (_mode != Mode.None && t.Length > 0) t.Length--;
    }

    private static char Basic(byte b) => b switch
    {
        < 0x20 => '\0',
        0x27 => '’', 0x2A => 'á', 0x5C => 'é', 0x5E => 'í', 0x5F => 'ó', 0x60 => 'ú',
        0x7B => 'ç', 0x7C => '÷', 0x7D => 'Ñ', 0x7E => 'ñ', 0x7F => '█',
        _ => (char)b
    };

    public string Render() => string.Join('\n', Wrap(_shown.ToString(), columns).TakeLast(maxLines));

    internal static List<string> Wrap(string text, int columns)
    {
        var lines = new List<string>();
        foreach (var part in text.Split('\n'))
        {
            var line = "";
            foreach (var raw in part.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var word = raw;
                // ">>" marks a new speaker; give it its own line, as a set does.
                if (word.StartsWith(">>") && line.Length > 0) { lines.Add(line); line = ""; }
                if (line.Length > 0 && line.Length + 1 + word.Length > columns) { lines.Add(line); line = ""; }
                while (word.Length > columns) { lines.Add(word[..columns]); word = word[columns..]; }
                line = line.Length == 0 ? word : line + " " + word;
            }
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }
}
