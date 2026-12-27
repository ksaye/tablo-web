using System.Diagnostics;
using System.Text;
using TabloWeb.Services;

namespace TabloWeb;

/// <summary>
/// Multi-view: several live channels tiled into ONE video stream, server-side.
///
/// Compositing here rather than in the client is deliberate. Four &lt;video&gt; elements playing
/// four transcodes means four decoders, four network streams and four sets of clock drift, and a
/// TV-stick browser cannot do it at all. Instead a single ffmpeg pulls 2-4 Tablo live playlists,
/// lays them out on a 1080p canvas with <c>overlay</c>, and emits one H.264 HLS stream that
/// carries every pane's audio as a separate selectable rendition. The client plays that one
/// stream through the same path live TV already uses, and switches audio track to move the sound
/// between panes — which costs nothing, because no re-encode is involved.
///
/// One session at a time: there is one couch. Starting a mosaic stops the previous one and any
/// plain live <see cref="StreamManager"/> session, because a mosaic wants all the tuners.
/// Tuning is "always allow, never yield": a recording already holding a tuner just means that
/// pane fails to lock and shows black.
/// </summary>
public sealed class MosaicManager : IDisposable
{
    private const string TabloUserAgent = "Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)";

    /// <summary>Canvas the panes are laid out on. Each 2×2 pane is then 960×540, a downscale from
    /// 720p60/1080i broadcast.</summary>
    private const int CanvasW = 1920, CanvasH = 1080;

    /// <summary>Output frame rate. Every pane is resampled to it, so the mixed 60p/30i sources
    /// share one timeline — without that the overlay chain runs at whichever input arrives.</summary>
    private const int Fps = 30;

    /// <summary>Segment length. 2s rather than the 4s live TV uses, because the "which pane has
    /// the sound" marker is burned into the video (see <see cref="SetAudioBox"/>) and therefore
    /// lags the instant client-side audio switch by however far behind live the player is.</summary>
    private const int SegmentSeconds = 2;

    /// <summary>Drop the mosaic when nobody has fetched a segment for this long — that frees the
    /// tuners. Same reasoning as StreamManager.IdleTimeout.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(90);

    private readonly TabloSession _tablo;
    private readonly StreamManager _streams;
    private readonly ILogger<MosaicManager> _log;
    private readonly string _root;
    private readonly Timer _reaper;
    private readonly SemaphoreSlim _startGate = new(1, 1);

    private MosaicSession? _current;

    public MosaicManager(TabloSession tablo, StreamManager streams, ILogger<MosaicManager> log, IHostEnvironment env)
    {
        _tablo = tablo;
        _streams = streams;
        _log = log;
        // Absolute, because ffmpeg is started inside the session folder (see StartFfmpeg).
        _root = Path.GetFullPath(Environment.GetEnvironmentVariable("TABLOWEB_MOSAIC_DIR")
                ?? Path.Combine(env.ContentRootPath, "mosaic"));
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) { _log.LogWarning("Could not clear {Root}: {Message}", _root, ex.Message); }
        Directory.CreateDirectory(_root);

        _reaper = new Timer(_ => Reap(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public MosaicSession? Current => _current is { Alive: true } s ? s : null;

    public MosaicSession? Get(string id) => _current is { } s && s.Id == id ? s : null;

    // ------------------------------------------------------------------ start

    /// <summary>Start (or replace) the mosaic. Pane order follows <paramref name="channelPaths"/>.</summary>
    public async Task<MosaicSession> StartAsync(
        IReadOnlyList<string> channelPaths, MosaicLayout layout, bool remote, CancellationToken ct)
    {
        if (channelPaths.Count is < 2 or > 4)
            throw new ArgumentException("Multi-view needs between 2 and 4 channels.");

        _streams.EnsureFfmpeg();
        await _startGate.WaitAsync(ct);
        try
        {
            StopInternal();

            // A mosaic wants every tuner; a plain live web session would just lose the race for
            // one. Recordings are left alone on purpose (see the class summary).
            foreach (var live in _streams.Sessions.Where(s => s.Live).ToList())
            {
                _log.LogInformation("Stopping live stream {Id} to free a tuner for the mosaic", live.Id);
                _streams.Stop(live.Id);
            }

            // Resolve each channel to a playlist URL. Antenna paths tune a physical tuner here;
            // FAST paths return a CDN URL and tune nothing. One failing to tune is not fatal —
            // that pane shows black and the rest still play.
            var sources = new List<string>();
            var labels = new List<string>();
            foreach (var path in channelPaths)
            {
                try
                {
                    var watch = await _tablo.WithRetryAsync(c => c.WatchAsync(path, ct), ct);
                    if (string.IsNullOrWhiteSpace(watch?.PlaylistUrl))
                        throw new InvalidOperationException("no playlist");
                    sources.Add(watch!.PlaylistUrl!);
                    labels.Add(path);
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Mosaic pane {Path} would not tune ({Message}); skipping it", path, ex.Message);
                }
            }

            if (sources.Count < 2)
                throw new InvalidOperationException(
                    "Fewer than two of the chosen channels would tune. The others from the same "
                    + "transmitter are probably failing too — that is reception at the antenna.");

            // Spotlight is for two or three panes; four is the ordinary grid.
            if (sources.Count > 3) layout = MosaicLayout.Grid;
            if (layout == MosaicLayout.Spotlight) _font ??= FindFont();

        start:
            var session = new MosaicSession
            {
                Layout = layout,
                Id = Guid.NewGuid().ToString("n")[..12],
                Dir = Path.Combine(_root, Guid.NewGuid().ToString("n")[..12]),
                Channels = labels,
                Remote = remote
            };
            Directory.CreateDirectory(session.Dir);

            StartFfmpeg(session, sources);
            _current = session;
            if (session.Titles is not null) _ = KeepTitlesAsync(session);

            try
            {
                await WaitForMasterAsync(session, ct);
            }
            catch (InvalidOperationException ex) when (layout == MosaicLayout.Spotlight)
            {
                // Spotlight leans on more of ffmpeg than the grid does; an odd build still gets a grid.
                _log.LogWarning("Multi-view would not start with resizable panes ({Message}); using the grid", ex.Message);
                StopInternal();
                layout = MosaicLayout.Grid;
                goto start;
            }
            catch
            {
                StopInternal();
                throw;
            }

            _log.LogInformation("Mosaic {Id} started: {Count} panes, {Layout} ({Where})",
                session.Id, sources.Count, layout, remote ? "off-network" : "local");
            return session;
        }
        finally { _startGate.Release(); }
    }

    // Commercial breaks. The sound is switched by the page, so a move is only posted here
    // (session.Move); the page polls for it, switches the sound, and asks for the resize the same
    // way a button press does.

    private BreakDetector? WatchBreaks(MosaicSession session, int pane)
    {
        if (Environment.GetEnvironmentVariable("TABLOWEB_BREAK_SWITCH") is "0") return null;
        session.Switcher ??= new BreakSwitcher((to, why) =>
        {
            session.Move = new MosaicMove((session.Move?.Seq ?? 0) + 1, to);
            _log.LogInformation("Breaks {Id}: moving to pane {Pane} ({Channel}) - {Why}",
                session.Id, to + 1, session.Channels[to], why);
        }, session.Channels.Count);
        BreakDetector? detector = null;
        detector = new BreakDetector((from, to, lasted) =>
        {
            _log.LogInformation("Breaks {Id}: pane {Pane} ({Channel}) {From} -> {To} after {Secs:F0}s{Quiet}",
                session.Id, pane + 1, session.Channels[pane], from, to, lasted.TotalSeconds,
                to == BreakDetector.State.Break ? $" (last live caption {detector!.Quiet.TotalSeconds:F0}s ago)" : "");
            session.Switcher.Changed(pane, to, detector!.Steady);
        });
        detector.BecameSteady = () => session.Switcher.Changed(pane, BreakDetector.State.Programme);
        return detector;
    }

    /// <summary>
    /// The drawtext font option that works with this ffmpeg, or "" when none does: a build without
    /// drawtext, or a machine with no fonts. Then multi-view simply has no titles or captions.
    /// Windows builds of ffmpeg cannot look fonts up by name, so there the file is copied next to
    /// the text files, which also avoids escaping a drive letter inside a filter.
    /// </summary>
    private string FindFont()
    {
        var dir = Path.Combine(_root, "fonttest");
        try
        {
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows() && WindowsFont is { } ttf) File.Copy(ttf, Path.Combine(dir, "font.ttf"), true);
            File.WriteAllText(Path.Combine(dir, "t.txt"), "Test");
            var font = OperatingSystem.IsWindows() ? "fontfile=font.ttf" : "font='DejaVu Sans Condensed'";
            var psi = new ProcessStartInfo(FfmpegFullPath)
            { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardError = true };
            foreach (var a in new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=320x180:d=0.1",
                         "-vf", $"drawtext=textfile=t.txt:reload=1:expansion=none:{font}", "-f", "null", "-" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var error = p.StandardError.ReadToEndAsync();
            if (p.WaitForExit(20_000) && p.ExitCode == 0) return font;
            if (!p.HasExited) p.Kill();
            _log.LogWarning("Multi-view will have no titles or captions: ffmpeg could not draw text ({Error})",
                error.Result.Trim());
        }
        catch (Exception ex) { _log.LogWarning("Multi-view will have no titles or captions: {Message}", ex.Message); }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* cleared at the next start */ } }
        return "";
    }

    private string? _font;

    private static string? WindowsFont =>
        new[] { "arial.ttf", "segoeui.ttf", "tahoma.ttf" }
            .Select(f => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), f))
            .FirstOrDefault(File.Exists);

    /// <summary>A path given relative to our own folder would not be found from the session's.</summary>
    private string FfmpegFullPath =>
        File.Exists(_streams.FfmpegPath) ? Path.GetFullPath(_streams.FfmpegPath) : _streams.FfmpegPath;

    /// <summary>Titles from the guide (held in memory, so this asks nothing of the Tablo), looked
    /// at often enough that the next show's name is up soon after it starts.</summary>
    private async Task KeepTitlesAsync(MosaicSession session)
    {
        while (_current == session)
        {
            try
            {
                if (_tablo.GuideReady)
                    session.Titles!.Update(session.Channels, await _tablo.GuideAsync(), DateTime.UtcNow);
            }
            catch (Exception ex) { _log.LogDebug("Mosaic titles: {Message}", ex.Message); }
            await Task.Delay(TimeSpan.FromSeconds(20));
        }
    }

    private void StartFfmpeg(MosaicSession session, IReadOnlyList<string> sources)
    {
        var encoder = _streams.Encoder;
        var quality = session.Remote ? StreamManager.RemoteQuality : StreamManager.LocalQuality;

        // NOT -nostdin: the "active audio" yellow box is a single drawbox filter repositioned at
        // runtime by writing `c` commands to ffmpeg's stdin (see SetAudioBox) — no restart, no
        // extra library. ffmpeg only reads stdin when -nostdin is absent.
        // ffmpeg 7 and later look at stdin only once per stats period, half a second by default, and
        // enlarging a pane takes up to nine commands. Nothing is printed at this log level.
        var args = new List<string>
            { "-hide_banner", "-loglevel", "warning", "-stats_period", "0.05", "-fflags", "+genpts" };

        // VA-API needs its render node opened before the inputs. Decoding stays in software for
        // the same reason live TV does it that way: broadcast MPEG-2 off an aerial is ragged, and
        // the software decoder is the forgiving one.
        if (encoder == VideoEncoder.Vaapi)
            args.AddRange(["-vaapi_device", _streams.VaapiDevice]);

        // `-lowres` decodes MPEG-2 at half (1) or quarter (2) linear resolution — much cheaper,
        // but it visibly softens the picture on a big TV, so it is OFF by default. Full-res
        // decode holds realtime on a modest box (measured ~1.0x with 3-4 panes);
        // TABLOWEB_MOSAIC_LOWRES=1 is the escape hatch if a loaded machine starts buffering.
        // MPEG-2 only — the H.264 decoder a FAST channel needs has no -lowres.
        var lowres = Environment.GetEnvironmentVariable("TABLOWEB_MOSAIC_LOWRES") is { Length: > 0 } lr
                     && int.TryParse(lr, out var lrv) ? Math.Clamp(lrv, 0, 2) : 0;

        for (var i = 0; i < sources.Count; i++)
        {
            var isFast = i < session.Channels.Count && TabloClient.IsFast(session.Channels[i]);
            // Open each pane at the live edge rather than ffmpeg's default of three segments back:
            // fetching those three, per pane, was most of the wait before a multi-view appeared,
            // and it left the picture further behind live than it needed to be.
            //
            // The analysis budget is deliberately left alone. Capping it (1s/1MB) looked like a
            // further second or two saved, but broadcast MPEG-2 then did not always get recognised
            // in time and those panes composited as black rectangles — a faster multi-view of
            // nothing.
            args.AddRange(["-user_agent", TabloUserAgent, "-thread_queue_size", "1024",
                "-live_start_index", "-1"]);
            // Free streaming CDNs serve ad segments with extension-less URLs; see ExtensionPickyOption.
            if (isFast && _streams.ExtensionPickyOption) args.AddRange(["-extension_picky", "0"]);
            if (lowres > 0 && !isFast) args.AddRange(["-lowres", lowres.ToString()]);
            // A Tablo playlist is HTTP; a FAST CDN URL is too. Both take the same options.
            args.AddRange(["-i", sources[i]]);
        }

        var rects = Rects(sources.Count);
        session.Rects = rects;
        session.BoxThickness = int.TryParse(
            Environment.GetEnvironmentVariable("TABLOWEB_MOSAIC_BOX_THICKNESS"), out var bt) ? bt : 8;

        // Deinterlace, always. Skipping it when -lowres is on (an earlier idea, on the theory that
        // a half-res decode hides the combing) left visible motion judder on the 1080i channels
        // once it was on a real television rather than a phone. yadif's `deint=1` only touches
        // frames flagged interlaced, so the 720p60 channels pass through untouched.
        var deinterlace = Environment.GetEnvironmentVariable("TABLOWEB_MOSAIC_DEINT") is not "0";
        var vaapi = encoder == VideoEncoder.Vaapi;
        var font = _font is { Length: > 0 } f ? f : null;
        if (session.Layout == MosaicLayout.Spotlight)
        {
            // Antenna channels only: a FAST channel is H.264 from a CDN, with its captions (if any)
            // somewhere else entirely.
            session.Captions = [.. Enumerable.Range(0, sources.Count).Select(i =>
                TabloClient.IsFast(session.Channels[i])
                    ? null : new PaneCaptions(Path.Combine(session.Dir, $"cc{i}.txt"), WatchBreaks(session, i)))];
            session.Titles = new PaneTitles(session.Dir, sources.Count);
            if (font == "fontfile=font.ttf") File.Copy(WindowsFont!, Path.Combine(session.Dir, "font.ttf"), true);
        }
        args.AddRange(["-filter_complex",
            session.Layout != MosaicLayout.Spotlight ? BuildFilter(rects, deinterlace, session.BoxThickness, vaapi)
            : sources.Count == 3 ? BuildSpotlight3Filter(deinterlace, session.BoxThickness, font, vaapi)
            : BuildSpotlightFilter(deinterlace, session.BoxThickness,
                [.. session.Captions.Select(c => Path.GetFileName(c?.TextFile))], font, vaapi)]);

        args.AddRange(["-map", "[v]"]);
        for (var i = 0; i < sources.Count; i++)
        {
            // '?' — a pane that tuned but has no audio stream must not fail the whole mux.
            args.AddRange(["-map", $"{i}:a:0?"]);
        }

        // Shorter GOP than the single-stream profile so the segments can be 2s, which halves how
        // far the yellow active-audio box lags a pane change.
        args.AddRange(StreamManager.VideoEncoderArgs(encoder, quality, gopSize: Fps * SegmentSeconds));
        args.AddRange(["-r", Fps.ToString()]);
        // VA-API is encoding from surfaces already in GPU memory; pinning a pixel format would
        // drag them back out again.
        if (encoder != VideoEncoder.Vaapi) args.AddRange(["-pix_fmt", "yuv420p"]);
        args.AddRange(["-c:a", "aac", "-ac", "2", "-b:a", "128k"]);

        // One video variant, each pane's audio as an alternative rendition in the same group.
        // No name: — that would be substituted for %v and give the playlists odd filenames; the
        // client labels the panes from the channel list anyway. ffmpeg then names them by index:
        // index-0.m3u8 is the video, index-1..N.m3u8 the audio.
        var streamMap = new StringBuilder("v:0,agroup:aud");
        for (var i = 0; i < sources.Count; i++)
            streamMap.Append($" a:{i},agroup:aud{(i == 0 ? ",default:yes" : "")}");

        args.AddRange([
            "-f", "hls", "-hls_time", SegmentSeconds.ToString(), "-hls_segment_type", "mpegts",
            // 20 short segments still gives a 40s window, so a brief dip below realtime does not
            // starve the player at the live edge.
            "-hls_list_size", "20", "-hls_delete_threshold", "12",
            "-hls_flags", "delete_segments+independent_segments+omit_endlist+temp_file",
            "-master_pl_name", "master.m3u8",
            "-var_stream_map", streamMap.ToString(),
            "-hls_segment_filename", Path.Combine(session.Dir, "index-%v-s%05d.ts"),
            Path.Combine(session.Dir, "index-%v.m3u8")
        ]);

        for (var i = 0; i < session.Captions.Length; i++)
        {
            if (session.Captions[i] is not { } cc) continue;
            // Through the fifo muxer so trouble on the caption side can never stall or stop the
            // picture: packets are dropped and the socket is retried instead.
            args.AddRange([
                "-map", $"{i}:v:0", "-c:v", "copy", "-f", "fifo", "-fifo_format", "mpeg2video",
                "-drop_pkts_on_overflow", "1", "-attempt_recovery", "1", "-recover_any_error", "1",
                "-recovery_wait_time", "1", $"tcp://127.0.0.1:{cc.Port}"
            ]);
        }

        var psi = new ProcessStartInfo(FfmpegFullPath)
        {
            WorkingDirectory = session.Dir,   // the filters name their text files relative to it
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,   // used to reposition the active-audio box at runtime
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _streams.PrepareGpu(psi);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new StringBuilder();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stderr)
            {
                stderr.AppendLine(e.Data);
                if (stderr.Length > 8000) stderr.Remove(0, stderr.Length - 4000);
            }
            session.LastError = e.Data;
        };
        proc.Exited += (_, _) =>
        {
            lock (stderr) session.Log = stderr.ToString();
            _log.LogInformation("Mosaic {Id} ffmpeg exited ({Code})",
                session.Id, proc.HasExited ? proc.ExitCode : (int?)null);
        };

        proc.Start();
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        proc.StandardInput.AutoFlush = true;
        session.Process = proc;
        session.Touch();
    }

    /// <summary>How long a viewer's "leave it alone" lasts.</summary>
    private static readonly TimeSpan BreakHold = TimeSpan.FromMinutes(1);

    /// <summary>Make no commercial moves for a minute.</summary>
    public void HoldBreaks(string id)
    {
        if (Get(id) is not { Switcher: { } switcher } s) return;
        switcher.Hold(BreakHold);
        _log.LogInformation("Breaks {Id}: held for {Secs:F0}s", s.Id, BreakHold.TotalSeconds);
    }

    /// <summary>
    /// Move the yellow "this pane has the sound" box onto <paramref name="pane"/>. Done by
    /// writing `c` (send-command) lines to the running ffmpeg's stdin — the drawbox filter takes
    /// x/y/w/h as runtime commands, so nothing restarts and no tuner is retuned. Called on every
    /// audio-pane change, including each step of the auto-cycle.
    ///
    /// It has to be burned into the video rather than drawn in the page, because in full screen
    /// the picture is the only thing on screen.
    /// </summary>
    /// <param name="focus">The viewer picked this pane (rather than the sound just landing on it).
    /// Only the spotlight layout cares: the picked pane grows to 75% of the width.</param>
    /// <param name="auto">The player is carrying out a commercial-break move, not a viewer's press.</param>
    public void SetAudioBox(string id, int pane, bool focus = false, bool auto = false)
    {
        if (Get(id) is not { } s || s.Rects is not { } rects || pane < 0 || pane >= rects.Length) return;

        if (s.Layout == MosaicLayout.Spotlight)
        {
            if (rects.Length == 3) SetSpotlight3(s, pane, focus, auto); else SetSpotlight(s, pane, focus, auto);
            return;
        }

        var t = s.BoxThickness;
        var (x, y, w, h) = rects[pane];
        // Inset by the thickness so the whole border is inside the pane (edges at the canvas
        // boundary would otherwise be half-clipped).
        (x, y, w, h) = (x + t, y + t, w - 2 * t, h - 2 * t);

        lock (s.StdinLock)
        {
            try
            {
                var stdin = s.Process?.StandardInput;
                if (stdin is null || s.Process!.HasExited) return;
                stdin.Write($"cdrawbox -1 x {x}\n");
                stdin.Write($"cdrawbox -1 y {y}\n");
                stdin.Write($"cdrawbox -1 w {w}\n");
                stdin.Write($"cdrawbox -1 h {h}\n");
            }
            catch (Exception ex) { _log.LogDebug("Mosaic box move failed: {Message}", ex.Message); }
        }
    }

    /// <summary>
    /// Spotlight: resize both panes and move the box, on the running ffmpeg. ffmpeg picks up only
    /// about one stdin command per 100 ms, so everything that can be is derived from the pane
    /// sizes inside the filtergraph (see BuildSpotlightFilter) and a switch is at most six lines.
    /// The shrinking pane goes first so the two never overlap on the way.
    /// </summary>
    private void SetSpotlight(MosaicSession s, int pane, bool focus, bool auto)
    {
        const int cw = CanvasW;
        var t = s.BoxThickness;
        var active = focus ? cw * 3 / 4 : cw / 2;
        var other = cw - active;
        var boxX = pane == 0 ? t : other + t;

        var widths = new[] { (Pane: pane, W: active), (Pane: 1 - pane, W: other) };

        for (var i = 0; i < s.Captions.Length; i++)
            if (s.Captions[i] is { } cc) cc.Visible = focus && i != pane;
        s.Titles?.SetBig(focus ? pane : -1);
        if (!auto) ViewerPicked(s, pane, focus);

        lock (s.StdinLock)
        {
            try
            {
                var stdin = s.Process?.StandardInput;
                if (stdin is null || s.Process!.HasExited) return;
                // No box around an enlarged pane: its size already says it has the sound. At 50/50 the box is the only sign, so it stays there.
                if (focus) stdin.Write("cdrawbox -1 enable 0\n");
                // Smallest first: that is the one giving up room.
                foreach (var (p, w) in widths.OrderBy(x => x.W))
                {
                    // Height too, though it looks derivable: on ffmpeg 6.1.1 an `h=f(ow)` expression
                    // kept its OLD value with real MPEG-2 input (not with lavfi sources), and
                    // force_original_aspect_ratio then held the growing pane at its 50% size.
                    stdin.Write($"cscale@p{p} -1 w {w}\n");
                    stdin.Write($"cscale@p{p} -1 h {w * 9 / 16}\n");
                }
                if (!focus)
                {
                    stdin.Write($"cdrawbox -1 x {boxX}\n");
                    stdin.Write("cdrawbox -1 enable 1\n");
                }
            }
            catch (Exception ex) { _log.LogDebug("Mosaic spotlight move failed: {Message}", ex.Message); }
        }
    }

    private void ViewerPicked(MosaicSession s, int pane, bool focus)
    {
        s.Switcher?.Pick(focus ? pane : -1);
        _log.LogInformation("Breaks {Id}: viewer {What}", s.Id, focus ? $"enlarged pane {pane + 1}" : "on the even split");
    }

    // ---- three panes: the big one on the left, two small ones stacked on the right. The bottom of
    // the lower small pane lines up with the bottom of the big one. Fractions of a 1080-line canvas.
    private const int Big3Y = 135, Small3Y1 = 275, Small3Y2 = 675;

    /// <summary>
    /// Three-pane spotlight. A swap changes only the two panes involved, each taking the other's
    /// place. The filtergraph works out a pane's place from its size (big = left, small = right
    /// column), leaving just the size and which of the two small places to command.
    /// </summary>
    private void SetSpotlight3(MosaicSession s, int pane, bool focus, bool auto)
    {
        const int cw = CanvasW, ch = CanvasH;
        if (!auto) ViewerPicked(s, pane, focus);

        lock (s.StdinLock)
        {
            var old = s.Slots;
            int[]? slots = null;
            if (focus)
            {
                slots = old is null ? [pane, .. Enumerable.Range(0, 3).Where(p => p != pane)] : [.. old];
                var from = Array.IndexOf(slots, pane);
                (slots[0], slots[from]) = (slots[from], slots[0]);
            }
            s.Slots = slots;
            s.Titles?.SetSlots(slots);

            try
            {
                var stdin = s.Process?.StandardInput;
                if (stdin is null || s.Process!.HasExited) return;
                void Size(int p, int w)
                {
                    stdin.Write($"cscale@p{p} -1 w {w}\n");
                    stdin.Write($"cscale@p{p} -1 h {w * 9 / 16}\n");     // see SetSpotlight: both, always
                }

                if (slots is not null)
                {
                    stdin.Write("cdrawbox -1 enable 0\n");
                    for (var k = 1; k < 3; k++)
                    {
                        if (old is not null && old[k] == slots[k]) continue;
                        stdin.Write($"coverlay@o{slots[k]} -1 y {Spot3Y(slots[k], k, cw, ch)}\n");
                        Size(slots[k], cw / 4);
                    }
                    if (old is null || old[0] != slots[0]) Size(slots[0], cw * 3 / 4);
                }
                else
                {
                    // The big one first: it is the one giving up room.
                    foreach (var p in old ?? []) Size(p, cw / 2);
                    var (x, y, _, _) = s.Rects![pane];
                    stdin.Write($"cdrawbox -1 x {x + s.BoxThickness}\n");
                    stdin.Write($"cdrawbox -1 y {y + s.BoxThickness}\n");
                    stdin.Write("cdrawbox -1 enable 1\n");
                }
            }
            catch (Exception ex) { _log.LogDebug("Mosaic spotlight move failed: {Message}", ex.Message); }
        }
    }

    /// <summary>Overlay y for a pane, from its current width: big, small (in place 1 or 2) or even.</summary>
    private static string Spot3Y(int pane, int slot, int cw, int ch) =>
        $"if(gt(w,{cw * 5 / 8}),{ch * Big3Y / 1080},if(lt(w,{cw * 3 / 8}),{ch * (slot == 1 ? Small3Y1 : Small3Y2) / 1080},{(pane == 2 ? ch / 2 : 0)}))";

    private static string BuildSpotlight3Filter(bool deinterlace, int t, string? font, bool vaapi)
    {
        const int cw = CanvasW, ch = CanvasH;
        var half = cw / 2;
        var sb = new StringBuilder();
        sb.Append($"color=c=black:s={cw}x{ch}:r={Fps}[bg];");
        for (var i = 0; i < 3; i++) AppendSpotPane(sb, i, half, deinterlace);
        for (var i = 0; i < 3; i++)
        {
            var x = $"if(gt(w,{cw * 5 / 8}),0,if(lt(w,{cw * 3 / 8}),{cw * 3 / 4},{(i == 0 ? 0 : half)}))";
            sb.Append($"[{(i == 0 ? "bg" : $"o{i - 1}")}][p{i}]overlay@o{i}=x='{x}':y='{Spot3Y(i, 1, cw, ch)}':")
              .Append($"eof_action=pass[{(i == 2 ? "vc" : $"o{i}")}];");
        }
        sb.Append($"[vc]drawbox=x={t}:y={t}:w={half - 2 * t}:h={half * 9 / 16 - 2 * t}:color=yellow:thickness={t}");

        void Title(int slot, int size, int x, string y)
        {
            if (font is null) return;
            sb.Append($",drawtext=textfile='{PaneTitles.SlotName(slot)}':reload=1:expansion=none:")
              .Append($"{font}:fontcolor=white:fontsize={ch * size / 1080}:")
              .Append($"line_spacing={ch * 6 / 1080}:x={x + cw / 160}:y={y}");
        }
        Title(0, 40, 0, $"{ch * Big3Y / 1080 - ch / 80}-th");
        Title(1, 32, cw * 3 / 4, $"{ch * Small3Y1 / 1080 - ch / 80}-th");
        Title(2, 32, cw * 3 / 4, $"{ch * Small3Y2 / 1080 - ch / 80}-th");
        Title(3, 32, cw / 40, $"{ch * 3 / 4}-th/2");
        sb.Append(vaapi ? ",format=nv12,hwupload[v]" : "[v]");
        return sb.ToString();
    }

    /// <summary>One resizable pane, always filling a 16:9 cell. eval=frame: it changes size mid-stream.</summary>
    private static void AppendSpotPane(StringBuilder sb, int i, int width, bool deinterlace) =>
        sb.Append($"[{i}:v]{(deinterlace ? "yadif=0:-1:1," : "")}fps={Fps},")
          .Append($"scale@p{i}=w={width}:h={width * 9 / 16}:")
          .Append("force_original_aspect_ratio=decrease:force_divisible_by=2,")
          .Append("pad=w='max(iw,trunc(ih*8/9)*2)':h='max(ih,trunc(iw*9/32)*2)':")
          .Append($"x=(ow-iw)/2:y=(oh-ih)/2:eval=frame,setsar=1[p{i}];");

    /// <summary>
    /// Two panes whose split can change while running: 50/50, or 75/25 either way. Only each
    /// pane's size is commanded; the padding of an odd-aspect source to a 16:9 cell, the vertical
    /// centring and the right pane's position all follow from it.
    /// </summary>
    private static string BuildSpotlightFilter(bool deinterlace, int t,
        IReadOnlyList<string?> captionFiles, string? font, bool vaapi)
    {
        const int canvasW = CanvasW, canvasH = CanvasH;
        var half = canvasW / 2;
        var sb = new StringBuilder();
        sb.Append($"color=c=black:s={canvasW}x{canvasH}:r={Fps}[bg];");
        for (var i = 0; i < 2; i++)
        {
            AppendSpotPane(sb, i, half, deinterlace);
        }
        sb.Append("[bg][p0]overlay=0:(H-h)/2:eof_action=pass[o0];")
          .Append("[o0][p1]overlay=W-w:(H-h)/2:eof_action=pass[vc];")
          .Append($"[vc]drawbox=x={t}:y=(ih-h)/2:w={half - 2 * t}:h=(w+{2 * t})*9/16-{2 * t}:")
          .Append($"color=yellow:thickness={t}");
        // The small pane's captions, in the black space under it. The files are blank unless that
        // pane is the small one, so these need no switching of their own.
        var quarter = canvasW / 4;
        for (var i = 0; font is not null && i < captionFiles.Count; i++)
        {
            if (captionFiles[i] is not { } file) continue;
            sb.Append($",drawtext=textfile='{file}':reload=1:expansion=none:")
              .Append($"{font}:fontcolor=white:")
              .Append($"fontsize={canvasH * 32 / 1080}:line_spacing={canvasH * 6 / 1080}:")
              .Append($"x={(i == 0 ? 0 : canvasW - quarter) + canvasW / 160}:y={canvasH * 5 / 8 + canvasH / 100}");
        }
        for (var i = 0; font is not null && i < 2; i++)
        {
            foreach (var spot in Enum.GetValues<PaneTitles.Spot>())
            {
                var width = spot switch
                {
                    PaneTitles.Spot.Big => canvasW * 3 / 4, PaneTitles.Spot.Even => half, _ => quarter
                };
                var top = (canvasH - width * 9 / 16) / 2;
                var size = canvasH * (spot == PaneTitles.Spot.Big ? 40 : 32) / 1080;
                sb.Append($",drawtext=textfile='{PaneTitles.SpotName(i, spot)}':reload=1:expansion=none:")
                  .Append($"{font}:fontcolor=white:fontsize={size}:")
                  .Append($"line_spacing={canvasH * 6 / 1080}:")
                  .Append($"x={(i == 0 ? 0 : canvasW - width) + canvasW / 160}:y={top - canvasH / 80}-th");
            }
        }
        sb.Append(vaapi ? ",format=nv12,hwupload[v]" : "[v]");
        return sb.ToString();
    }

    /// <summary>
    /// The overlay chain that lays the panes out. A black background source keeps the geometry
    /// simple and forgiving: a pane that dies (eof_action=pass) or stalls (repeatlast, the
    /// default) just leaves its last frame or black, and the rest of the mosaic carries on.
    /// </summary>
    private static string BuildFilter(
        (int X, int Y, int W, int H)[] rects, bool deinterlace, int boxThickness, bool vaapi)
    {
        var n = rects.Length;
        var sb = new StringBuilder();
        sb.Append($"color=c=black:s={CanvasW}x{CanvasH}:r={Fps}[bg];");

        for (var i = 0; i < n; i++)
        {
            var (_, _, w, h) = rects[i];
            // decrease + pad: never stretch an odd-aspect source; letterbox it inside its cell.
            sb.Append($"[{i}:v]{(deinterlace ? "yadif=0:-1:1," : "")}fps={Fps},")
              .Append($"scale={w}:{h}:force_original_aspect_ratio=decrease,")
              .Append($"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1[p{i}];");
        }

        var prev = "bg";
        for (var i = 0; i < n; i++)
        {
            var (x, y, _, _) = rects[i];
            var outLabel = i == n - 1 ? "vc" : $"o{i}";
            sb.Append($"[{prev}][p{i}]overlay={x}:{y}:eof_action=pass[{outLabel}];");
            prev = outLabel;
        }

        // The active-audio marker: one yellow box, starting on pane 0 (the default audio track).
        // SetAudioBox repositions it at runtime via ffmpeg stdin commands.
        var (bx, by, bw, bh) = rects[0];
        var t = boxThickness;
        sb.Append($"[vc]drawbox=x={bx + t}:y={by + t}:w={bw - 2 * t}:h={bh - 2 * t}:")
          .Append($"color=yellow:thickness={t}")
          // VA-API encodes from surfaces in the GPU's own memory, so the last step is to put the
          // finished composite there. Everything above it is software — drawbox included, which
          // is what makes the runtime box move possible.
          .Append(vaapi ? ",format=nv12,hwupload[v]" : "[v]");

        return sb.ToString();
    }

    /// <summary>(x, y, w, h) for each pane on the canvas. Two panes sit as a centred band rather
    /// than full-height halves, so neither is cropped to a letterbox sliver.</summary>
    private static (int X, int Y, int W, int H)[] Rects(int n)
    {
        int halfW = CanvasW / 2, halfH = CanvasH / 2;

        return n switch
        {
            2 => [(0, halfH / 2, halfW, halfH), (halfW, halfH / 2, halfW, halfH)],
            // The third pane sits bottom-RIGHT, leaving the bottom-left quarter empty - in full
            // screen the controls go there (app.js, .mv-three) instead of over a picture.
            3 => [(0, 0, halfW, halfH), (halfW, 0, halfW, halfH), (halfW, halfH, halfW, halfH)],
            _ => [(0, 0, halfW, halfH), (halfW, 0, halfW, halfH),
                  (0, halfH, halfW, halfH), (halfW, halfH, halfW, halfH)],
        };
    }

    /// <summary>How many segments a stream must hold before it is handed to a player.</summary>
    private const int StartSegments = 4;

    /// <summary>Segments listed in the video playlist, or 0 before there is one.</summary>
    private static int SegmentCount(MosaicSession session)
    {
        try
        {
            var playlist = Path.Combine(session.Dir, "index-0.m3u8");
            if (!File.Exists(playlist)) return 0;
            using var file = new FileStream(playlist, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            var count = 0;
            while (reader.ReadLine() is { } line)
                if (line.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) count++;
            return count;
        }
        catch { return 0; }   // ffmpeg rewrites it in place; a torn read just tries again
    }

    private static async Task WaitForMasterAsync(MosaicSession session, CancellationToken ct)
    {
        var master = Path.Combine(session.Dir, "master.m3u8");
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(master) && new FileInfo(master).Length > 0)
            {
                // Wait for a few segments, not just the first. A player joins a live stream a few
                // segments back from the end, so handing it a playlist one segment long starts it
                // at the very beginning — where the panes are still black, because ffmpeg has not
                // finished working out what its inputs are. It then plays at 1x from there and
                // stays that far behind: on a Fire TV the picture took twenty seconds to appear
                // while the stream itself had been fine for most of them.
                if (SegmentCount(session) >= StartSegments) return;
            }
            if (session.Process is { HasExited: true })
                throw new InvalidOperationException(
                    "The mosaic transcoder stopped on startup. "
                    + (session.LastError ?? "ffmpeg exited immediately."));
            await Task.Delay(250, ct);
        }
        throw new TimeoutException("Timed out waiting for the mosaic transcoder to produce video.");
    }

    // ------------------------------------------------------------------ lifecycle

    public void Stop(string id)
    {
        if (_current?.Id == id) StopInternal();
    }

    private void StopInternal()
    {
        var s = _current;
        _current = null;
        if (s is null) return;
        s.Kill();
        try
        {
            if (Directory.Exists(s.Dir)) Directory.Delete(s.Dir, recursive: true);
        }
        catch (Exception ex) { _log.LogWarning("Could not remove {Dir}: {Message}", s.Dir, ex.Message); }
    }

    private void Reap()
    {
        var s = _current;
        if (s is null) return;
        if (!s.Alive)
        {
            _log.LogInformation("Mosaic {Id} transcoder gone; clearing up", s.Id);
            StopInternal();
            return;
        }
        if (DateTime.UtcNow - s.LastAccessUtc > IdleTimeout)
        {
            _log.LogInformation("Mosaic {Id} idle for >{Secs}s; stopping and freeing the tuners",
                s.Id, IdleTimeout.TotalSeconds);
            StopInternal();
        }
    }

    public void Dispose()
    {
        _reaper.Dispose();
        StopInternal();
    }
}

/// <summary>Spotlight = two or three panes; the one the viewer picks takes 75% of the width.</summary>
public enum MosaicLayout { Grid, Spotlight }

/// <summary>"The sound and the big picture belong on this pane now." Seq grows by one per move.</summary>
public sealed record MosaicMove(int Seq, int Pane);

public sealed class MosaicSession
{
    public required string Id { get; init; }
    public required string Dir { get; init; }
    public required IReadOnlyList<string> Channels { get; init; }
    public MosaicLayout Layout { get; init; }
    public bool Remote { get; init; }

    public Process? Process { get; set; }
    public string? LastError { get; set; }
    public string? Log { get; set; }

    /// <summary>Pane rectangles, in pane order. Set once ffmpeg starts; used by
    /// <see cref="MosaicManager.SetAudioBox"/> to place the yellow marker.</summary>
    public (int X, int Y, int W, int H)[]? Rects { get; set; }
    public int BoxThickness { get; set; } = 8;

    /// <summary>Three-pane spotlight: which pane is big, upper small, lower small. Null when even.</summary>
    public int[]? Slots { get; set; }

    /// <summary>Spotlight only: per-pane caption readers (null for a pane that has none).</summary>
    public PaneCaptions?[] Captions { get; set; } = [];

    /// <summary>Spotlight only: decides where the big pane belongs during commercials.</summary>
    public BreakSwitcher? Switcher { get; set; }

    /// <summary>The latest commercial-break move, for the page to carry out once per Seq.</summary>
    public MosaicMove? Move { get; set; }

    /// <summary>Spotlight only: the show names above the panes.</summary>
    public PaneTitles? Titles { get; set; }

    /// <summary>Serialises the `c` command writes to ffmpeg's stdin.</summary>
    public object StdinLock { get; } = new();

    public DateTime LastAccessUtc { get; private set; } = DateTime.UtcNow;
    public void Touch() => LastAccessUtc = DateTime.UtcNow;

    public bool Alive => Process is { HasExited: false };
    public bool Finished => Process is { HasExited: true };

    public void Kill()
    {
        foreach (var c in Captions) c?.Dispose();
        Switcher?.Dispose();
        try
        {
            if (Process is { HasExited: false }) Process.Kill(entireProcessTree: true);
            Process?.WaitForExit(3000);   // Windows will not delete the folder while it is in use
        }
        catch { /* already gone */ }
        Process?.Dispose();
    }
}
