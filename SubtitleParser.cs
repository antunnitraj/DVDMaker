using System.Globalization;
using System.Text.RegularExpressions;

namespace DVDMaker;

/// <summary>Parses SubRip (.srt) text into timed blocks.</summary>
public static partial class SubtitleParser
{
    // 00:00:01,000 --> 00:00:03,000   (also tolerates '.' for the millisecond separator)
    [GeneratedRegex(@"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})")]
    private static partial Regex TimingLine();

    [GeneratedRegex(@"<[^>]+>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex BraceTag();

    public static List<SubBlock> ParseSrt(string text)
    {
        var blocks = new List<SubBlock>();
        // Normalise line endings, split into records on blank lines.
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var records = Regex.Split(text, @"\n[ \t]*\n");

        foreach (var record in records)
        {
            var lines = record.Split('\n');
            var timingIdx = -1;
            Match? m = null;
            for (var i = 0; i < lines.Length; i++)
            {
                var hit = TimingLine().Match(lines[i]);
                if (hit.Success) { timingIdx = i; m = hit; break; }
            }
            if (timingIdx < 0 || m == null) continue;

            var start = ToSeconds(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value);
            var end = ToSeconds(m.Groups[5].Value, m.Groups[6].Value, m.Groups[7].Value, m.Groups[8].Value);
            if (end <= start) continue;

            var textLines = lines.Skip(timingIdx + 1)
                                 .Select(CleanLine)
                                 .Where(l => l.Length > 0)
                                 .ToArray();
            if (textLines.Length == 0) continue;

            blocks.Add(new SubBlock { Start = start, End = end, Text = string.Join("\n", textLines) });
        }

        blocks.Sort((a, b) => a.Start.CompareTo(b.Start));
        FixOverlaps(blocks);
        return blocks;
    }

    private static string CleanLine(string line)
    {
        line = HtmlTag().Replace(line, "");   // <i>, </i>, <font ...>
        line = BraceTag().Replace(line, "");  // {\an8}, {\pos...}
        return line.Trim();
    }

    private static double ToSeconds(string h, string m, string s, string ms)
    {
        // milliseconds may be 1-3 digits; right-pad to 3.
        ms = (ms + "000")[..3];
        return int.Parse(h, CultureInfo.InvariantCulture) * 3600
             + int.Parse(m, CultureInfo.InvariantCulture) * 60
             + int.Parse(s, CultureInfo.InvariantCulture)
             + int.Parse(ms, CultureInfo.InvariantCulture) / 1000.0;
    }

    // spumux rejects overlapping subtitles on one stream; clamp each end to the next start.
    private static void FixOverlaps(List<SubBlock> blocks)
    {
        for (var i = 0; i < blocks.Count - 1; i++)
            if (blocks[i].End > blocks[i + 1].Start)
                blocks[i].End = blocks[i + 1].Start - 0.001;
    }
}
