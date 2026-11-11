'use strict';
/*
 * Модель стану віджету: із постів сайту будуємо дні графіка та рахуємо,
 * що відбувається «зараз» і скільки лишилось до наступної події.
 *
 * Тонкі місця (див. реальну сторінку):
 *  - найновіший пост може бути на «завтра» (публікують увечері);
 *  - за один день буває кілька постів («ОНОВЛЕНО ГПВ…») — беремо найновіший;
 *  - на сторінці може не бути поста на сьогодні.
 * Рік у заголовках відсутній, тому орієнтуємось на «місяць-день» і звіряємо
 * з локальною датою ПК; якщо збіг не знайдено (зсув годинника) — вважаємо
 * найновіший пост «сьогоднішнім».
 */

const DAY_MS = 86400000;

function pad(n) { return String(n).padStart(2, '0'); }

/** {month, day} -> зміщення у календарних днях відносно базової дати (з урахуванням реальної довжини місяців та переходу грудень→січень) */
function dayOffset(base, md, refYear = 2026) {
  const baseUtc = Date.UTC(refYear, base.month - 1, base.day);
  let bestDiff = Infinity;
  for (let y = refYear - 1; y <= refYear + 1; y++) {
    const candUtc = Date.UTC(y, md.month - 1, md.day);
    const diff = Math.round((candUtc - baseUtc) / DAY_MS);
    if (Math.abs(diff) < Math.abs(bestDiff)) bestDiff = diff;
  }
  return bestDiff;
}

/**
 * Зі списку постів (у порядку сторінки — найновіші перші) будує карту днів.
 * Повертає: Map offset(число днів від «опорного» дня) -> { noSchedule, intervals, title }
 */
function buildDays(posts, queue, refYear = 2026) {
  const days = new Map();
  const ref = posts.find((p) => !p.business && p.date);
  for (const post of posts) {
    if (post.business) continue;
    // offset відносно найпершого (найновішого) датованого поста; недатований = 0
    const offset = post.date && ref && ref.date ? dayOffset(ref.date, post.date, refYear) : 0;
    if (offset < -2 || offset > 7) continue; // архів не цікавить (від'ємні — «вчора», бо найновіший пост може бути на завтра)
    if (days.has(offset)) continue;         // найновіший пост дня вже збережено
    days.set(offset, {
      offset,
      title: post.title,
      noSchedule: post.noSchedule,
      intervals: (post.queues && post.queues[queue]) || null,
      hasPostForQueue: Boolean(post.queues && post.queues[queue]),
      publishedAt: post.publishedAt || null,
    });
  }
  return days;
}

function findPostForDay(posts, queue, targetOffset, refYear = 2026) {
  const ref = posts.find((p) => !p.business && p.date);
  for (const post of posts) {
    if (post.business) continue;
    if (post.date && ref && ref.date && dayOffset(ref.date, post.date, refYear) !== targetOffset) continue;
    if (!post.date && targetOffset !== 0) continue;
    return post;
  }
  return null;
}

/**
 * Головний розрахунок. nowOverride — {month, day} для тестів (інакше локальна дата ПК).
 * Повертає стан для рендеру:
 *  mode: 'loading' | 'no-info' | 'calm' | 'armed' | 'off'
 */
function computeState(posts, queue, now = new Date(), nowOverride = null) {
  const refYear = now.getFullYear();
  const nowMd = nowOverride
    ? nowOverride
    : { month: now.getMonth() + 1, day: now.getDate() };

  const consumerPosts = posts.filter((p) => !p.business);
  const refPost = consumerPosts.find((p) => p.date) || consumerPosts[0] || null;

  // Знайти, який offset відповідає «сьогодні» на ПК
  let todayOffset = 0;
  if (refPost && refPost.date) {
    const newestOffsetFromPc = dayOffset(refPost.date, nowMd, refYear); // 0 => найновіший пост — сьогодні
    if (newestOffsetFromPc === 0) todayOffset = 0;
    else if (newestOffsetFromPc === -1) todayOffset = -1; // найновіший пост — «завтра»
    else if (consumerPosts.some((p) => p.date && dayOffset(p.date, nowMd, refYear) === 0)) {
      // серед постів є рівно «сьогодні» — беремо його
      todayOffset = dayOffset(refPost.date, nowMd, refYear);
    } else todayOffset = 0; // зсув годинника/рік — вважаємо найновіший пост сьогоднішнім
  }

  const days = buildDays(posts, queue, refYear);
  const today = days.get(todayOffset) || null;
  const tomorrow = days.get(todayOffset + 1) || null;

  const nowMin = now.getHours() * 60 + now.getMinutes() + now.getSeconds() / 60;

  // Поточний інтервал (світла немає, з урахуванням сквозного переходу 24:00 → 00:00 завтра)
  if (today && today.intervals) {
    for (const iv of today.intervals) {
      if (nowMin >= iv.start && nowMin < iv.end && iv.end > iv.start) {
        let effectiveEnd = iv.end;
        let displayEnd = iv.end;
        if (iv.end === 1440 && tomorrow && tomorrow.intervals && tomorrow.intervals.length > 0 && tomorrow.intervals[0].start === 0) {
          effectiveEnd = 1440 + tomorrow.intervals[0].end;
          displayEnd = tomorrow.intervals[0].end;
        }
        return {
          mode: 'off',
          theme: 'off',
          endAtMin: displayEnd,
          remainingSec: Math.max(0, Math.round((effectiveEnd - nowMin) * 60)),
          label: 'до ввімкнення',
          headline: 'Світла немає',
          sub: `Світло дадуть о ${pad(Math.floor(displayEnd / 60) % 24)}:${pad(displayEnd % 60)}`,
          today, tomorrow, todayOffset,
          ringProgress: (nowMin - iv.start) / (effectiveEnd - iv.start),
        };
      }
    }
  }

  // Наступне відключення
  let nextStart = null; // { startMin, dayOffset }
  if (today && today.intervals) {
    const s = today.intervals.find((iv) => iv.start > nowMin);
    if (s) nextStart = { startMin: s.start, dayOffset: todayOffset, iv: s };
  }
  if (!nextStart && tomorrow && tomorrow.intervals && tomorrow.intervals.length) {
    nextStart = { startMin: tomorrow.intervals[0].start, dayOffset: todayOffset + 1, iv: tomorrow.intervals[0] };
  }

  if (nextStart) {
    const isTomorrow = nextStart.dayOffset !== todayOffset;
    const dayStart = new Date(now);
    dayStart.setHours(0, 0, 0, 0);
    if (isTomorrow) dayStart.setDate(dayStart.getDate() + 1);
    const target = new Date(dayStart.getTime() + nextStart.startMin * 60000);
    const remainingSec = Math.max(0, Math.round((target - now) / 1000));

    // прогрес кільця: частка «спокійного» вікна, що минула (від кінця попереднього інтервалу/початку доби)
    let windowStart = 0;
    if (today && today.intervals) {
      const prev = [...today.intervals].reverse().find((iv) => iv.end <= nowMin);
      if (prev) windowStart = prev.end;
    }
    const windowEnd = isTomorrow ? 1440 : nextStart.startMin;
    const span = Math.max(1, windowEnd - windowStart);
    const ringProgress = Math.min(1, Math.max(0, (nowMin - windowStart) / span));

    return {
      mode: 'armed',
      theme: remainingSec <= 15 * 60 ? 'soon' : 'armed',
      remainingSec,
      label: 'до відключення',
      headline: isTomorrow ? 'Відключення завтра' : 'Світло є',
      sub: isTomorrow
        ? `Вимкнуть о ${pad(Math.floor(nextStart.startMin / 60) % 24)}:${pad(nextStart.startMin % 60)}`
        : `Вимкнуть о ${pad(Math.floor(nextStart.startMin / 60) % 24)}:${pad(nextStart.startMin % 60)}`,
      today, tomorrow, todayOffset,
      ringProgress,
    };
  }

  // Відключень для черги немає
  if (today && today.noSchedule) {
    return {
      mode: 'calm', theme: 'calm', remainingSec: null, label: '', headline: 'Відключень немає',
      sub: 'ГПВ не заплановано', today, tomorrow, todayOffset, ringProgress: 1,
    };
  }
  // Усі інтервали черги на сьогодні вже минули, на завтра графіка ще немає
  if (today && today.intervals) {
    return {
      mode: 'calm', theme: 'calm', remainingSec: null, label: '', headline: 'Світло є',
      sub: 'Сьогодні більше не відключають', today, tomorrow, todayOffset, ringProgress: 1,
    };
  }
  if (today && today.hasPostForQueue === false && !today.intervals) {
    return {
      mode: 'calm', theme: 'calm', remainingSec: null, label: '', headline: 'Світло є',
      sub: `Черга ${queue} сьогодні без відключень`, today, tomorrow, todayOffset, ringProgress: 1,
    };
  }
  return {
    mode: 'no-info', theme: 'no-info', remainingSec: null, label: '', headline: 'Графіка немає',
    sub: 'На сайті ще не опубліковано графік', today, tomorrow, todayOffset, ringProgress: 1,
  };
}

/** Події для сповіщень (головний процес): майбутні старт/кінець на 2 дні. */
function upcomingEvents(posts, queue, now = new Date(), nowOverride = null) {
  const st = computeState(posts, queue, now, nowOverride);
  const events = [];
  const nowMin = now.getHours() * 60 + now.getMinutes() + now.getSeconds() / 60;
  const tIvs = st.today?.intervals;
  const tmIvs = st.tomorrow?.intervals;
  const midnightBridge = Boolean(
    tIvs && tIvs.length > 0 && tIvs[tIvs.length - 1].end === 1440 &&
    tmIvs && tmIvs.length > 0 && tmIvs[0].start === 0
  );
  for (const day of [st.today, st.tomorrow]) {
    if (!day || !day.intervals) continue;
    const isToday = day === st.today;
    for (const iv of day.intervals) {
      if (!isToday && midnightBridge && iv.start === 0) {
        events.push({ type: 'end', atMin: iv.end, isToday: false, startMin: iv.start, endMin: iv.end });
        continue;
      }
      if (!isToday || iv.start > nowMin) {
        events.push({ type: 'start', atMin: iv.start, isToday, startMin: iv.start, endMin: iv.end });
      }
      if (isToday && midnightBridge && iv.end === 1440) continue;
      if (!isToday || iv.end >= nowMin - 2) {
        events.push({ type: 'end', atMin: iv.end, isToday, startMin: iv.start, endMin: iv.end });
      }
    }
  }
  return events;
}

export { computeState, upcomingEvents, buildDays };