using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ZpLightWidget;

/* Порт lib/parser.js (zoe-bot): статті <article id> → h2 + .content →
 * рядки «5.1: 03:00 – 08:00, 12:00 – 17:00». Плюс дата з заголовка. */

public sealed class OutagePost
{
    public string Id = "";
    public string Title = "";
    public (int Day, int Month)? Date;
    public bool NoSchedule;
    public bool Business;
    public Dictionary<string, List<(int Start, int End)>> Queues = new();
}

public static partial class OutageParser
{
    public const string OutageUrl = "https://www.zoe.com.ua/outage/";

    private static readonly string[] NoScheduleMarkers = ["НЕ ЗАПЛАНОВАНІ", "НЕ ПЛАНУЮТЬСЯ"];
    private static readonly string[] BusinessTitleMarkers = ["ПРОМИСЛОВОСТ", "БІЗНЕС"];
    private static readonly string[] BusinessTextMarkers = ["НЕ СТОСУЮТЬСЯ НАСЕЛЕННЯ"];

    private static readonly Dictionary<string, int> Months = new()
    {
        ["січня"] = 1, ["лютого"] = 2, ["березня"] = 3, ["квітня"] = 4, ["травня"] = 5, ["червня"] = 6,
        ["липня"] = 7, ["серпня"] = 8, ["вересня"] = 9, ["жовтня"] = 10, ["листопада"] = 11, ["грудня"] = 12,
    };

    [GeneratedRegex(@"<article\b([^>]*)>([\s\S]*?)<\/article>", RegexOptions.IgnoreCase)]
    private static partial Regex ArticleRe();

    [GeneratedRegex(@"\bid\s*=\s*[""']?([^""'>\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex IdRe();

    [GeneratedRegex(@"<h2[^>]*>([\s\S]*?)<\/h2>", RegexOptions.IgnoreCase)]
    private static partial Regex H2Re();

    [GeneratedRegex(@"<div[^>]+class\s*=\s*[""'][^""']*\bcontent\b[^""']*[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ContentOpenRe();

    [GeneratedRegex(@"<\/?div\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DivTagRe();

    [GeneratedRegex(@"(\d{1,2}):(\d{2})\s*[–—-]\s*(\d{1,2}):(\d{2})")]
    private static partial Regex RangeRe();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*:\s*(.+)$")]
    private static partial Regex QueueLineRe();

    [GeneratedRegex(@"(\d{1,2})\s+(січня|лютого|березня|квітня|травня|червня|липня|серпня|вересня|жовтня|листопада|грудня)", RegexOptions.IgnoreCase)]
    private static partial Regex TitleDateRe();

    public static List<OutagePost> Parse(string html)
    {
        var posts = new List<OutagePost>();
        foreach (Match am in ArticleRe().Matches(html))
        {
            var idM = IdRe().Match(am.Groups[1].Value);
            if (!idM.Success) continue;

            var body = am.Groups[2].Value;
            var hM = H2Re().Match(body);
            var title = hM.Success ? CollapseSpaces(StripTags(hM.Groups[1].Value)) : "";

            var contentHtml = ExtractContentDiv(body);
            var text = contentHtml != null
                ? string.Join('\n', StripTags(contentHtml)
                    .Split('\n').Select(l => CollapseSpaces(l)).Where(l => l.Length > 0))
                : "";

            var upperTitle = title.ToUpperInvariant();
            var upperText = text.ToUpperInvariant();

            var queues = new Dictionary<string, List<(int Start, int End)>>();
            foreach (var line in text.Split('\n'))
                AddQueueLine(queues, line);

            foreach (var key in queues.Keys.ToList())
                queues[key] = NormalizeRanges(queues[key]);

            posts.Add(new OutagePost
            {
                Id = idM.Groups[1].Value,
                Title = title,
                Date = ParseTitleDate(title),
                NoSchedule = NoScheduleMarkers.Any(k => upperText.Contains(k)),
                Business = BusinessTitleMarkers.Any(k => upperTitle.Contains(k))
                        || BusinessTextMarkers.Any(k => upperText.Contains(k)),
                Queues = queues,
            });
        }
        return posts;
    }

    /** Витягує вміст <div class="...content..."> з урахуванням вкладених <div>...</div>. */
    private static string? ExtractContentDiv(string body)
    {
        var open = ContentOpenRe().Match(body);
        if (!open.Success) return null;
        int contentStart = open.Index + open.Length;
        int depth = 1;
        foreach (Match tag in DivTagRe().Matches(body, contentStart))
        {
            var raw = tag.Value;
            bool isClose = raw.StartsWith("</", StringComparison.Ordinal);
            bool selfClosing = !isClose && raw.EndsWith("/>", StringComparison.Ordinal);
            if (isClose)
            {
                depth--;
                if (depth == 0)
                    return body.Substring(contentStart, tag.Index - contentStart);
            }
            else if (!selfClosing)
            {
                depth++;
            }
        }
        return body.Substring(contentStart);
    }

    private static void AddQueueLine(Dictionary<string, List<(int Start, int End)>> queues, string rawLine)
    {
        var m = QueueLineRe().Match(rawLine.Trim());
        if (!m.Success) return;
        var ranges = new List<(int Start, int End)>();
        foreach (Match rm in RangeRe().Matches(m.Groups[2].Value))
        {
            int start = ParseMinutes(rm.Groups[1].Value, rm.Groups[2].Value);
            int end = ParseMinutes(rm.Groups[3].Value, rm.Groups[4].Value);
            if (start < 0 || end < 0 || end <= start) continue;
            ranges.Add((start, end));
        }
        if (ranges.Count == 0) return;
        var q = m.Groups[1].Value;
        if (queues.TryGetValue(q, out var existing))
            existing.AddRange(ranges);
        else
            queues[q] = ranges;
    }

    private static List<(int Start, int End)> NormalizeRanges(List<(int Start, int End)> ranges)
    {
        ranges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<(int Start, int End)>(ranges.Count);
        foreach (var r in ranges)
        {
            if (merged.Count > 0 && r.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, r.End));
            else
                merged.Add(r);
        }
        return merged;
    }

    private static int ParseMinutes(string hh, string mm)
    {
        if (!int.TryParse(hh, out int h) || !int.TryParse(mm, out int m)) return -1;
        if (h > 24 || m > 59 || (h == 24 && m > 0)) return -1;
        return h * 60 + m; // 24:00 -> 1440
    }

    private static (int Day, int Month)? ParseTitleDate(string title)
    {
        var m = TitleDateRe().Match(title);
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out int day) || day is < 1 or > 31) return null;
        return (day, Months[m.Groups[2].Value.ToLowerInvariant()]);
    }

    private static string StripTags(string s)
    {
        s = Regex.Replace(s, @"<script[\s\S]*?<\/script>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<style[\s\S]*?<\/style>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*\/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\/(p|li|div|h\d|tr)>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        return DecodeEntities(s);
    }

    private static string CollapseSpaces(string s) =>
        Regex.Replace(s.Trim(), @"\s+", " ");

    private static string SafeCodePoint(int cp, string fallback) =>
        cp is >= 0 and <= 0x10FFFF && (cp is < 0xD800 or > 0xDFFF)
            ? char.ConvertFromUtf32(cp)
            : fallback;

    private static string DecodeEntities(string s)
    {
        s = Regex.Replace(s, @"&#x([0-9a-f]+);", m =>
            int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp)
                ? SafeCodePoint(cp, m.Value)
                : m.Value, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"&#(\d+);", m =>
            int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cp)
                ? SafeCodePoint(cp, m.Value)
                : m.Value);
        var named = new Dictionary<string, string>
        {
            ["amp"] = "&", ["lt"] = "<", ["gt"] = ">", ["quot"] = "\"", ["apos"] = "'", ["nbsp"] = " ",
            ["mdash"] = "—", ["ndash"] = "–", ["raquo"] = "»", ["laquo"] = "«", ["hellip"] = "…", ["rsquo"] = "’", ["lsquo"] = "‘",
        };
        return Regex.Replace(s, @"&([a-zA-Z]+);", m =>
            named.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var v) ? v : m.Value);
    }
}
