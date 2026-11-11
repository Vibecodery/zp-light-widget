/*
 * Парсинг сторінки https://www.zoe.com.ua/outage/ (Зaporizhzhya oblenergo).
 * Логіка перенесена з zoe-bot (parser.py): статті <article id=...> з <h2>
 * та <div class="content">, рядки виду «5.1: 03:00 – 08:00, 12:00 – 17:00».
 * Відмінності: тут додатково витягується дата з заголовка («8 ЛИСТОПАДА…»),
 * бо віджету потрібно знати, до якого дня належить графік.
 */

const OUTAGE_URL = 'https://www.zoe.com.ua/outage/';

const NO_SCHEDULE_MARKERS = ['НЕ ЗАПЛАНОВАНІ', 'НЕ ПЛАНУЮТЬСЯ'];
const BUSINESS_TITLE_MARKERS = ['ПРОМИСЛОВОСТ', 'БІЗНЕС'];
const BUSINESS_TEXT_MARKERS = ['НЕ СТОСУЮТЬСЯ НАСЕЛЕННЯ'];

const MONTHS = {
  'січня': 1, 'лютого': 2, 'березня': 3, 'квітня': 4, 'травня': 5, 'червня': 6,
  'липня': 7, 'серпня': 8, 'вересня': 9, 'жовтня': 10, 'листопада': 11, 'грудня': 12,
};
const TITLE_DATE_RE = /(\d{1,2})\s+(січня|лютого|березня|квітня|травня|червня|липня|серпня|вересня|жовтня|листопада|грудня)/i;
const QUEUE_LINE_RE = /^(\d+(?:\.\d+)?)\s*:\s*(.+)$/;
const RANGE_RE = /(\d{1,2}):(\d{2})\s*[–—-]\s*(\d{1,2}):(\d{2})/g;

const NAMED_ENTITIES = {
  amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: ' ',
  mdash: '—', ndash: '–', laquo: '«', raquo: '»', hellip: '…', rsquo: '’', lsquo: '‘',
};

function decodeEntities(s) {
  return s
    .replace(/&#x([0-9a-f]+);/gi, (_, h) => String.fromCodePoint(parseInt(h, 16)))
    .replace(/&#(\d+);/g, (_, d) => String.fromCodePoint(parseInt(d, 10)))
    .replace(/&([a-z]+);/gi, (m, name) => NAMED_ENTITIES[name.toLowerCase()] ?? m);
}

function stripTags(html) {
  return decodeEntities(
    html
      .replace(/<script[\s\S]*?<\/script>/gi, ' ')
      .replace(/<style[\s\S]*?<\/style>/gi, ' ')
      .replace(/<br\s*\/?>/gi, '\n')
      .replace(/<\/(p|li|div|h\d|tr)>/gi, '\n')
      .replace(/<[^>]+>/g, ' ')
  );
}

function parseMinutes(hh, mm) {
  const h = parseInt(hh, 10), m = parseInt(mm, 10);
  if (h > 24 || m > 59) return null;
  return h * 60 + m; // 24:00 -> 1440
}

function parseQueueLine(rawLine) {
  const m = QUEUE_LINE_RE.exec(rawLine.trim());
  if (!m) return null;
  const queue = m[1];
  const ranges = [];
  RANGE_RE.lastIndex = 0;
  let rm;
  while ((rm = RANGE_RE.exec(m[2])) !== null) {
    const start = parseMinutes(rm[1], rm[2]);
    const end = parseMinutes(rm[3], rm[4]);
    if (start === null || end === null || end <= start) continue;
    ranges.push({ start, end });
  }
  if (ranges.length === 0) return null;
  return { queue, ranges };
}

function titleDate(title) {
  const m = TITLE_DATE_RE.exec(title);
  if (!m) return null;
  const month = MONTHS[m[2].toLowerCase()];
  return { day: parseInt(m[1], 10), month };
}

/** Усі статті сторінки (найновіші — першими, як на сайті). */
function parsePosts(html) {
  const posts = [];
  const articleRe = /<article\b([^>]*)>([\s\S]*?)<\/article>/gi;
  let am;
  while ((am = articleRe.exec(html)) !== null) {
    const attrs = am[1], body = am[2];
    const idM = /\bid\s*=\s*["']?([^"'>\s]+)/i.exec(attrs);
    if (!idM) continue;

    const hM = /<h2[^>]*>([\s\S]*?)<\/h2>/i.exec(body);
    const title = hM ? stripTags(hM[1]).replace(/\s+/g, ' ').trim() : '';
    const cM = /<div[^>]+class\s*=\s*["'][^"']*\bcontent\b[^"']*["'][^>]*>([\s\S]*?)<\/div>/i.exec(body);
    const text = cM
      ? stripTags(cM[1]).split('\n').map((l) => l.replace(/\s+/g, ' ').trim()).filter(Boolean).join('\n')
      : '';

    const upperTitle = title.toUpperCase();
    const upperText = text.toUpperCase();
    const business =
      BUSINESS_TITLE_MARKERS.some((k) => upperTitle.includes(k)) ||
      BUSINESS_TEXT_MARKERS.some((k) => upperText.includes(k));

    const queues = {};
    for (const line of text.split('\n')) {
      const q = parseQueueLine(line);
      if (q && !(q.queue in queues)) queues[q.queue] = q.ranges;
    }

    posts.push({
      id: idM[1],
      title,
      date: titleDate(title),            // { day, month } | null
      noSchedule: NO_SCHEDULE_MARKERS.some((k) => upperText.includes(k)),
      business,
      queues,
    });
  }
  return posts;
}

export { OUTAGE_URL, parsePosts, titleDate };
