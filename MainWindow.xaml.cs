using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace ZpLightWidget;

public partial class MainWindow : Window
{
    private Config _cfg = Config.Load();
    private List<OutagePost> _posts = new();
    private bool _online;
    private string? _error;
    private DateTime? _fetchedAt;
    private bool _cleanedUp;
    private readonly HashSet<string> _notified = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);

    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly System.Timers.Timer _notifTimer = new(20_000) { AutoReset = true };
    private readonly DispatcherTimer _calmTimer = new(); // сховати після N хв «спокою»

    private bool _shown = true; // факт видимости окна (надежнее WPF IsVisible)
    private string _lastSig = "\0"; // подпись важливого стану (режим + інтервали черги)
    private string _lastMode = "";
    private bool _autoHidden;       // сховано автоматично (можна показувати знову)

    private WinForms.NotifyIcon? _tray;

    private readonly string? _mockPath = Environment.GetEnvironmentVariable("ZP_WIDGET_MOCK");
    private readonly DateTime? _nowOverride = ParseNowOverride(Environment.GetEnvironmentVariable("ZP_WIDGET_NOW"));
    private readonly string? _shotPath = Environment.GetEnvironmentVariable("WIDGET_SHOT");

    private string _theme = "";
    private string _chipsKey = "\0";
    private string _lastSnapshot = "\0";
    private bool _pulseActive;
    private Color _accent = Color.FromRgb(0x3D, 0xDC, 0x97);
    private Color _accent2 = Color.FromRgb(0x5E, 0xEA, 0xD4);

    private static DateTime? ParseNowOverride(string? s)
    {
        var m = Regex.Match(s ?? "", @"(\d{4})-(\d{2})-(\d{2}) (\d{2}):(\d{2})(?::(\d{2}))?");
        if (!m.Success) return null;
        return new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
            int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), m.Groups[6].Success ? int.Parse(m.Groups[6].Value) : 0);
    }

    private DateTime Now() => _nowOverride ?? DateTime.Now;

    public MainWindow()
    {
        InitializeComponent();
        Topmost = _cfg.AlwaysOnTop;
        if (_cfg.MiniMode) ApplyMiniModeVisual(); // старт одразу в міні-пігулці, без мерехтіння
        RestoreWindowPosition();
        Loaded += OnLoaded;
        Closing += (_, _) => Cleanup();
        MouseLeftButtonDown += (_, e) =>
        {
            if (SettingsPanel.Visibility == Visibility.Visible) return;
            if (e.ClickCount == 2) { ToggleMiniMode(); return; } // подвійний клік — згорнути/розгорнути
            try
            {
                DragMove();
                SaveWindowPosition();
            }
            catch { /* вікно може бути приховано */ }
        };
        BlobsHost.SizeChanged += (_, _) =>
            BlobsHost.Clip = new RectangleGeometry(
                new Rect(0, 0, BlobsHost.ActualWidth, BlobsHost.ActualHeight), 29, 29);
        MiniHost.SizeChanged += (_, _) =>
            MiniHost.Clip = new RectangleGeometry(
                new Rect(0, 0, MiniHost.ActualWidth, MiniHost.ActualHeight), 17, 17);
        _calmTimer.Tick += (_, _) =>
        {
            _calmTimer.Stop();
            if (_shown && (_lastMode == "calm" || _lastMode == "no-info"))
            {
                EvLog("auto-HIDE");
                _shown = false;
                Visibility = Visibility.Hidden;
                _autoHidden = true;
                _uiTimer.Stop();
                Native.TrimWorkingSet();
            }
        };
    }

    // ── Життєвий цикл ───────────────────────────────────────────────────────
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Без DWM-acrylic: SetWindowRgn не діє на layered-вікна (AllowsTransparency),
        // тож квадратні кути розмиття все одно визирали б. Скло тут — напівпрозоре
        // тонування + рідкі барви, кути ідеально прозорі самі собою.

        RegisterGameHotkey();
        CreateTray();
        SyncSettingsUI();
        ApplyCardBackground();
        ApplyGameMode();

        // Перемикачі налаштувань. Checked/Unchecked (а не Click): вони спрацьовують
        // і від миші, і від UIA/клавіатури; guard прибирає зайві цикли від
        // програмного SyncSettingsUI.
        SwNotify.Checked += (_, _) => { if (!_cfg.Notify) SetNotify(true); };
        SwNotify.Unchecked += (_, _) => { if (_cfg.Notify) SetNotify(false); };
        SwTop.Checked += (_, _) => { if (!_cfg.AlwaysOnTop) SetTop(true); };
        SwTop.Unchecked += (_, _) => { if (_cfg.AlwaysOnTop) SetTop(false); };
        SwAuto.Checked += (_, _) => { if (!Config.GetAutostart()) SetAutostart(true); };
        SwAuto.Unchecked += (_, _) => { if (Config.GetAutostart()) SetAutostart(false); };
        SwGame.Checked += (_, _) => { if (!_cfg.GameMode) SetGameMode(true); };
        SwGame.Unchecked += (_, _) => { if (_cfg.GameMode) SetGameMode(false); };

        OpacitySlider.ValueChanged += (_, _) =>
        {
            _cfg.CardTransparency = (int)Math.Round(OpacitySlider.Value);
            ApplyCardBackground();
            OpacityValue.Text = $"{_cfg.CardTransparency}%";
        };
        OpacitySlider.AddHandler(
            System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
            new System.Windows.Controls.Primitives.DragCompletedEventHandler(
                (_, _) => _cfg.Save()));

        // Одразу показуємо кешований графік (якщо є), поки йде перше завантаження
        if (ScheduleCache.Load() is { } cached)
        {
            _posts = cached.Posts;
            _fetchedAt = cached.FetchedAt;
        }

        _uiTimer.Tick += (_, _) => Paint();
        _uiTimer.Start();

        _notifTimer.Elapsed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            CheckNotifications();
            if (!_autoHidden || _posts.Count == 0) return;
            UpdateRelevance(OutageLogic.ComputeState(_posts, _cfg.Queue, Now()));
        });
        _notifTimer.Start();
        _calmTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_cfg.AutoHideMinutes, 1, 720));
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _ = Task.Run(FetchLoopAsync);

        if (Environment.GetEnvironmentVariable("ZP_WIDGET_SETTINGS") == "1")
            SettingsPanel.Visibility = Visibility.Visible;

        if (_shotPath != null)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4200) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                TakeShot();
            };
            t.Start();
        }

        // Після старту JIT підвісує метадані — повертаємо пам'ять системі
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Native.TrimWorkingSet());
    }

    // ── Ігровий режим (click-through) + глобальні хоткеї ────────────────────
    private const int HOTKEY_ID = 0x5A1C;       // Ctrl+Alt+L — ігровий режим
    private const int HOTKEY_MINI_ID = 0x5A1D;  // Ctrl+Alt+M — міні-режим
    private const int WM_HOTKEY = 0x0312;
    private bool _hotkeyRegistered;
    private bool _miniHotkeyRegistered;

    private IntPtr Hwnd =>
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();

    private void RegisterGameHotkey()
    {
        var hwnd = Hwnd;
        var source = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
        _hotkeyRegistered = Native.TryRegisterHotKey(hwnd, HOTKEY_ID, Native.MOD_CONTROL | Native.MOD_ALT, 0x4C /*L*/);
        _miniHotkeyRegistered = Native.TryRegisterHotKey(hwnd, HOTKEY_MINI_ID, Native.MOD_CONTROL | Native.MOD_ALT, 0x4D /*M*/);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            if (wParam.ToInt32() == HOTKEY_ID) { ToggleGameMode(); handled = true; }
            else if (wParam.ToInt32() == HOTKEY_MINI_ID) { ToggleMiniMode(); handled = true; }
        }
        return IntPtr.Zero;
    }

    /** Кліки проходять крізь віджет лише коли панель налаштувань закрита. */
    private void ApplyGameMode()
    {
        bool active = _cfg.GameMode && SettingsPanel.Visibility != Visibility.Visible;
        Native.SetClickThrough(Hwnd, active);
        GameBadge.Visibility = _cfg.GameMode ? Visibility.Visible : Visibility.Collapsed;
        SwGame.IsChecked = _cfg.GameMode;
    }

    private void ToggleGameMode()
    {
        _cfg.GameMode = !_cfg.GameMode;
        _cfg.Save();
        ApplyGameMode();
        RebuildTrayMenu();
    }

    private void SetGameMode(bool v)
    {
        _cfg.GameMode = v;
        _cfg.Save();
        ApplyGameMode();
        RebuildTrayMenu();
    }

    // ── Міні-режим ──────────────────────────────────────────────────────────
    private const double NORMAL_W = 412, NORMAL_H = 292;
    private const double MINI_W = 152, MINI_H = 54;

    private void ToggleMiniMode() => SetMiniMode(!_cfg.MiniMode);

    private void SetMiniMode(bool mini)
    {
        _cfg.MiniMode = mini;
        _cfg.Save();
        ApplyMiniMode();
        RebuildTrayMenu();
    }

    /** Розмір вікна + видима картка. Викликається і з конструктора. */
    private void ApplyMiniModeVisual()
    {
        bool mini = _cfg.MiniMode;
        MiniCard.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        Card.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        Width = mini ? MINI_W : NORMAL_W;
        Height = mini ? MINI_H : NORMAL_H;
    }

    private void ApplyMiniMode()
    {
        ApplyMiniModeVisual();
        Paint(); // snapshot враховує режим → перемалює
    }

    // ── Авто-схованка / авто-показ ──────────────────────────────────────────
    /** Підпис «важливого» стану: режим + інтервали черги сьогодні/завтра.
     *  Зміни решти (заголовки, секунди) не вважаються новиною. */
    private static string RelSig(WidgetState st) =>
        $"{st.Mode}|{IvsSig(st.Today)}|{IvsSig(st.Tomorrow)}|{(st.Today?.NoSchedule ?? false)}";

    private static string IvsSig(DayInfo? d) =>
        d?.Intervals == null ? "-" : string.Join(",", d.Intervals.Select(i => $"{i.Start}-{i.End}"));

    /** Викликається з Paint (видиме вікно) і з 20-сек таймера (поки сховано). */
    private void UpdateRelevance(WidgetState st)
    {
        string sig = RelSig(st);
        if (sig == _lastSig) { SyncCalmTimer(st); return; }
        bool wasRelevant = _lastMode is "armed" or "off";
        _lastSig = sig;
        _lastMode = st.Mode;

        // Віджет сховано автоматично, але сталося щось важливе — показуємо знову
        if (_autoHidden && (st.Mode is "armed" or "off" || wasRelevant))
        {
            _autoHidden = false;
            EvLog("auto-SHOW " + st.Mode);
            _shown = true;
            Visibility = Visibility.Visible;
            _uiTimer.Start();
            Paint();
            Balloon(
                st.Mode == "off" ? "🔴 Світло вимкнули"
                : st.Mode == "armed" ? "⚡ " + st.Headline
                : "💡 " + st.Headline,
                st.Sub);
        }
        SyncCalmTimer(st);
    }

    private void SyncCalmTimer(WidgetState st)
    {
        if (st.Mode is "calm" or "no-info")
        {
            if (_shown && !_calmTimer.IsEnabled)
            {
                EvLog($"calm timer started ({_calmTimer.Interval.TotalMinutes} min)");
                _calmTimer.Start();
            }
        }
        else
        {
            if (_calmTimer.IsEnabled) EvLog("calm timer stopped (relevant state)");
            _calmTimer.Stop();
        }
    }

    private const long MaxLogBytes = 256 * 1024;
    private const long MaxHttpBytes = 4 * 1024 * 1024;

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = ValidateZoeCertificate,
            },
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = MaxHttpBytes,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZpLightWidget/1.1 (+zoe.com.ua outage schedule reader)");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk-UA,uk;q=0.9");
        return client;
    }

    /** Дозволяємо або валідний сертифікат, або неповний ланцюг (PartialChain) тільки для чинного сертифіката zoe.com.ua від відомого CA. */
    private static bool ValidateZoeCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None) return true;
        if ((sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            return false; // забороняємо NameMismatch та NotAvailable
        if (certificate is not X509Certificate2 cert2) return false;
        var now = DateTime.Now;
        if (now < cert2.NotBefore || now > cert2.NotAfter) return false;
        if (!cert2.Subject.Contains("zoe.com.ua", StringComparison.OrdinalIgnoreCase)) return false;
        if (!cert2.Issuer.Contains("Certum", StringComparison.OrdinalIgnoreCase)
            && !cert2.Issuer.Contains("Asseco", StringComparison.OrdinalIgnoreCase)
            && !cert2.Issuer.Contains("Let's Encrypt", StringComparison.OrdinalIgnoreCase))
            return false;
        if (chain != null)
        {
            foreach (var status in chain.ChainStatus)
            {
                const X509ChainStatusFlags allowed = X509ChainStatusFlags.PartialChain
                    | X509ChainStatusFlags.UntrustedRoot
                    | X509ChainStatusFlags.RevocationStatusUnknown
                    | X509ChainStatusFlags.OfflineRevocation;
                if ((status.Status & ~allowed) != X509ChainStatusFlags.NoError)
                    return false;
            }
        }
        return true;
    }

    private static void EvLog(string line)
    {
        Console.WriteLine("[ev] " + line);
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZpLightWidget");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "events-debug.log");
            var fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length > MaxLogBytes)
            {
                var bak = logPath + ".old";
                File.Move(logPath, bak, overwrite: true);
            }
            File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} {line}\n");
        }
        catch { }
    }

    private void TakeShot()
    {
        try
        {
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
            rtb.Render(this);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(_shotPath!);
            enc.Save(fs);
            Console.WriteLine("[shot] " + _shotPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[shot] " + ex.Message);
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private void RestoreWindowPosition()
    {
        if (!_cfg.WindowLeft.HasValue || !_cfg.WindowTop.HasValue) return;
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = Math.Max(minX, minX + SystemParameters.VirtualScreenWidth - Width);
        double maxY = Math.Max(minY, minY + SystemParameters.VirtualScreenHeight - Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Clamp(_cfg.WindowLeft.Value, minX, maxX);
        Top = Math.Clamp(_cfg.WindowTop.Value, minY, maxY);
    }

    private void SaveWindowPosition()
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top)) return;
        _cfg.WindowLeft = Math.Round(Left);
        _cfg.WindowTop = Math.Round(Top);
        _cfg.Save();
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            Dispatcher.BeginInvoke(() => { Paint(); RefreshNow(); });
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _cts.Cancel();
        _notifTimer.Stop();
        _uiTimer.Stop();
        _calmTimer.Stop();
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                Native.UnregisterHotKeyId(hwnd, HOTKEY_ID);
                Native.UnregisterHotKeyId(hwnd, HOTKEY_MINI_ID);
            }
        }
        catch { /* вікно може бути знищено */ }
        _tray?.Dispose();
        _tray = null;
        if (double.IsFinite(Left) && double.IsFinite(Top))
        {
            _cfg.WindowLeft = Math.Round(Left);
            _cfg.WindowTop = Math.Round(Top);
        }
        _cfg.Save();
    }

    // ── Завантаження графіка ────────────────────────────────────────────────
    private async Task FetchLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            await CheckOnceAsync();
            try { await _refreshSignal.WaitAsync(TimeSpan.FromMinutes(5), _cts.Token); }
            catch (OperationCanceledException) { break; }
            catch { /* таймаут — черговий цикл */ }
        }
    }

    private async Task CheckOnceAsync()
    {
        try
        {
            string html;
            if (_mockPath != null)
            {
                html = await File.ReadAllTextAsync(_mockPath, _cts.Token);
            }
            else
            {
                html = await FetchHtmlAsync(_cts.Token);
            }
            var parsed = OutageParser.Parse(html);
            if (parsed.Count == 0) throw new Exception("на сторінці немає статей");
            _posts = parsed;
            _online = true;
            _error = null;
            _fetchedAt = DateTime.Now;
            ScheduleCache.Save(_posts, _fetchedAt.Value);
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            _online = false;
            _error = ex.Message;
        }
        await Dispatcher.BeginInvoke(() => { Paint(); CheckNotifications(); });
    }

    private async Task<string> FetchHtmlAsync(CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= 3 && !_cts.IsCancellationRequested; attempt++)
        {
            try
            {
                var bytes = await SharedHttp.GetByteArrayAsync(OutageParser.OutageUrl, ct);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex)
            {
                last = ex;
                try { await Task.Delay(1200 * attempt, ct); } catch (OperationCanceledException) { break; }
            }
        }
        throw last ?? new Exception("fetch failed");
    }

    // ── Сповіщення ──────────────────────────────────────────────────────────
    private void CheckNotifications()
    {
        if (!_cfg.Notify || _posts.Count == 0 || _tray == null) return;
        var baseNow = Now();
        foreach (var ev in OutageLogic.UpcomingEvents(_posts, _cfg.Queue, baseNow))
        {
            var target = baseNow.Date.AddDays(ev.IsToday ? 0 : 1).AddMinutes(ev.AtMin);
            string key = $"{ev.Type}:{target.Ticks}";
            double minsLeft = (target - baseNow).TotalMinutes;
            if (ev.Type == "start" && minsLeft is > 0 and <= 10 && _notified.Add(key))
            {
                Balloon("⚡ Світло скоро вимкнуть",
                    $"Черга {_cfg.Queue}: о {FmtHM(ev.AtMin)} (за ~{Math.Max(1, (int)Math.Round(minsLeft))} хв)");
            }
            if (ev.Type == "end" && minsLeft is <= 0 and >= -1.5 && _notified.Add(key))
            {
                Balloon("💡 Світло дали", $"Черга {_cfg.Queue}: електропостачання відновлено");
            }
        }
        if (_notified.Count > 100) _notified.Clear();
    }

    private void Balloon(string title, string text)
    {
        try { _tray?.ShowBalloonTip(8000, title, text, WinForms.ToolTipIcon.None); } catch { }
    }

    private static string FmtHM(int min) => $"{min / 60 % 24:00}:{min % 60:00}";
    private static string FmtClock(DateTime d) => $"{d.Hour:00}:{d.Minute:00}";

    private static string FmtCountdown(int? sec)
    {
        if (sec == null) return "--:--:--";
        return $"{sec / 3600:00}:{sec % 3600 / 60:00}:{sec % 60:00}";
    }

    // ── Тема ────────────────────────────────────────────────────────────────
    private static (Color b1, Color b2, Color b3, Color accent, Color accent2) ColorsFor(string t) => t switch
    {
        "soon" => (FromHex("#FF9D3D"), FromHex("#FF5D6C"), FromHex("#FFD54D"), FromHex("#FFB14D"), FromHex("#FF7D6B")),
        "off"  => (FromHex("#FF4545"), FromHex("#FF8A3D"), FromHex("#E0306A"), FromHex("#FF7A5C"), FromHex("#FFB04D")),
        "calm" => (FromHex("#17B877"), FromHex("#0EA5E9"), FromHex("#7ED957"), FromHex("#3DDC97"), FromHex("#5EEAD4")),
        "no-info" => (FromHex("#47557A"), FromHex("#5B6B94"), FromHex("#3D4A6B"), FromHex("#9DB0D6"), FromHex("#C0CBE8")),
        "loading" => (FromHex("#3A4470"), FromHex("#4A3A80"), FromHex("#2C3560"), FromHex("#8EA6E8"), FromHex("#B39DF0")),
        _ => (FromHex("#2E64FF"), FromHex("#8A4DFF"), FromHex("#1FB6C9"), FromHex("#6EA8FF"), FromHex("#A88BFF")),
    };

    private static Color FromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private void ApplyTheme(string theme, int? remainingSec)
    {
        bool continuous = theme is "armed" or "soon";
        if (!continuous && theme == _theme) return;
        _theme = theme;

        (Color b1, Color b2, Color b3, Color accent, Color accent2) cols;
        bool pulse;
        if (continuous)
        {
            // Світлофор: зелений → жовтий → помаранчевий → червоний (вікно 2 год)
            cols = ColorsForPressure(remainingSec);
            pulse = remainingSec is int r && r <= 15 * 60;
        }
        else
        {
            cols = ColorsFor(theme);
            pulse = false;
        }
        _accent = cols.accent;
        _accent2 = cols.accent2;

        Anim(B1a, ScaleAlpha(cols.b1, 0xD9)); Anim(B1m, ScaleAlpha(cols.b1, 0x66)); Anim(B1b, Translucent(cols.b1));
        Anim(B2a, ScaleAlpha(cols.b2, 0xD9)); Anim(B2m, ScaleAlpha(cols.b2, 0x66)); Anim(B2b, Translucent(cols.b2));
        Anim(B3a, ScaleAlpha(cols.b3, 0x8C)); Anim(B3m, ScaleAlpha(cols.b3, 0x33)); Anim(B3b, Translucent(cols.b3));
        Anim(MBa, ScaleAlpha(cols.b1, 0xD9)); Anim(MBm, ScaleAlpha(cols.b1, 0x66)); Anim(MBb, Translucent(cols.b1));
        Anim(RingStop1, cols.accent); Anim(RingStop2, cols.accent2);
        Anim(MiniStop1, cols.accent); Anim(MiniStop2, cols.accent2);
        RingGlow.Color = cols.accent;
        MiniGlow.Color = cols.accent;
        BoltGlow.Color = cols.accent;
        DoneBtn.Background = new LinearGradientBrush(cols.accent, cols.accent2, 0);

        // Пульс кільця в останні 15 хв (тільки перемикання стану, не кожен тік)
        if (pulse != _pulseActive)
        {
            _pulseActive = pulse;
            RingGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
            if (pulse)
            {
                var anim = new DoubleAnimation(0.45, 1.0, TimeSpan.FromSeconds(1.4))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase(),
                };
                Timeline.SetDesiredFrameRate(anim, 10);
                RingGlow.BeginAnimation(DropShadowEffect.OpacityProperty, anim);
            }
        }
    }

    /** Тиск часу: 1.0 — відключення ось-ось, 0.0 — ≥2 год запасу. */
    private static (Color, Color, Color, Color, Color) ColorsForPressure(int? remainingSec)
    {
        double p = 0;
        if (remainingSec is int r) p = Math.Clamp(1 - r / 7200.0, 0, 1);
        var calm = ColorsFor("calm");   // позитив
        var red = ColorsFor("off");     // тривога
        return (
            ShiftToward(calm.Item1, red.Item1, p),
            ShiftToward(calm.Item2, red.Item2, p),
            ShiftToward(calm.Item3, red.Item3, p),
            ShiftToward(calm.Item4, red.Item4, p),
            ShiftToward(calm.Item5, red.Item5, p));
    }

    private static Color ShiftToward(Color from, Color to, double p)
    {
        var (h1, s1, v1) = ToHsv(from);
        var (h2, s2, v2) = ToHsv(to);
        double down = ((h1 - h2) % 360 + 360) % 360; // рух hue вниз: зелений → жовтий → червоний
        return FromHsv(h1 - down * p, s1 + (s2 - s1) * p, v1 + (v2 - v1) * p);
    }

    private static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double d = max - min, h = 0;
        if (d > 0)
        {
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
        }
        if (h < 0) h += 360;
        return (h, max == 0 ? 0 : d / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - c;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static Color Translucent(Color c) => Color.FromArgb(0, c.R, c.G, c.B);

    private static Color ScaleAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static void Anim(GradientStop stop, Color to) =>
        stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(900)));

    private void StartDrift()
    {
        // Дрейф барв вимкнено заради нульового CPU: кольори живуть у статичних
        // градієнтах, «рідке скло» читається і без анімації. Пульс кільця
        // (тільки в стані «менше 15 хв») лишається — він на 10 fps.
    }

    private void StopDrift()
    {
        foreach (var t in new[] { B1T, B2T, B3T })
        {
            t.BeginAnimation(TranslateTransform.XProperty, null);
            t.BeginAnimation(TranslateTransform.YProperty, null);
        }
    }

    // ── Малювання ───────────────────────────────────────────────────────────
    private void Paint()
    {
        bool failed = !_online && _fetchedAt != null;
        // офлайн = вже щось отримували, але останній запит не вдався
        bool offline = failed;
        WidgetState st;
        if (_posts.Count > 0)
        {
            st = OutageLogic.ComputeState(_posts, _cfg.Queue, Now());
        }
        else
        {
            st = new WidgetState
            {
                Mode = "loading", Theme = "loading", RingProgress = 0, Label = "очікування",
                Headline = failed ? "Немає зв'язку" : "Завантаження графіка…",
                Sub = failed ? (_error ?? "перевіряю мережу") : "зчитую zoe.com.ua",
            };
        }

        // Рендеримо лише якщо щось змінилось (в простії — нуль перемальовок)
        UpdateRelevance(st);
        var snapshot =
            $"{st.Mode}|{st.Theme}|{st.RemainingSec}|{st.Label}|{st.Headline}|{st.Sub}|" +
            $"{st.RingProgress:F3}|{offline}|{(_fetchedAt?.ToString("HH:mm") ?? "-")}|{NetDot.Opacity:F1}|" +
            $"{(MiniCard.Visibility == Visibility.Visible ? "M" : "C")}";
        if (snapshot == _lastSnapshot) return;
        _lastSnapshot = snapshot;

        ApplyTheme(st.Theme, st.RemainingSec);
        bool calm = st.Mode == "calm";
        CountText.Text = calm ? "✓" : FmtCountdown(st.RemainingSec);
        CountText.FontSize = calm ? 36 : 25;
        CountText.Foreground = calm
            ? new SolidColorBrush(_accent)
            : st.Theme == "off" ? new SolidColorBrush(FromHex("#FFD7C9")) : Brushes.White;
        CountLabel.Text = calm ? "без відключень" : st.Label;
        HeadlineText.Text = st.Headline;
        SubText.Text = st.Sub;
        QueueLabel.Text = _cfg.Queue;
        RingPath.Data = BuildRing(st.RingProgress, 62, 66);
        // Міні-пігулка (видима лише в міні-режимі, але завжди свіжа)
        MiniCount.Text = CountText.Text;
        MiniCount.Foreground = calm ? new SolidColorBrush(_accent) : CountText.Foreground;
        MiniLabel.Text = st.Mode == "calm"
            ? (st.Sub?.Contains("більше") == true ? "не відключають"
                : st.Sub?.Contains("ГПВ") == true ? "ГПВ немає"
                : "без відключень")
            : string.IsNullOrEmpty(st.Label) ? "очікування" : st.Label;
        MiniRingPath.Data = BuildRing(st.RingProgress, 11, 15);

        // Мережа
        if (offline)
        {
            if (NetDot.Fill is not SolidColorBrush { Color: { R: 0xF0, G: 0xB4, B: 0x29 } })
            {
                NetDot.Fill = new SolidColorBrush(FromHex("#F0B429"));
                NetGlow.Color = FromHex("#F0B429");
                var blink = new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.7))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() };
                NetDot.BeginAnimation(OpacityProperty, blink);
            }
            NetDot.ToolTip = "офлайн — показуємо останні дані" + (_error != null ? $": {_error}" : "");
        }
        else
        {
            NetDot.BeginAnimation(OpacityProperty, null);
            NetDot.Opacity = 1;
            if (NetDot.Fill is not SolidColorBrush { Color: { R: 0x3D, G: 0xDC, B: 0x97 } })
            {
                NetDot.Fill = new SolidColorBrush(FromHex("#3DDC97"));
                NetGlow.Color = FromHex("#3DDC97");
            }
            NetDot.ToolTip = "онлайн";
        }

        UpdText.Text = _fetchedAt == null
            ? (failed ? $"помилка: {_error}" : "перше завантаження…")
            : (offline ? $"офлайн · оновлено о {FmtClock(_fetchedAt.Value)}" : $"оновлено о {FmtClock(_fetchedAt.Value)}");

        RebuildChips(st);
    }

    private static Geometry BuildRing(double fraction, double r, double c)
    {
        double R = r, C = c;
        fraction = Math.Clamp(fraction, 0, 1);
        if (fraction <= 0.0005) return Geometry.Empty;
        if (fraction >= 0.9995) return new EllipseGeometry(new Point(C, C), R, R);
        double ang = 2 * Math.PI * fraction;
        var pt = new Point(C + R * Math.Sin(ang), C - R * Math.Cos(ang));
        var fig = new PathFigure(new Point(C, C - R),
            new PathSegment[] { new ArcSegment(pt, new Size(R, R), 0, fraction > 0.5, SweepDirection.Clockwise, true) },
            false);
        return new PathGeometry(new[] { fig });
    }

    private void RebuildChips(WidgetState st)
    {
        List<(int Start, int End)>? intervals = null;
        bool isTomorrow = false;
        int activeIdx = -1;
        var nowT = Now();
        int nowMin = nowT.Hour * 60 + nowT.Minute;

        if (st.Mode == "calm")
        {
            // Отключений нет: прошедшие интервалы не показываем, вместо них —
            // завтрашний график (если уже опубликован)
            intervals = st.Tomorrow?.Intervals;
            isTomorrow = intervals is { Count: > 0 };
            activeIdx = -1;
        }
        else if (st.Today?.Intervals != null)
        {
            intervals = st.Today.Intervals;
            if (st.Mode == "off")
            {
                activeIdx = intervals.FindIndex(iv => nowMin >= iv.Start && nowMin < iv.End);
            }
            else
            {
                int ni = intervals.FindIndex(iv => iv.Start > nowMin);
                if (st.Mode == "armed" && ni == -1 && st.Tomorrow?.Intervals is { Count: > 0 })
                {
                    intervals = st.Tomorrow.Intervals;
                    isTomorrow = true;
                    activeIdx = 0;
                }
                else
                {
                    activeIdx = ni;
                }
            }
        }
        else if (st.Tomorrow?.Intervals is { Count: > 0 })
        {
            intervals = st.Tomorrow.Intervals;
            isTomorrow = true;
            activeIdx = 0;
        }

        string key = intervals == null ? "none" :
            string.Join(",", intervals.Select(i => $"{i.Start}-{i.End}")) + $"|{activeIdx}|{isTomorrow}";
        if (key == _chipsKey) return;
        _chipsKey = key;

        ChipsPanel.Children.Clear();
        if (intervals == null || intervals.Count == 0)
        {
            ChipsPanel.Children.Add(Chip(
                st.Mode == "calm" ? (st.Tomorrow == null ? "на завтра графіка ще немає" : "без відключень")
                : "графік невідомий", false, false));
            return;
        }
        if (isTomorrow) ChipsPanel.Children.Add(Chip("завтра", false, true));
        for (int i = 0; i < intervals.Count; i++)
        {
            var iv = intervals[i];
            ChipsPanel.Children.Add(Chip($"{FmtHM(iv.Start)}–{FmtHM(iv.End)}", i == activeIdx, false));
        }
    }

    private Border Chip(string text, bool active, bool tag)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3.5, 8, 3.5),
            Margin = new Thickness(0, 0, 4, 4),
            Background = active
                ? new SolidColorBrush(Color.FromArgb(0x59, _accent.R, _accent.G, _accent.B))
                : new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            BorderBrush = active
                ? new SolidColorBrush(Color.FromArgb(0x99, _accent.R, _accent.G, _accent.B))
                : new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
        };
        (border.Background as SolidColorBrush)?.Freeze();
        (border.BorderBrush as SolidColorBrush)?.Freeze();

        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = active || tag ? Brushes.White : new SolidColorBrush(Color.FromArgb(0x99, 0xEE, 0xF3, 0xFF)),
        };
        (tb.Foreground as SolidColorBrush)?.Freeze();
        border.Child = tb;
        return border;
    }

    // ── Трей ────────────────────────────────────────────────────────────────
    private void CreateTray()
    {
        try
        {
            var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            _tray = new WinForms.NotifyIcon
            {
                Icon = icon,
                Text = "Світло Запоріжжя — графік відключень",
                Visible = true,
            };
            _tray.ContextMenuStrip = BuildTrayMenu();
            _tray.DoubleClick += (_, _) => ToggleVisible();
        }
        catch
        {
            _tray = null;
        }
    }

    private WinForms.ContextMenuStrip BuildTrayMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Показати / сховати", null, (_, _) => ToggleVisible());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var topItem = new WinForms.ToolStripMenuItem("Завжди поверх") { Checked = _cfg.AlwaysOnTop, CheckOnClick = true };
        topItem.CheckedChanged += (_, _) => SetTop(topItem.Checked);
        menu.Items.Add(topItem);
        menu.Items.Add(new WinForms.ToolStripMenuItem("Сповіщення про відключення", null, (_, _) => SetNotify(!_cfg.Notify)) { Checked = _cfg.Notify });
        var autostartNow = Config.GetAutostart();
        _cfg.Autostart = autostartNow;
        menu.Items.Add(new WinForms.ToolStripMenuItem("Автозапуск із Windows", null, (_, _) => SetAutostart(!Config.GetAutostart())) { Checked = autostartNow });
        menu.Items.Add(new WinForms.ToolStripMenuItem($"Не заважати в іграх{(_hotkeyRegistered ? " (Ctrl+Alt+L)" : "")}", null, (_, _) => ToggleGameMode()) { Checked = _cfg.GameMode });
        menu.Items.Add(new WinForms.ToolStripMenuItem($"Міні-режим{(_miniHotkeyRegistered ? " (Ctrl+Alt+M)" : "")}", null, (_, _) => ToggleMiniMode()) { Checked = _cfg.MiniMode });
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Оновити зараз", null, (_, _) => RefreshNow());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Вийти", null, (_, _) => { Cleanup(); Application.Current.Shutdown(); });
        return menu;
    }

    private void RebuildTrayMenu()
    {
        if (_tray == null) return;
        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = BuildTrayMenu();
        old?.Dispose();
    }

    private void ToggleVisible()
    {
        EvLog("ToggleVisible, shown now: " + _shown);
        if (_shown)
        {
            _shown = false;
            Visibility = Visibility.Hidden;
            _autoHidden = false; // ручне сховання — авто-показ не спрацьовує
            _uiTimer.Stop();
            _calmTimer.Stop();
            Native.TrimWorkingSet();
        }
        else
        {
            _shown = true;
            Visibility = Visibility.Visible;
            _autoHidden = false;
            _uiTimer.Start();
            Paint();
            if (_lastMode is "calm" or "no-info") _calmTimer.Start(); // знову сховається через N хв
        }
    }

    private void RefreshNow()
    {
        AnimateRefresh();
        try { _refreshSignal.Release(); } catch (SemaphoreFullException) { /* уже сигнализировано */ }
    }

    private void AnimateRefresh()
    {
        var rot = new RotateTransform();
        RefreshIcon.RenderTransform = rot;
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { EasingFunction = new SineEase() };
        anim.Completed += (_, _) => RefreshIcon.RenderTransform = null;
        rot.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    // ── Налаштування (UI) ───────────────────────────────────────────────────
    /** Тонування картки залежно від прозорості (решта скла не чіпається). */
    private void ApplyCardBackground()
    {
        int t = Math.Clamp(_cfg.CardTransparency, 10, 80);
        byte a = (byte)Math.Round(255 * (1 - t / 100.0));
        var brush = new SolidColorBrush(Color.FromArgb(a, 0x12, 0x19, 0x2F));
        brush.Freeze();
        Card.Background = brush;
        MiniCard.Background = brush;
    }

    private void SyncSettingsUI()
    {
        SwNotify.IsChecked = _cfg.Notify;
        SwTop.IsChecked = _cfg.AlwaysOnTop;
        SwAuto.IsChecked = Config.GetAutostart();
        SwGame.IsChecked = _cfg.GameMode;
        QueueInput.Text = _cfg.Queue;
        OpacitySlider.Value = _cfg.CardTransparency;
        OpacityValue.Text = $"{_cfg.CardTransparency}%";
    }

    private void OnGear(object sender, RoutedEventArgs e)
    {
        SyncSettingsUI();
        SettingsPanel.Visibility = Visibility.Visible;
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        ApplyGameMode(); // якщо вмикали ігровий режим — застосовуємо після закриття панелі
        var v = QueueInput.Text.Trim();
        if (v.Length > 0 && v != _cfg.Queue && Regex.IsMatch(v, @"^\d{1,2}(\.\d)?$"))
        {
            _cfg.Queue = v;
            _cfg.Save();
            _notified.Clear();
            _chipsKey = "\0";
            Paint();
        }
        else if (v.Length > 0 && !Regex.IsMatch(v, @"^\d{1,2}(\.\d)?$"))
        {
            QueueInput.Text = _cfg.Queue;
        }
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshNow();

    private void SetTop(bool v)
    {
        _cfg.AlwaysOnTop = v;
        Topmost = v;
        _cfg.Save();
        SyncSettingsUI();
        RebuildTrayMenu();
    }

    private void SetNotify(bool v)
    {
        _cfg.Notify = v;
        _cfg.Save();
        SyncSettingsUI();
        RebuildTrayMenu();
    }

    private void SetAutostart(bool v)
    {
        Config.SetAutostart(v);
        _cfg.Autostart = v;
        _cfg.Save();
        SyncSettingsUI();
        RebuildTrayMenu();
    }
}
