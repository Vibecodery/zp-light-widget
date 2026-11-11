using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ZpLightWidget;

/* Кеш останнього графіка: щоб після запуску без інтернету (під час
 * відключення роутер може лежати) одразу бачити останні дані. */

public static class ScheduleCache
{
    private sealed class PostDto
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public int? Day { get; set; }
        public int? Month { get; set; }
        public bool NoSchedule { get; set; }
        public bool Business { get; set; }
        public Dictionary<string, List<int[]>>? Queues { get; set; }
    }

    private sealed class CacheDto
    {
        public long FetchedAtMs { get; set; }
        public List<PostDto>? Posts { get; set; }
    }

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZpLightWidget");
    private static string FilePath => Path.Combine(Dir, "cache.json");

    private static Dictionary<string, List<(int Start, int End)>>? FromDto(Dictionary<string, List<int[]>>? q)
    {
        if (q == null) return null;
        var res = new Dictionary<string, List<(int, int)>>();
        foreach (var (key, pairs) in q)
        {
            var list = new List<(int, int)>();
            foreach (var p in pairs)
                if (p.Length == 2) list.Add((p[0], p[1]));
            if (list.Count > 0) res[key] = list;
        }
        return res;
    }

    public static void Save(List<OutagePost> posts, DateTime fetchedAt)
    {
        try
        {
            var dto = new CacheDto
            {
                FetchedAtMs = new DateTimeOffset(fetchedAt).ToUnixTimeMilliseconds(),
                Posts = posts.Select(p => new PostDto
                {
                    Id = p.Id,
                    Title = p.Title,
                    Day = p.Date?.Day,
                    Month = p.Date?.Month,
                    NoSchedule = p.NoSchedule,
                    Business = p.Business,
                    Queues = p.Queues.ToDictionary(
                        kv => kv.Key,
                        kv => kv.Value.Select(iv => new[] { iv.Start, iv.End }).ToList()),
                }).ToList(),
            };
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(dto));
        }
        catch { /* кеш — не критично */ }
    }

    public static (List<OutagePost> Posts, DateTime? FetchedAt)? Load()
    {
        try
        {
            var dto = JsonSerializer.Deserialize<CacheDto>(File.ReadAllText(FilePath));
            if (dto?.Posts == null || dto.Posts.Count == 0) return null;
            var posts = dto.Posts.Select(p => new OutagePost
            {
                Id = p.Id,
                Title = p.Title,
                Date = p.Day.HasValue && p.Month.HasValue ? (p.Day.Value, p.Month.Value) : null,
                NoSchedule = p.NoSchedule,
                Business = p.Business,
                Queues = FromDto(p.Queues) ?? new Dictionary<string, List<(int, int)>>(),
            }).ToList();
            var fetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(dto.FetchedAtMs).LocalDateTime;
            return (posts, fetchedAt);
        }
        catch
        {
            return null;
        }
    }
}
