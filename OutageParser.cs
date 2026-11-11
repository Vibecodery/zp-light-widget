using System;
using System.Collections.Generic;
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

    [GeneratedRegex(@"<div[^>]+class\s*=\s*[""'][^""']*\bcontent\b[^""']*[""'][^>]*>([\s\S]*?)<\/div>", RegexOptions.IgnoreCase)]
    private static partial Regex ContentRe();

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

            var hM = H2Re().Match(am.Groups[2].Value);
            var title = hM.Success ? CollapseSpaces(StripTags(hM.Groups[1].Value)) : "";

            var cM = ContentRe().Match(am.Groups[2].Value);
            var text = cM.Success
                ? string.Join('\n', StripTags(cM.Groups[1].Value)
                    .Split('\n').Select(l => CollapseSpaces(l)).Where(l => l.Length > 0))
                : "";

            var upperTitle = title.ToUpperInvariant();
            var upperText = text.ToUpperInvariant();

            var queues = new Dictionary<string, List<(int Start, int End)>>();
            foreach (var line in text.Split('\n'))
                AddQueueLine(queues, line);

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

    private static void AddQueueLine(Dictionary<string, List<(int, int)>> queues, string rawLine)
    {
        var m = QueueLineRe().Match(rawLine.Trim());
        if (!m.Success) return;
        var ranges = new List<(int Start, int End)>();
        foreach (Match rm in RangeRe().Matches(m.Groups[2].Value))
        {
            int start = ParseMinutes(rm.Groups[1].Value, rm.Groups[2].Value);
            int end = ParseMinutes(rm.Groups[3].Value, rm.Groups[4].Value);
            if (end <= start) continue;
            ranges.Add((start, end));
        }
        if (ranges.Count > 0 && !queues.ContainsKey(m.Groups[1].Value))
            queues[m.Groups[1].Value] = ranges;
    }

    private static int ParseMinutes(string hh, string mm)
    {
        int h = int.Parse(hh), m = int.Parse(mm);
        if (h > 24 || m > 59) return -1;
        return h * 60 + m; // 24:00 -> 1440
    }

    private static (int Day, int Month)? ParseTitleDate(string title)
    {
        var m = TitleDateRe().Match(title);
        if (!m.Success) return null;
        return (int.Parse(m.Groups[1].Value), Months[m.Groups[2].Value.ToLowerInvariant()]);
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

    private static string DecodeEntities(string s)
    {
        s = Regex.Replace(s, @"&#x([0-9a-f]+);", m => char.ConvertFromUtf32(Convert.ToInt32(m.Groups[1].Value, 16)), RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"&#(\d+);", m => char.ConvertFromUtf32(int.Parse(m.Groups[1].Value)));
        var named = new Dictionary<string, string>
        {
            ["amp"] = "&", ["lt"] = "<", ["gt"] = ">", ["quot"] = "\"", ["apos"] = "'", ["nbsp"] = " ",
            ["mdash"] = "—", ["ndash"] = "–", ["raquo"] = "»", ["laquo"] = "«", ["hellip"] = "…", ["rsquo"] = "’",
        };
        return Regex.Replace(s, @"&([a-zA-Z]+);", m =>
            named.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var v) ? v : m.Value);
    }
}
