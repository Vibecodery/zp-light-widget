using System;
using System.Collections.Generic;
using System.Linq;

/* Порт lib/logic.js: дні графіка, «сьогодні/завтра», відлік. */

namespace ZpLightWidget;

public sealed class DayInfo
{
    public int Offset;
    public string Title = "";
    public bool NoSchedule;
    public List<(int Start, int End)>? Intervals;
    public bool HasPostForQueue;
}

public sealed class WidgetState
{
    public string Mode = "loading";   // loading | no-info | calm | armed | off
    public string Theme = "loading";  // loading | no-info | calm | armed | soon | off
    public int? RemainingSec;
    public string Label = "";
    public string Headline = "";
    public string Sub = "";
    public DayInfo? Today;
    public DayInfo? Tomorrow;
    public int TodayOffset;
    public double RingProgress;
}

public sealed class OutageEvent
{
    public string Type = "";   // start | end
    public int AtMin;
    public bool IsToday;
}

public static class OutageLogic
{
    private const int DayMs = 86_400_000; // (не використовується, для наочності доби)

    /** Різниця у календарних днях між «місяць-день» з урахуванням реальної довжини місяців та переходу грудень→січень. */
    private static int DayOffset((int Day, int Month) @base, (int Day, int Month) md, int refYear = 2026)
    {
        static DateTime MakeDate(int y, int m, int d)
        {
            m = Math.Clamp(m, 1, 12);
            d = Math.Clamp(d, 1, DateTime.DaysInMonth(y, m));
            return new DateTime(y, m, d);
        }

        var baseDate = MakeDate(refYear, @base.Month, @base.Day);
        int bestDiff = int.MaxValue;
        for (int y = refYear - 1; y <= refYear + 1; y++)
        {
            var cand = MakeDate(y, md.Month, md.Day);
            int diff = (cand - baseDate).Days;
            if (Math.Abs(diff) < Math.Abs(bestDiff))
                bestDiff = diff;
        }
        return bestDiff;
    }

    private static Dictionary<int, DayInfo> BuildDays(List<OutagePost> posts, string queue, int refYear)
    {
        var days = new Dictionary<int, DayInfo>();
        var reference = posts.FirstOrDefault(p => !p.Business && p.Date.HasValue)
                     ?? posts.FirstOrDefault(p => !p.Business);
        foreach (var post in posts)
        {
            if (post.Business) continue;
            int offset = post.Date.HasValue && reference?.Date != null
                ? DayOffset(reference.Date.Value, post.Date.Value, refYear)
                : 0;
            if (offset < -2 || offset > 7) continue; // від'ємні — «вчора» (найновіший пост може бути на завтра)
            if (days.ContainsKey(offset)) continue;  // найсвіжіший пост дня вже збережено
            bool has = post.Queues.TryGetValue(queue, out var intervals);
            days[offset] = new DayInfo
            {
                Offset = offset,
                Title = post.Title,
                NoSchedule = post.NoSchedule,
                Intervals = has ? intervals : null,
                HasPostForQueue = has,
            };
        }
        return days;
    }

    public static WidgetState ComputeState(List<OutagePost> posts, string queue, DateTime now)
    {
        var nowMd = (now.Day, now.Month);
        int refYear = now.Year;
        var consumer = posts.Where(p => !p.Business).ToList();
        var refPost = consumer.FirstOrDefault(p => p.Date.HasValue) ?? consumer.FirstOrDefault();

        // Знайти, який offset відповідає «сьогодні» на ПК
        int todayOffset = 0;
        if (refPost?.Date != null)
        {
            int newestFromPc = DayOffset(refPost.Date.Value, nowMd, refYear);
            if (newestFromPc == 0) todayOffset = 0;               // найновіший пост — сьогодні
            else if (newestFromPc == -1) todayOffset = -1;        // найновіший пост — «завтра»
            else if (consumer.Any(p => p.Date.HasValue && DayOffset(p.Date.Value, nowMd, refYear) == 0))
                todayOffset = DayOffset(refPost.Date.Value, nowMd, refYear);
            else todayOffset = 0;                                  // зсув годинника — вважаємо найновіший «сьогодні»
        }

        var days = BuildDays(posts, queue, refYear);
        var today = days.GetValueOrDefault(todayOffset);
        var tomorrow = days.GetValueOrDefault(todayOffset + 1);
        double nowMin = now.Hour * 60 + now.Minute + now.Second / 60.0;

        // Поточний інтервал — світла немає (з урахуванням переходу через опівніч 24:00 → 00:00 завтра)
        if (today?.Intervals != null)
        {
            foreach (var iv in today.Intervals)
            {
                if (nowMin >= iv.Start && nowMin < iv.End && iv.End > iv.Start)
                {
                    int effectiveEnd = iv.End;
                    int displayEnd = iv.End;
                    if (iv.End == 1440 && tomorrow?.Intervals is { Count: > 0 } && tomorrow.Intervals[0].Start == 0)
                    {
                        effectiveEnd = 1440 + tomorrow.Intervals[0].End;
                        displayEnd = tomorrow.Intervals[0].End;
                    }
                    return new WidgetState
                    {
                        Mode = "off", Theme = "off",
                        RemainingSec = Math.Max(0, (int)Math.Round((effectiveEnd - nowMin) * 60)),
                        Label = "до ввімкнення",
                        Headline = "Світла немає",
                        Sub = $"Світло дадуть о {FmtHM(displayEnd)}",
                        Today = today, Tomorrow = tomorrow, TodayOffset = todayOffset,
                        RingProgress = (nowMin - iv.Start) / (effectiveEnd - iv.Start),
                    };
                }
            }
        }

        // Наступне відключення
        (int StartMin, bool IsTomorrow)? next = null;
        if (today?.Intervals != null)
        {
            var s = today.Intervals.FirstOrDefault(iv => iv.Start > nowMin);
            if (s != default) next = (s.Start, false);
        }
        if (next == null && tomorrow?.Intervals is { Count: > 0 })
            next = (tomorrow.Intervals[0].Start, true);

        if (next != null)
        {
            var (startMin, isTomorrow) = next.Value;
            var target = now.Date;
            if (isTomorrow) target = target.AddDays(1);
            target = target.AddMinutes(startMin);
            int remainingSec = Math.Max(0, (int)Math.Round((target - now).TotalSeconds));

            double windowStart = 0;
            if (today?.Intervals != null)
            {
                var prev = today.Intervals.LastOrDefault(iv => iv.End <= nowMin);
                if (prev != default) windowStart = prev.End;
            }
            double windowEnd = isTomorrow ? 1440 : startMin;
            double span = Math.Max(1, windowEnd - windowStart);
            double progress = Math.Clamp((nowMin - windowStart) / span, 0, 1);

            return new WidgetState
            {
                Mode = "armed",
                Theme = remainingSec <= 15 * 60 ? "soon" : "armed",
                RemainingSec = remainingSec,
                Label = "до відключення",
                Headline = isTomorrow ? "Відключення завтра" : "Світло є",
                Sub = $"Вимкнуть о {FmtHM(startMin)}",
                Today = today, Tomorrow = tomorrow, TodayOffset = todayOffset,
                RingProgress = progress,
            };
        }

        if (today != null && today.NoSchedule)
            return State("calm", null, "", "Відключень немає", "ГПВ не заплановано", today, tomorrow, todayOffset, 1);

        // Усі інтервали черги на сьогодні вже минули, а на завтра графіка ще немає
        if (today?.Intervals is { Count: > 0 })
            return State("calm", null, "", "Світло є", "Сьогодні більше не відключають", today, tomorrow, todayOffset, 1);

        if (today != null && !today.HasPostForQueue && today.Intervals == null)
            return State("calm", null, "", "Світло є", $"Черга {queue} сьогодні без відключень", today, tomorrow, todayOffset, 1);

        return State("no-info", null, "", "Графіка немає", "На сайті ще не опубліковано графік", today, tomorrow, todayOffset, 1);
    }

    private static WidgetState State(string mode, int? rem, string label, string headline, string sub,
        DayInfo? today, DayInfo? tomorrow, int offset, double progress) =>
        new()
        {
            Mode = mode, Theme = mode, RemainingSec = rem, Label = label,
            Headline = headline, Sub = sub, Today = today, Tomorrow = tomorrow,
            TodayOffset = offset, RingProgress = progress,
        };

    private static string FmtHM(int min)
    {
        int h = min / 60 % 24, m = min % 60;
        return $"{h:00}:{m:00}";
    }

    /** Події для сповіщень: майбутні старт/кінець на сьогодні + завтра (без фальшивого розриву опівночі). */
    public static List<OutageEvent> UpcomingEvents(List<OutagePost> posts, string queue, DateTime now)
    {
        var st = ComputeState(posts, queue, now);
        var list = new List<OutageEvent>();
        double nowMin = now.Hour * 60 + now.Minute + now.Second / 60.0;
        bool midnightBridge = st.Today?.Intervals is { Count: > 0 } tIvs
            && tIvs[^1].End == 1440
            && st.Tomorrow?.Intervals is { Count: > 0 } tmIvs
            && tmIvs[0].Start == 0;

        foreach (var (day, isToday) in new[] { (st.Today, true), (st.Tomorrow, false) })
        {
            if (day?.Intervals == null) continue;
            foreach (var iv in day.Intervals)
            {
                if (!isToday && midnightBridge && iv.Start == 0)
                {
                    // Продовження нічного відключення з 24:00 сьогодні — старт о 00:00 не дублюємо
                    list.Add(new OutageEvent { Type = "end", AtMin = iv.End, IsToday = false });
                    continue;
                }
                if (!isToday || iv.Start > nowMin)
                    list.Add(new OutageEvent { Type = "start", AtMin = iv.Start, IsToday = isToday });

                if (isToday && midnightBridge && iv.End == 1440)
                    continue; // Не сигналізуємо про «ввімкнення» о 24:00, якщо о 00:00 відключення триває

                if (!isToday || iv.End >= nowMin - 2)
                    list.Add(new OutageEvent { Type = "end", AtMin = iv.End, IsToday = isToday });
            }
        }
        return list;
    }
}
