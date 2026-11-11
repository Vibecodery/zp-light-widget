# ZP Light MCP — сервер графика отключений для AI-клиентов

MCP-сервер (stdio), который даёт любому AI-клиенту (Claude Desktop, ZCode,
Cursor, Windsurf, VS Code…) знание о графике отключений света (Запоріжжя,
zoe.com.ua, твоя очередь) и инструменты планировать работу блоками так,
чтобы успевать до отключения и не терять прогресс.

## Подключение

Команда запуска: `node <путь>\server.js` (нужен Node.js 18+).
Путь по умолчанию: `<путь>\zp-light-widget\mcp\server.js`

### ZCode / Claude Code

В корне проекта создай `.mcp.json`:

```json
{
  "mcpServers": {
    "zp-light": {
      "command": "node",
      "args": ["C:\\path\\to\\zp-light-widget\\mcp\\server.js"]
    }
  }
}
```

или одной командой: `claude mcp add zp-light -- node "C:\path\to\zp-light-widget\mcp\server.js"`

### Claude Desktop

`%APPDATA%\Claude\claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "zp-light": {
      "command": "node",
      "args": ["C:\\path\\to\\zp-light-widget\\mcp\\server.js"]
    }
  }
}
```

### Cursor / Windsurf / VS Code (MCP-совместимые)

Тот же JSON-блок `{"mcpServers": { "zp-light": {...} }}` в их mcp.json.

## Инструменты

| Tool | Что даёт |
|---|---|
| `get_outage_status` | Свет сейчас вкл/выкл; минут до отключения/включения; `urgency` (safe/notice/warning/critical/off); интервалы сегодня/завтра; совет |
| `plan_work_block` | **Главный**: «успею ли я сделать задачу на N минут до отключения?» → fits, дедлайн, чекпоинты сохранения, частичный кусок, следующее окно |
| `list_power_windows` | Все «окна света» вперёд с длительностями — под задачу любой длины |
| `get_schedule` | Сырой график сегодня/завтра + свежесть данных |

Prompt `plan-around-outage` — готовый шаблон запроса «спланируй задачу с учётом
отключений» (чекпоинты, буфер, запасной план).

## Как это работает

- Данные берутся из кеша виджета (`%APPDATA%\ZpLightWidget\cache.json`) —
  виджет и MCP-сервер обмениваются одним кешем.
- Если виджет не запущен и кеш устарел (>10 мин) — сервер сам читает
  zoe.com.ua (украинский IP, TLS-фолбэк как у виджета) и обновляет кеш.
- Очередь берётся из настроек виджета (`config.json` → `Queue`).

## Тест

```bash
node test-client.mjs                     # живые данные
node test-client.mjs "2025-11-08 11:20"  # симуляция времени
```
