'use strict';
/* ZP Light MCP — сервер контексту электроснабжения (Запоріжжя, zoe.com.ua).
 * Даёт AI-клиентам состояние света и инструменты планировать блоки работы
 * так, чтобы успеть до отключения и корректно сохраниться. */

import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { z } from 'zod';
import { getData, loadQueue, nowLocal } from './lib/data.js';
import { computeState } from './lib/logic.js';

const PAD = (n) => String(n).padStart(2, '0');
const HM = (min) => {
  const total = Math.round(min);
  return `${PAD(Math.floor(total / 60) % 24)}:${PAD(total % 60)}`;
};
const isoAtMin = (baseDay, minutesFromDayStart) => {
  const d = new Date(baseDay);
  d.setHours(0, 0, 0, 0);
  return new Date(d.getTime() + minutesFromDayStart * 60000).toISOString();
};

/** Интервалы "света есть" от сейчас до конца завтра (мин от полуночи сегодня). */
function powerWindows(st, now) {
  const nowAbs = now.getHours() * 60 + now.getMinutes() + now.getSeconds() / 60;
  const outages = [];
  if (st.today?.intervals) for (const iv of st.today.intervals) outages.push([iv.start, iv.end]);
  if (st.tomorrow?.intervals) for (const iv of st.tomorrow.intervals) outages.push([1440 + iv.start, 1440 + iv.end]);
  outages.sort((a, b) => a[0] - b[0]);

  const HORIZON = st.tomorrow ? 2880 : 1440; // до кінця завтра (якщо графік на завтра вже є) або до кінця сьогодні
  const windows = [];
  let cursor = nowAbs;
  for (const [s, e] of outages) {
    if (e <= cursor) continue;
    if (s > cursor) windows.push([cursor, Math.min(s, HORIZON)]);
    cursor = Math.max(cursor, e);
    if (cursor >= HORIZON) break;
  }
  if (cursor < HORIZON) windows.push([cursor, HORIZON]);
  return windows
    .map(([a, b]) => ({ startAbs: a, endAbs: b, durationMin: Math.round(b - a) }))
    .filter((w) => w.durationMin > 0);
}

function fmtIv(iv) { return `${HM(iv.start)}–${HM(iv.end)}`; }

function urgencyOf(st) {
  if (st.mode === 'off') return { level: 'off', color: 'red', minutes_left: null };
  if (st.mode === 'no-info' || st.mode === 'no_info') return { level: 'unknown', color: 'gray', minutes_left: null };
  if (st.mode !== 'armed' || st.remainingSec == null) return { level: 'safe', color: 'green', minutes_left: null };
  const m = st.remainingSec / 60;
  const level = m <= 15 ? 'critical' : m <= 60 ? 'warning' : m <= 120 ? 'notice' : 'safe';
  return { level, color: level === 'critical' ? 'red' : level === 'warning' ? 'orange' : level === 'notice' ? 'yellow' : 'green', minutes_left: Math.round(m) };
}

function buildStatus(data) {
  const now = nowLocal();
  const queue = loadQueue();
  const { posts, fetchedAt } = data;
  const st = posts.length ? computeState(posts, queue, now) : null;

  const base = {
    queue,
    city: 'Запоріжжя',
    checked_at: now.toISOString(),
    source: {
      online: posts.length > 0,
      updated_at: fetchedAt ? fetchedAt.toISOString() : null,
      age_minutes: fetchedAt ? Math.round(Math.abs(now - fetchedAt) / 60000) : null,
      note: posts.length === 0 ? 'нет данных (нет сети и пустой кеш)' : undefined,
    },
  };

  if (!st) return { ...base, light_now: null, mode: 'no_data', summary: 'График неизвестен: не удалось получить данные zoe.com.ua.' };

  const urg = urgencyOf(st);
  const nextEvent = (st.mode === 'off' || st.mode === 'armed') && st.remainingSec != null
    ? {
        type: st.mode === 'off' ? 'power_restore' : 'outage_start',
        at: new Date(now.getTime() + st.remainingSec * 1000).toISOString(),
        in_minutes: Math.round(st.remainingSec / 60),
      }
    : null;

  const dayLabel = (offsetDays) => {
    const d = new Date(now);
    d.setDate(d.getDate() + offsetDays);
    return `${PAD(d.getDate())}.${PAD(d.getMonth() + 1)}`;
  };
  const day = (d, offset) => d ? {
    date: dayLabel(offset),
    intervals: d.intervals ? d.intervals.map(fmtIv) : [],
    no_schedule: !!d.noSchedule,
  } : null;

  const atClock = nextEvent ? `${PAD(new Date(nextEvent.at).getHours())}:${PAD(new Date(nextEvent.at).getMinutes())}` : '';
  const summary =
    st.mode === 'off' ? `СВІТЛА НЕМАЄ. Включать о ${atClock} (через ${Math.round((st.remainingSec ?? 0) / 60)} хв).`
      : st.mode === 'armed' ? `Світло є. Наступне відключення черги ${queue} через ${Math.round((st.remainingSec ?? 0) / 60)} хв (о ${atClock}).`
        : st.mode === 'calm' ? `Світло є. ${st.sub}.`
          : `Графік невідомий (немає свіжих даних).`;

  const isNoInfo = st.mode === 'no-info' || st.mode === 'no_info';
  return {
    ...base,
    light_now: isNoInfo ? null : st.mode !== 'off',
    mode: st.mode === 'off' ? 'light_off' : st.mode === 'armed' ? 'light_on' : isNoInfo ? 'no_info' : st.mode,
    urgency: urg,
    next_event: nextEvent,
    today: day(st.today, 0),
    tomorrow: day(st.tomorrow, 1),
    summary,
    advice:
      urg.level === 'off' ? 'Работа за ПК возможна только от батареи — планируй после включения света.'
        : urg.level === 'critical' ? 'До отключения <15 мин: завершай операции, сейвься, не стартуй долгие задачи.'
          : urg.level === 'warning' ? 'Осталось ~час: длинные задачи уже рискованны, короткие — ок с чекпоинтом.'
            : urg.level === 'notice' ? 'Запас ~2 часа: можно работать, но планируй блок с запасом.'
              : urg.level === 'unknown' ? 'График на сайте ещё не опубликован — работай с периодическими чекпоинтами.'
                : 'Запас большой — работай спокойно.',
  };
}

const server = new McpServer(
  { name: 'zp-light', version: '1.0.0' },
  {
    instructions:
      'Сервер знает график плановых отключений света (Запоріжжя, ГПВ, очередь пользователя). '
      + 'Перед планированием любой длительной задачи (сборка, тесты, миграции, long-running команды) '
      + 'вызывай get_outage_status; для блока работы используй plan_work_block — он скажет, успеешь ли до '
      + 'отключения, и назначит чекпоинты сохранения. list_power_windows показывает «окна света». '
      + 'Если urgency=critical или light_off — не стартуй долгие операции и предложи пользователю сохранить работу.',
  },
);

// ─── tools ────────────────────────────────────────────────────────────────

server.tool(
  'get_outage_status',
  'Текущее состояние света: включен/выключен, сколько минут до следующего отключения (или включения), интервалы сегодня/завтра, уровень срочности (urgency) и совет. Вызывай перед любой длительной задачей.',
  {},
  async () => {
    const s = buildStatus(await getData());
    return { content: [{ type: 'text', text: JSON.stringify(s, null, 2) }] };
  },
);

server.tool(
  'get_schedule',
  'График отключений для очереди: интервалы сегодня и завтра (и следующие известные дни), время последнего обновления данных.',
  {},
  async () => {
    const now = nowLocal();
    const queue = loadQueue();
    const { posts, fetchedAt } = await getData();
    const st = posts.length ? computeState(posts, queue, now) : null;
    const body = st ? {
      queue,
      today: st.today ? { intervals: st.today.intervals?.map(fmtIv) ?? [], no_schedule: st.today.noSchedule, title: st.today.title } : null,
      tomorrow: st.tomorrow ? { intervals: st.tomorrow.intervals?.map(fmtIv) ?? [], no_schedule: st.tomorrow.noSchedule, title: st.tomorrow.title } : null,
      known_days_ahead: st.tomorrow ? 1 : 0,
      note: 'Сайт публикует график обычно на сегодня и на завтра (вечером). Дальше — неизвестно.',
    } : { queue, error: 'нет данных' };
    return { content: [{ type: 'text', text: JSON.stringify({ updated_at: fetchedAt?.toISOString() ?? null, ...body }, null, 2) }] };
  },
);

server.tool(
  'plan_work_block',
  'Главная утилита планирования: скажет, успеет ли блок работы длительностью estimated_minutes завершиться до отключения света (с буфером на сохранение), и выдаст чекпоинты. Если не успевает — предложит следующее подходящее окно.',
  {
    task: z.string().min(1).describe('Короткое описание задачи, например «рефакторинг auth-модуля»'),
    estimated_minutes: z.number().int().min(1).max(1440).describe('Сколько минут, по оценке, займёт блок'),
    buffer_minutes: z.number().int().min(0).max(120).default(10).describe('Минут на сохранение/commit до отключения (по умолчанию 10)'),
  },
  async ({ task, estimated_minutes, buffer_minutes }) => {
    const now = nowLocal();
    const queue = loadQueue();
    const { posts } = await getData();
    const st = posts.length ? computeState(posts, queue, now) : null;
    const need = estimated_minutes + buffer_minutes;

    const payload = { task, estimated_minutes, buffer_minutes, queue };

    if (!st || st.mode === 'no-info' || st.mode === 'no_info') {
      Object.assign(payload, {
        fits: true,
        caveat: 'График неизвестен — отключения маловероятны, но данные не подтверждены. Всё равно делай чекпоинты.',
        advice: 'Работай, но коммиться каждые ~30 минут.',
      });
    } else {
      const windows = powerWindows(st, now)
        .map((w) => ({ start: isoAtMin(now, w.startAbs), end: isoAtMin(now, w.endAbs), duration_min: w.durationMin }));
      const current = windows[0] ?? null;
      const remainingNow = st.remainingSec != null ? Math.round(st.remainingSec / 60) : null;

      if (st.mode === 'off') {
        payload.light_now = false;
        payload.power_restore_at = current ? current.start : null;
        if (current && current.duration_min >= need) {
          Object.assign(payload, {
            fits: true,
            verdict: `Сейчас света нет. Блок успеет в окно после включения: ${current.start.slice(11, 16)} → ${current.end.slice(11, 16)} (${current.duration_min} хв).`,
            start_recommended: current.start,
            deadline: current.end,
            checkpoints: [
              { label: 'save_checkpoint', at: new Date(new Date(current.end).getTime() - buffer_minutes * 60000).toISOString() },
              { label: 'hard_deadline', at: current.end },
            ],
          });
        } else {
          Object.assign(payload, {
            fits: false,
            verdict: `Сейчас света нет, а следующее окно (${current ? current.duration_min : 0} хв) коротковато для ${estimated_minutes} мин.`,
            next_viable_window: windows.find((w) => w.duration_min >= need) ?? null,
            advice: 'Разбей задачу на части или жди длинного окна.',
          });
        }
      } else {
        payload.light_now = true;
        payload.urgency = urgencyOf(st);
        const cur = current ?? { start: now.toISOString(), end: now.toISOString(), duration_min: 0 };
        const minutesLeft = Math.round((new Date(cur.end) - now) / 60000);
        payload.time_left_minutes = minutesLeft;
        payload.deadline = cur.end;

        if (cur.duration_min >= need) {
          Object.assign(payload, {
            fits: true,
            verdict: `Успеваешь: до отключения ${minutesLeft} мин, блоку нужно ${estimated_minutes} + ${buffer_minutes} на сохранение.`,
            start_recommended: cur.start,
            checkpoints: [
              { label: 'save_checkpoint (финальный commit/запись)', at: new Date(new Date(cur.end).getTime() - buffer_minutes * 60000).toISOString() },
              { label: 'hard_deadline (свет выключат)', at: cur.end },
            ],
            next_window_after_outage: windows[1] ?? null,
            advice: 'Работай; не позже чекпоинта сделай commit/сохранение, чтобы ничего не потерять.',
          });
        } else {
          const partial = Math.max(0, minutesLeft - buffer_minutes);
          const nextViable = windows.find((w) => w.duration_min >= need) ?? null;
          Object.assign(payload, {
            fits: false,
            verdict: `Не успеешь целиком: осталось ${minutesLeft} мин, нужно ${need} (задача + буфер).`,
            partial_minutes_possible: partial >= 20 ? partial : 0,
            partial_advice: partial >= 20
              ? `Можно сделать сейчас кусок на ${partial} мин и успеть сохраниться; остаток — в следующее окно.`
              : 'Кусок сейчас делать не стоит — слишком мало времени до сохранения.',
            next_viable_window: nextViable,
            advice: nextViable
              ? `Лучше начать задачу в окно ${nextViable.start.slice(11, 16)} → ${nextViable.end.slice(11, 16)} (${nextViable.duration_min} мин).`
              : 'Известных достаточно длинных окон нет — жди публикации нового графика.',
          });
        }
      }
    }

    return { content: [{ type: 'text', text: JSON.stringify(payload, null, 2) }] };
  },
);

server.tool(
  'list_power_windows',
  'Список «окон света» (когда электричество ожидается) от сейчас до конца завтра с длительностями. Удобно искать окно под задачу нужной длины.',
  {
    min_minutes: z.number().int().min(1).max(1440).default(15).describe('Показывать окна длиннее этого (минут)'),
  },
  async ({ min_minutes }) => {
    const now = nowLocal();
    const queue = loadQueue();
    const { posts } = await getData();
    const st = posts.length ? computeState(posts, queue, now) : null;
    if (!st) return { content: [{ type: 'text', text: JSON.stringify({ error: 'нет данных' }) }] };
    const all = powerWindows(st, now).map((w) => ({
      start: isoAtMin(now, w.startAbs),
      end: isoAtMin(now, w.endAbs),
      duration_min: w.durationMin,
    }));
    const fitting = all.filter((w) => w.duration_min >= min_minutes);
    return {
      content: [{
        type: 'text',
        text: JSON.stringify({
          queue,
          min_minutes,
          windows: fitting,
          total_windows: all.length,
          note: 'Интервалы подтверждены графиком zoe.com.ua только на сегодня/завтра.',
        }, null, 2),
      }],
    };
  },
);

// ─── prompt ───────────────────────────────────────────────────────────────

server.prompt(
  'plan-around-outage',
  'Шаблон: спланировать блок работы с учётом графика отключений (чекпоинты, буфер сохранения, запасной план)',
  {
    task: z.string().describe('Задача, которую нужно выполнить'),
    estimated_minutes: z.string().describe('Оценка длительности в минутах'),
  },
  ({ task, estimated_minutes }) => ({
    messages: [{
      role: 'user',
      content: {
        type: 'text',
        text:
          `Задача: ${task}\nОценка: ${estimated_minutes} минут.\n\n`
          + 'Спланируй работу с учётом графика отключений света (Запоріжжя):\n'
          + '1) Вызови get_outage_status и plan_work_block (estimated_minutes, buffer 10 мин).\n'
          + '2) Если fits=true — распиши план по шагам с ориентацией на чекпоинты из ответа: '
          + 'что должно быть сделано до save_checkpoint, что коммитим, что откладываем.\n'
          + '3) Если fits=false — предложи: а) частичный кусок сейчас (partial_minutes_possible), '
          + 'б) перенос на next_viable_window, в) декомпозицию задачи.\n'
          + '4) Правила безопасности: не запускай long-running команды позже чекпоинта; '
          + 'все артефакты — в файлах/коммитах, а не только в памяти переписки; '
          + 'если во время работы urgency станет critical — немедленно завершай и сохраняй.',
      },
    }],
  }),
);

// ─── запуск ───────────────────────────────────────────────────────────────

await server.connect(new StdioServerTransport());
