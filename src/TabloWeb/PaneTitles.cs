using TabloWeb.Models;

namespace TabloWeb;

/// <summary>
/// The name of what is on, above each spotlight pane. A pane has three possible places (enlarged,
/// even, small), each with its own drawtext filter and text file; only the file for where the pane
/// is now has any text in it, so moving a title needs no command to ffmpeg.
/// </summary>
public sealed class PaneTitles
{
    public enum Spot { Big, Even, Small }

    private readonly string _dir;
    private readonly object _gate = new();
    private readonly (string Title, string? Detail)?[] _titles;
    private readonly Dictionary<string, string> _written = [];
    private int _big = -1;
    private int[]? _slots;

    public PaneTitles(string dir, int panes)
    {
        _dir = dir;
        _titles = new (string, string?)?[panes];
        Publish();                               // drawtext refuses to start without its files
    }

    public static string SpotName(int pane, Spot spot) => $"title{pane}-{spot}.txt";
    public static string SlotName(int slot) => $"title-slot{slot}.txt";

    public string FileFor(int pane, Spot spot) => Path.Combine(_dir, SpotName(pane, spot));

    /// <summary>Three panes: files belong to places, not panes. 0 = above the big one, 1 and 2 = above
    /// the small ones, 3 = the list in the empty corner of the even layout.</summary>
    public string FileForSlot(int slot) => Path.Combine(_dir, SlotName(slot));

    /// <param name="slots">Which pane is big, upper small and lower small; null for the even layout.</param>
    public void SetSlots(int[]? slots) { lock (_gate) { _slots = slots; Publish(); } }

    /// <param name="pane">The enlarged pane, or -1 for an even split.</param>
    public void SetBig(int pane) { lock (_gate) { _big = pane; Publish(); } }

    public void Update(IReadOnlyList<string> channels, IEnumerable<GuideAiring> guide, DateTime nowUtc)
    {
        lock (_gate)
        {
            var found = new (string, string?)?[_titles.Length];
            foreach (var a in guide)
            {
                var i = 0;
                for (; i < channels.Count && i < found.Length; i++)
                    if (channels[i] == a.AiringDetails.ChannelPath) break;
                if (i >= channels.Count || i >= found.Length || found[i] is not null) continue;
                if (AiringDto.From(a) is not { } dto || dto.StartUtc > nowUtc || dto.EndUtc <= nowUtc) continue;
                // For a game the event is the point ("Browns at Ravens"); episode names are not.
                var detail = a.Event?.Title;
                found[i] = (dto.Title, string.IsNullOrWhiteSpace(detail) || detail == dto.Title ? null : detail);
            }
            for (var i = 0; i < found.Length; i++) _titles[i] = found[i];
            Publish();
        }
    }

    private void Publish()
    {
        if (_titles.Length == 3)
        {
            Write(FileForSlot(0), _slots is null ? "" : OneLine(_titles[_slots[0]], 62));
            for (var k = 1; k < 3; k++)
                Write(FileForSlot(k), _slots is null ? "" : Stacked(_titles[_slots[k]], 3));
            // Say which is which: the names are away from their pictures here.
            string[] places = ["Top left", "Top right", "Bottom right"];
            Write(FileForSlot(3), _slots is not null ? "" : string.Join("\n\n",
                _titles.Select((t, i) => (Text: TwoLines(t, 46), Place: places[i])).Where(x => x.Text.Length > 0)
                    .Select(x => x.Place + ":\n" + x.Text)));
            return;
        }
        for (var i = 0; i < _titles.Length; i++)
        {
            var spot = _big < 0 ? Spot.Even : _big == i ? Spot.Big : Spot.Small;
            Write(FileFor(i, Spot.Big), spot == Spot.Big ? OneLine(_titles[i], 62) : "");
            Write(FileFor(i, Spot.Even), spot == Spot.Even ? TwoLines(_titles[i], 48) : "");
            Write(FileFor(i, Spot.Small), spot == Spot.Small ? Stacked(_titles[i]) : "");
        }
    }

    private static string OneLine((string Title, string? Detail)? t, int max) =>
        t is not { } x ? "" : Clip(x.Detail is null ? x.Title : $"{x.Title}: {x.Detail}", max);

    private static string TwoLines((string Title, string? Detail)? t, int max) =>
        t is not { } x ? "" : x.Detail is null ? Clip(x.Title, max) : Clip(x.Title, max) + "\n" + Clip(x.Detail, max);

    private static string Stacked((string Title, string? Detail)? t, int max = 4)
    {
        if (t is not { } x) return "";
        var lines = Cea608Text.Wrap(x.Title, 23);
        if (x.Detail is not null) lines.AddRange(Cea608Text.Wrap(x.Detail, 23));
        if (lines.Count > max) { lines = lines.Take(max).ToList(); lines[^1] = Clip(lines[^1] + " …", 23); }
        return string.Join('\n', lines);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    private void Write(string file, string text)
    {
        if (text.Length == 0) text = " ";
        if (_written.TryGetValue(file, out var old) && old == text) return;
        try { PaneCaptions.Replace(file, text); _written[file] = text; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* session directory going away */ }
    }
}
