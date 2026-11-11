'use strict';
/* Спільні дані для MCP-сервера: черга з конфіга віджета, спільний кеш,
 * завантаження zoe.com.ua напряму (укр. IP, TLS-фолбэк як у віджеті). */

import fs from 'node:fs';
import path from 'node:path';
import https from 'node:https';
import tls from 'node:tls';
import { parsePosts } from './parser.js';

const APPDATA = process.env.APPDATA
  || (process.env.USERPROFILE ? path.join(process.env.USERPROFILE, 'AppData', 'Roaming') : '.');
const DIR = path.join(APPDATA, 'ZpLightWidget');
const CONFIG_PATH = path.join(DIR, 'config.json');
const CACHE_PATH = path.join(DIR, 'cache.json');

export const OUTAGE_URL = 'https://www.zoe.com.ua/outage/';
export const CACHE_TTL_MS = 10 * 60 * 1000;
export const MAX_HTML_BYTES = 4 * 1024 * 1024;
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
  const posts = cached.Posts.map((p) => {
    const day = Number(p.Day);
    const month = Number(p.Month);
    const validDate = Number.isInteger(day) && day >= 1 && day <= 31 && Number.isInteger(month) && month >= 1 && month <= 12;
    return {
      id: String(p.Id ?? ''),
      title: String(p.Title ?? ''),
      date: validDate ? { day, month } : null,
      noSchedule: !!p.NoSchedule,
      business: !!p.Business,
      queues: Object.fromEntries(Object.entries(p.Queues ?? {}).map(([q, arr]) => [
        q,
        (Array.isArray(arr) ? arr : [])
          .filter((a) => Array.isArray(a) && a.length === 2
            && typeof a[0] === 'number' && typeof a[1] === 'number'
            && a[0] >= 0 && a[1] <= 1440 && a[1] > a[0])
          .map(([s, e]) => ({ start: s, end: e }))
          .sort((a, b) => a.start - b.start),
      ])),
    };
  });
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

/** Пишемо в ТОМУ Ж форматі, що й віджет — обмінюються кешем обидва боки (атомарно). */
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
    const tmp = `${CACHE_PATH}.${process.pid}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify(dto));
    fs.renameSync(tmp, CACHE_PATH);
  } catch { /* кеш не критичен */ }
}

function verifyZoeLeafCert(socket) {
  const cert = socket?.getPeerCertificate?.();
  if (!cert || !cert.subject) return new Error('TLS certificate missing');
  const idErr = tls.checkServerIdentity('www.zoe.com.ua', cert);
  if (idErr) return idErr;
  const nowMs = Date.now();
  const fromMs = Date.parse(cert.valid_from);
  const toMs = Date.parse(cert.valid_to);
  if (Number.isFinite(fromMs) && nowMs < fromMs) return new Error('TLS certificate not yet valid');
  if (Number.isFinite(toMs) && nowMs > toMs) return new Error('TLS certificate expired');
  const issuerCn = String(cert.issuer?.CN || '');
  const issuerOrg = String(cert.issuer?.O || '');
  if (!/Certum|Asseco|Let's Encrypt/i.test(`${issuerCn} ${issuerOrg}`)) {
    return new Error(`Untrusted certificate issuer: ${issuerCn}`);
  }
  return null;
}

function fetchOnce(verify) {
  return new Promise((resolve, reject) => {
    const req = https.get(OUTAGE_URL, {
      rejectUnauthorized: verify,
      headers: { 'User-Agent': UA, Accept: 'text/html', 'Accept-Language': 'uk-UA,uk;q=0.9' },
      timeout: 15000,
    }, (res) => {
      if (!verify) {
        const certErr = verifyZoeLeafCert(res.socket);
        if (certErr) { res.resume(); req.destroy(certErr); return reject(certErr); }
      }
      if (res.statusCode !== 200) { res.resume(); return reject(new Error(`HTTP ${res.statusCode}`)); }
      const chunks = [];
      let total = 0;
      res.on('data', (c) => {
        total += c.length;
        if (total > MAX_HTML_BYTES) {
          req.destroy(new Error('HTTP response exceeds maximum allowed size'));
          return;
        }
        chunks.push(c);
      });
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
    const code = String(err?.code || '');
    const incompleteChain =
      code === 'UNABLE_TO_VERIFY_LEAF_SIGNATURE' ||
      code === 'UNABLE_TO_GET_ISSUER_CERT' ||
      code === 'UNABLE_TO_GET_ISSUER_CERT_LOCALLY' ||
      /unable to verify the first certificate|unable to get local issuer certificate/i.test(String(err));
    if (!incompleteChain) throw err;
    // Неполная цепочка промежуточного сертификата zoe.com.ua — проверяем домен, срок и издателя вручную
    return await fetchOnce(false);
  }
}

let mem = null; // { posts, fetchedAt }
let fetching = null;

/** Актуальные посты: спільний кеш → при протуханні сам качає сторінку. */
export async function getData() {
  if (!process.env.ZP_WIDGET_MOCK) {
    const disk = readWidgetCache();
    if (disk && (!mem || !mem.fetchedAt || (disk.fetchedAt && disk.fetchedAt > mem.fetchedAt))) {
      mem = disk;
    }
  }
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
