using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace ZpLightWidget;

public sealed class Config
{
    public string Queue { get; set; } = "5.1";
    public bool Notify { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = true;
    public bool Autostart { get; set; }

    /** Прозрачність картки, % (10–80). 45 ≈ вигляд за замовчуванням. */
    public int CardTransparency { get; set; } = 45;

    /** Ігровий режим: кліки проходять крізь віджет (Ctrl+Alt+L). */
    public bool GameMode { get; set; }

    /** Міні-режим: компактна пігулка замість повної картки (Ctrl+Alt+M). */
    public bool MiniMode { get; set; }

    /** Через скільки хвилин «спокою» ховати віджет у трей (1–720). */
    public int AutoHideMinutes { get; set; } = 30;

    /** Збережена позиція вікна на екрані. */
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZpLightWidget");
    private static string FilePath => Path.Combine(Dir, "config.json");

    public static Config Load()
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath));
            if (cfg != null)
            {
                cfg.Autostart = GetAutostart();
                return cfg;
            }
        }
        catch { /* немає файлу — дефолти */ }

        // Міграція з версії на Electron (%APPDATA%\zp-light-widget\config.json)
        try
        {
            var oldPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "zp-light-widget", "config.json");
            var old = JsonSerializer.Deserialize<OldConfig>(File.ReadAllText(oldPath));
            if (old?.Queue != null) return new Config { Queue = old.Queue, Notify = old.Notify, AlwaysOnTop = old.AlwaysOnTop, Autostart = GetAutostart() };
        }
        catch { /* не страшно */ }

        return new Config { Autostart = GetAutostart() };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = $"{FilePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* диск/права — переживаємо */ }
    }

    private sealed class OldConfig
    {
        public string? Queue { get; set; }
        public bool Notify { get; set; } = true;
        public bool AlwaysOnTop { get; set; } = true;
    }

    // ── Автозапуск (HKCU Run) ──────────────────────────────────────────────
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ZpLightWidget";

    public static bool GetAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) is string v && v.Length > 0;
    }

    public static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        if (on) k.SetValue(RunValue, $"\"{exe}\"");
        else if (k.GetValue(RunValue) != null) k.DeleteValue(RunValue);
    }
}
