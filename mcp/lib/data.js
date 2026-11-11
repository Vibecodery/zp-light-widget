'use strict';
/* Спільні дані для MCP-сервера: черга з конфіга віджета, спільний кеш,
 * завантаження zoe.com.ua напряму (укр. IP, TLS-фолбэк як у віджеті). */

import fs from 'node:fs';
import path from 'node:path';
import https from 'node:https';
import { parsePosts } from './parser.js';

const APPDATA = process.env.APPDATA
  || (process.env.USERPROFILE ? path.join(process.env.USERPROFILE, 'AppData', 'Roaming') : '.');
const DIR = path.join(APPDATA, 'ZpLightWidget');
const CONFIG_PATH = path.join(DIR, 'config.json');
const CACHE_PATH = path.join(DIR, 'cache.json');

export const OUTAGE_URL = 'https://www.zoe.com.ua/outage/';
export const CACHE_TTL_MS = 10 * 60 * 1000;
export const UA = 'ZpLightMcp/1.0 (+zoe.com.ua outage schedule reader)';

export function parseNowOverride() {
  const m = /(\d{4})-(\d{2})-(\d{2}) (\d{2}):(\d{2})(?::(\d{2}))?/.exec(process.env.ZP_WIDGET_NOW || '');
  if (!m) return null;
  return new Date(+m[1], +m[2] - 1, +m[3], +m[4], +m[5], +(m[6] || 0));
}

export function nowLocal() {
  const o = parseNowOverride();
  return o ?? new Date();
}

export function loadQueue() {
  try {
    const cfg = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8'));
    if (/^\d{1,2}(\.\d)?$/.test(String(cfg.Queue || ''))) return String(cfg.Queue);
  } catch { /* дефолт */ }
  return '5.1';
}

/** Кеш віджета (PascalCase DTO) → посты в формате logic.js */
function widgetCacheToPosts(cached) {
  if (!cached || !Array.isArray(cached.Posts)) return null;
  const posts = cached.Posts.map((p) => ({
    id: String(p.Id ?? ''),
    title: String(p.Title ?? ''),
    date: p.Day && p.Month ? { day: p.Day, month: p.Month } : null,
    noSchedule: !!p.NoSchedule,
    business: !!p.Business,
    queues: Object.fromEntries(Object.entries(p.Queues ?? {}).map(([q, arr]) => [
      q,
      (Array.isArray(arr) ? arr : [])
        .filter((a) => Array.isArray(a) && a.length === 2)
        .map(([s, e]) => ({ start: s, end: e })),
    ])),
  }));
  const fetchedAt = cached.FetchedAtMs ? new Date(cached.FetchedAtMs) : null;
  return { posts, fetchedAt };
}

export function readWidgetCache() {
  try {
    return widgetCacheToPosts(JSON.parse(fs.readFileSync(CACHE_PATH, 'utf8')));
  } catch {
    return null;
  }
}

/** Пишемо в ТОМУ Ж форматі, що й віджет — обмінюються кешем обидва боки. */
export function saveWidgetCache(posts, fetchedAt) {
  try {
    const dto = {
      FetchedAtMs: fetchedAt.getTime(),
      Posts: posts.map((p) => ({
        Id: p.id,
        Title: p.title,
        Day: p.date ? p.date.day : null,
        Month: p.date ? p.date.month : null,
        NoSchedule: p.noSchedule,
        Business: p.business,
        Queues: Object.fromEntries(Object.entries(p.queues).map(([q, ivs]) => [
          q,
          ivs.map((iv) => [iv.start, iv.end]),
        ])),
      })),
    };
    fs.mkdirSync(DIR, { recursive: true });
    fs.writeFileSync(CACHE_PATH, JSON.stringify(dto));
  } catch { /* кеш не критичен */ }
}

function fetchOnce(verify) {
  return new Promise((resolve, reject) => {
    const req = https.get(OUTAGE_URL, {
      rejectUnauthorized: verify,
      headers: { 'User-Agent': UA, Accept: 'text/html', 'Accept-Language': 'uk-UA,uk;q=0.9' },
      timeout: 15000,
    }, (res) => {
      if (res.statusCode !== 200) { res.resume(); return reject(new Error(`HTTP ${res.statusCode}`)); }
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    });
    req.on('timeout', () => req.destroy(new Error('timeout')));
    req.on('error', reject);
  });
}

export async function fetchHtml() {
  try {
    return await fetchOnce(true);
  } catch (err) {
    const tls = /certificate|CERT|TLS|SSL|self-signed|unable to verify/i.test(String(err));
    if (!tls) throw err;
    // Неполный цепочка сертификата zoe.com.ua — читаем без проверки (как виджет)
    return await fetchOnce(false);
  }
}

let mem = null; // { posts, fetchedAt }
let fetching = null;

/** Актуальные посты: спільний кеш → при протуханні сам качає сторінку. */
export async function getData() {
  if (!mem) mem = readWidgetCache();
  const now = nowLocal();
  const ageMs = mem && mem.fetchedAt ? Math.abs(now - mem.fetchedAt) : Infinity;

  if (!mem || ageMs > CACHE_TTL_MS) {
    if (process.env.ZP_WIDGET_MOCK) {
      try {
        const html = fs.readFileSync(path.resolve(process.env.ZP_WIDGET_MOCK), 'utf8');
        const posts = parsePosts(html);
        if (posts.length) mem = { posts, fetchedAt: now };
      } catch { /* mock не знайдено */ }
    } else if (!fetching) {
      fetching = (async () => {
        try {
          const html = await fetchHtml();
          const posts = parsePosts(html);
          if (posts.length) {
            const fetchedAt = new Date();
            mem = { posts, fetchedAt };
            saveWidgetCache(posts, fetchedAt);
          }
        } catch { /* старий кеш краще за нічого */ }
        finally { fetching = null; }
      })();
    }
    if (fetching) await fetching;
  }
  return mem ?? { posts: [], fetchedAt: null };
}
