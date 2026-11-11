'use strict';
/* Тест MCP-сервера: шлёт initialize → tools/list → tools/call через stdio. */
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const defaultFixture = path.join(__dirname, 'fixtures', 'outage.html');
const nowArg = process.argv[2] || '';
const mockEnv = process.env.ZP_WIDGET_MOCK
  || (nowArg && fs.existsSync(defaultFixture) ? defaultFixture : '');
const calls = [
  { id: 10, method: 'tools/call', params: { name: 'get_outage_status', arguments: {} } },
  { id: 11, method: 'tools/call', params: { name: 'plan_work_block', arguments: { task: 'refactor auth module + tests', estimated_minutes: 45 } } },
  { id: 12, method: 'tools/call', params: { name: 'plan_work_block', arguments: { task: 'quick fix + commit', estimated_minutes: 15 } } },
  { id: 13, method: 'tools/call', params: { name: 'list_power_windows', arguments: { min_minutes: 60 } } },
];

const child = spawn(process.execPath, [path.join(__dirname, 'server.js')], {
  env: {
    ...process.env,
    ...(mockEnv ? { ZP_WIDGET_MOCK: mockEnv } : {}),
    ...(nowArg ? { ZP_WIDGET_NOW: nowArg } : {}),
  },
  stdio: ['pipe', 'pipe', 'pipe'],
});

let buf = '';
const pending = new Map();
child.stdout.on('data', (chunk) => {
  buf += chunk.toString();
  let idx;
  while ((idx = buf.indexOf('\n')) >= 0) {
    const line = buf.slice(0, idx).trim();
    buf = buf.slice(idx + 1);
    if (!line) continue;
    try {
      const msg = JSON.parse(line);
      if (msg.id && pending.has(msg.id)) {
        pending.get(msg.id)(msg);
        pending.delete(msg.id);
      }
    } catch { /* не JSON — игнор */ }
  }
});
child.stderr.on('data', (e) => process.stderr.write('[srv] ' + e));

function request(id, method, params) {
  return new Promise((resolve) => {
    pending.set(id, resolve);
    child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
  });
}

const done = (code) => { child.kill(); process.exit(code); };

const init = await request(1, 'initialize', {
  protocolVersion: '2024-11-05',
  capabilities: {},
  clientInfo: { name: 'mcp-test', version: '0.0.1' },
});
console.log('server:', init.result?.serverInfo?.name, init.result?.serverInfo?.version);
child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

const list = await request(2, 'tools/list', {});
console.log('tools:', list.result?.tools?.map((t) => t.name).join(', '));

for (const c of calls) {
  const r = await request(c.id, c.method, c.params);
  if (r.error) { console.log(`\n=== ${c.params.name}: ERROR`, r.error); continue; }
  const text = r.result?.content?.[0]?.text ?? '';
  console.log(`\n=== ${c.params.name} ===`);
  console.log(text.length > 1400 ? text.slice(0, 1400) + '\n…(обрезано)' : text);
}
done(0);
