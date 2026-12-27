using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Clipboard    = System.Windows.Clipboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace NaxTranslate;

public partial class MainWindow : Window
{
    // ── State ──
    readonly Config           _cfg;
    readonly ResilientHttp?   _http;
    readonly DispatcherTimer  _debounce;
    CancellationTokenSource   _cts  = new();
    string?                   _token;
    bool                      _nextGen;
    bool                      _gemini;
    bool                      _changingTone;
    readonly IGeminiClient    _geminiClient;
    readonly CancellationTokenSource _lifetime = new();
    CancellationTokenSource?  _loginCts;
    Task?                     _loginTask;
    int                       _geminiConnectionVersion;
    bool                      _busy;            // a translation is running right now
    bool                      _streaming;       // partial Gemini text is currently displayed in TgtBox
    string                    _lastSrc = "";
    string?                   _detected;        // language detected in the shown translation
    bool                      _failed;          // last translation could not reach DeepL
    bool                      _autoSwitching;   // the app itself is changing the target language
    bool                      _restoring;
    bool                      _stopped;
    bool                      _pastePending;
    int                       _pasteVersion;
    bool                      _loadingClipboard;
    readonly SemaphoreSlim    _refreshLock = new(1, 1);

    // ── Auto-refresh and offline-retry timers ──
    readonly DispatcherTimer  _refresh;
    readonly DispatcherTimer  _retry;
    static readonly TimeSpan  FirstRetryDelay = TimeSpan.FromSeconds(5);

    public MainWindow() : this(Config.Load()) { }

    // Separate settings and transports let window tests exercise the real event handlers
    // without reading the user's login or contacting either translation service.
    internal MainWindow(Config config, ResilientHttp? http = null, IGeminiClient? gemini = null)
    {
        _cfg = config;
        _http = http;
        _geminiClient = gemini ?? new GeminiServer();
        InitializeComponent();

        // Timers must be created before setting combo selections (which fire events)
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = TranslateAsync(); };

        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _refresh.Tick += async (_, _) =>
        {
            if (_stopped) return;
            if (_gemini && _cfg.GeminiConnected) _geminiClient.WarmUp();
            await RefreshTokenAsync();
        };
        _refresh.Start();

        // While DeepL is unreachable, try again with a pause that doubles up to five minutes.
        // A request that timed out may still count against the quota, so retrying every few
        // seconds for hours could use it up. A network change or an edit retries right away,
        // see OnNetworkReset and SrcBox_Changed.
        _retry = new DispatcherTimer { Interval = FirstRetryDelay };
        _retry.Tick += (_, _) =>
        {
            if (!_failed) { _retry.Stop(); return; }
            _retry.Interval = RetryBackoff.Next(_retry.Interval);
            _ = TranslateAsync();
        };
        (_http ?? Net.Shared).Reset += OnConnectionsReset;

        // Restore UI language before populating combos (language names depend on it)
        Loc.SetLanguage(_cfg.UiLang);
        if (_cfg.UiLang == "en") LangEnRb.IsChecked = true;
        else                     LangDeRb.IsChecked  = true;
        Loc.Changed += ApplyLocalization;
        // The language was set above, before this handler existed, so apply the texts once now.
        // Otherwise an English interface would start with German labels and without tooltips.
        ApplyLocalization();

        // Populate dropdowns
        SrcCombo.ItemsSource = DeepLApi.SrcLangs.Keys;
        TgtCombo.ItemsSource = DeepLApi.TgtLangs.Keys;

        // Restore config
        SrcCombo.SelectedItem = DeepLApi.SrcLangs.Keys.FirstOrDefault(
            k => DeepLApi.SrcLangs[k] == _cfg.SrcLang, "Automatisch");
        TgtCombo.SelectedItem = DeepLApi.TgtLangs.Keys.FirstOrDefault(
            k => DeepLApi.TgtLangs[k] == _cfg.TgtLang, "Deutsch");

        if      (_cfg.Engine == "gemini")  GeminiRb.IsChecked  = true;
        else if (_cfg.Engine == "nextgen") NextgenRb.IsChecked = true;
        else                               ClassicRb.IsChecked = true;

        // Restore geometry, clamped to the current virtual desktop so a disconnected monitor
        // never leaves the window off-screen.
        var virtualBounds = new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (ParseGeometry(_cfg.Geometry, virtualBounds, MinWidth, MinHeight) is { } rect)
        {
            Left   = rect.Left;
            Top    = rect.Top;
            Width  = rect.Width;
            Height = rect.Height;
        }

        // Reflect current startup registry state
        MenuItemStartup.IsChecked        = StartupHelper.IsEnabled();
        MenuItemStartInTray.IsChecked    = _cfg.StartInTray;
        MenuItemMinimizeToTray.IsChecked = _cfg.MinimizeToTray;

        Loaded          += OnLoaded;
        Closing         += OnClosing;
        StateChanged    += OnStateChanged;

        // Repaint the whole window when it is shown again and after the screen was locked or the
        // computer slept, so a surface lost in the meantime never leaves it black.
        IsVisibleChanged += (_, _) => { if (IsVisible) ForceRedraw(); };
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SizeChanged     += (_, _) => RememberGeometry();
        LocationChanged += (_, _) => RememberGeometry();
    }

    internal static Rect? ParseGeometry(string? geometry, Rect virtualScreen, double minWidth, double minHeight)
    {
        if (string.IsNullOrEmpty(geometry)) return null;
        var p = geometry.Split(',');
        if (p.Length != 4
            || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var l)
            || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)
            || !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            || !double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            return null;
        if (!double.IsFinite(l) || !double.IsFinite(t) || !double.IsFinite(w) || !double.IsFinite(h)) return null;
        w = Math.Max(w, minWidth);
        h = Math.Max(h, minHeight);
        if (virtualScreen.Width > 0 && virtualScreen.Height > 0)
        {
            w = Math.Min(w, virtualScreen.Width);
            h = Math.Min(h, virtualScreen.Height);
            // Keep at least the top-left title bar area visible inside the virtual screen.
            l = Math.Clamp(l, virtualScreen.Left, Math.Max(virtualScreen.Left, virtualScreen.Right - w));
            t = Math.Clamp(t, virtualScreen.Top, Math.Max(virtualScreen.Top, virtualScreen.Bottom - h));
        }
        return new Rect(l, t, w, h);
    }

    // ──────────────────────────────────── Startup ────────────────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Before the window is first shown, so it never flashes the solid background.
        TitleBar.Apply(this);
    }

    /// <summary>Whether the app should start with this window hidden in the tray.</summary>
    public bool StartsInTray => _cfg.StartInTray;

    async void OnLoaded(object s, RoutedEventArgs e) => await RunStartupChecksAsync();

    /// <summary>
    /// Called instead of showing the window when the app starts in the tray. The window's Loaded
    /// event only comes once it is shown, so the startup checks are started here, and Ctrl+C+C
    /// finds a fresh login right away.
    /// </summary>
    public void StartHidden() => _ = RunStartupChecksAsync();

    bool _startupChecksStarted;

    async Task RunStartupChecksAsync()
    {
        // Runs once, whether the window was shown at start or only later.
        if (_stopped || _startupChecksStarted) return;
        _startupChecksStarted = true;
        try
        {
            await RefreshTokenAsync();
            if (!_stopped && _gemini && _cfg.GeminiConnected) await CheckGeminiAsync(quiet: true);
        }
        catch (Exception ex)
        {
            // After a hidden start nobody awaits this task, so an error would otherwise vanish.
            // The status line shows it, and the next translation or menu action tries again.
            SetStatus(Loc.StatusError + ex.Message);
        }
    }

    // Minimizing hides the window to the tray when that option is on, so it leaves the taskbar.
    void OnStateChanged(object? s, EventArgs e)
    {
        if (_restoring) return;
        if (WindowState == WindowState.Minimized && _cfg.MinimizeToTray)
        {
            SaveSettings();
            Hide();
        }
    }

    void StartInTray_Click(object s, RoutedEventArgs e)
    {
        _cfg.StartInTray = MenuItemStartInTray.IsChecked;
        _cfg.Save();
    }

    void MinimizeToTray_Click(object s, RoutedEventArgs e)
    {
        _cfg.MinimizeToTray = MenuItemMinimizeToTray.IsChecked;
        _cfg.Save();
    }

    async Task<bool> CheckGeminiAsync(bool quiet, int? connectionVersion = null)
    {
        if (!quiet) SetStatus(Loc.StatusGeminiChecking);
        try
        {
            var loggedIn = await _geminiClient.CheckAuthAsync(_lifetime.Token);
            if (_stopped || connectionVersion.HasValue && connectionVersion != _geminiConnectionVersion) return false;
            _geminiBadge = loggedIn ? "Gemini ✓" : "";
            UpdateBadge();
            if ((!quiet || _gemini) && (!quiet || _cfg.GeminiConnected))
                SetStatus(loggedIn ? Loc.StatusGeminiConnected : Loc.StatusGeminiNotSignedIn);
            return loggedIn;
        }
        catch (OperationCanceledException) when (_stopped) { return false; }
        catch (Exception ex)
        {
            if (_stopped || connectionVersion.HasValue && connectionVersion != _geminiConnectionVersion) return false;
            _geminiBadge = "";
            UpdateBadge();
            if (!_stopped && (!quiet || _gemini))
                SetStatus(ex is GeminiNotFoundException ? Loc.StatusGeminiNotFound : Loc.StatusError + ex.Message);
            return false;
        }
    }

    async void GeminiConnect_Click(object s, RoutedEventArgs e)
    {
        var version = ++_geminiConnectionVersion;
        if (!await CheckGeminiAsync(quiet: false, connectionVersion: version) || _stopped || version != _geminiConnectionVersion) return;
        _cfg.GeminiConnected = true;
        _cfg.Save();
        UpdateBadge();
        if (_gemini) { _geminiClient.WarmUp(); InvalidateTranslation(); _debounce.Stop(); _debounce.Start(); }
    }

    void GeminiDisconnect_Click(object s, RoutedEventArgs e)
    {
        _geminiConnectionVersion++;
        _cfg.GeminiConnected = false;
        _cfg.Save();
        if (_gemini) { InvalidateTranslation(); _debounce.Stop(); }
        _geminiClient.Stop();
        UpdateBadge();
        SetStatus(Loc.StatusGeminiDisconnectedNow);
    }

    /// <summary>
    /// Makes sure a usable access token is loaded. Never throws: when DeepL cannot be reached,
    /// the stored login is kept and the status shows that the app is offline.
    /// </summary>
    async Task RefreshTokenAsync(bool force = false)
    {
        await _refreshLock.WaitAsync();
        try
        {
            // 1. Current token still valid → nothing to do
            if (!force && _token != null && !DeepLApi.IsTokenExpired(_token))
                return;

            SetAuthStatus(Loc.StatusChecking);

            // 2. Standard OIDC refresh token
            if (!string.IsNullOrEmpty(_cfg.RefreshToken))
            {
                var result = await AuthManager.RefreshAsync(_cfg.RefreshToken);
                if (result.HasValue)
                {
                    var (access, refresh) = result.Value;
                    _token        = access;
                    _cfg.DlAccess = access;
                    if (refresh != null) _cfg.RefreshToken = refresh;
                    _cfg.Save();
                    SetBadge("Pro ✓"); SetAuthStatus(Loc.StatusReady); return;
                }
            }

            // 3. Cached access token
            if (!force && !string.IsNullOrEmpty(_cfg.DlAccess) && !DeepLApi.IsTokenExpired(_cfg.DlAccess))
            {
                _token = _cfg.DlAccess;
                SetBadge("Pro ✓"); SetAuthStatus(Loc.StatusReady); return;
            }

            _token = null;
            SetBadge("");
            SetAuthStatus(Loc.StatusNotAuth);
        }
        catch (Exception)
        {
            // Offline or DeepL had a server error. Keep whatever login we have and try again later.
            _token ??= _cfg.DlAccess;
            SetAuthStatus(Loc.StatusOffline);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    void OnNetworkReset()
    {
        // Windows reports several changes while a network switch settles, so wait a moment
        // and then retry what failed, using fresh connections.
        if (_stopped || !_failed) return;
        _retry.Stop();
        _retry.Interval = TimeSpan.FromSeconds(1.5);
        _retry.Start();
    }

    void OnConnectionsReset() => Dispatcher.BeginInvoke(OnNetworkReset);

    void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) Dispatcher.BeginInvoke(ForceRedraw);
    }

    void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) Dispatcher.BeginInvoke(ForceRedraw);
    }

    // ──────────────────────────────── Translation ────────────────────────────────────

    internal async Task TranslateAsync()
    {
        if (_stopped) return;
        var src = SrcBox.Text.Trim();
        if (src.Length == 0) return;
        if (src.Length > DeepLApi.MaxChars)
        {
            _cts.Cancel();
            SetStatus(Loc.StatusTooLong(src.Length));
            return;
        }
        if (src == _lastSrc && !_failed) return;
        _lastSrc = src;

        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var srcLang = DeepLApi.SrcLangs[(string)SrcCombo.SelectedItem!];
        var tgtLang = DeepLApi.TgtLangs[(string)TgtCombo.SelectedItem!];

        // The engine is fixed for this whole translation, even if the toggle changes meanwhile.
        var gemini     = _gemini;
        var nextGen    = _nextGen;
        var tone       = _cfg.GeminiTone;
        var engineName = gemini ? "Gemini" : "DeepL";

        if (gemini && !_cfg.GeminiConnected)
        {
            _lastSrc = "";
            SetStatus(Loc.StatusGeminiDisconnected);
            return;
        }

        var turnDone = 0;
        void OnPartial(string partial)
        {
            if (Volatile.Read(ref turnDone) != 0) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_stopped || Volatile.Read(ref turnDone) != 0 || ct.IsCancellationRequested || _cts.Token != ct) return;
                _streaming = true;
                CopyBtn.IsEnabled = false;
                TgtBox.Text = partial;
            });
        }

        void ClearPartialIfActive()
        {
            if (_cts.Token != ct || !_streaming) return;
            _streaming = false;
            CopyBtn.IsEnabled = true;
            TgtBox.Text = "";
            SetExplanation(null);
        }

        // A model now and then answers with a remark instead of a translation ("I couldn't find
        // any text…"). That is asked once more; a second such answer is reported, never shown.
        async Task<(string Text, string? DetectedLang, string? Explanation)> Run(string tgt)
        {
            try { return await RunOnce(tgt); }
            catch (UnusableReplyException) when (!ct.IsCancellationRequested)
            {
                ClearPartialIfActive();
                return await RunOnce(tgt);
            }
        }

        async Task<(string Text, string? DetectedLang, string? Explanation)> RunOnce(string tgt)
        {
            if (gemini)
                return await _geminiClient.TranslateAsync(src, tgt, srcLang, _cfg.GeminiModel, tone, ct, OnPartial, explain: true);
            var (text, detected) = await DeepLApi.TranslateAsync(src, tgt, srcLang, _token, nextGen, ct, http: _http);
            return (text, detected, null);
        }

        SetStatus(Loc.StatusTranslating);
        var started = System.Diagnostics.Stopwatch.StartNew();
        _busy = true;
        try
        {
            (string Text, string? Detected, string? Explanation) result;
            try
            {
                result = await Run(tgtLang);
            }
            catch (AuthExpiredException)
            {
                // The token ran out between refresh checks. Renew it once and try again.
                await RefreshTokenAsync(force: true);
                ct.ThrowIfCancellationRequested();
                if (_token == null)
                {
                    _failed = false;
                    _lastSrc = "";
                    return; // Status already says "not logged in".
                }
                result = await Run(tgtLang);
            }
            ct.ThrowIfCancellationRequested();

            // The text is already in the target language, so switch the target the way the
            // official app does and translate again. A fixed source that does not match the text
            // is corrected to the detected language. The dropdowns show the new languages.
            if (DeepLApi.AutoSwitch(srcLang, result.Detected, tgtLang) is { } sw)
            {
                _autoSwitching = true;
                try
                {
                    TgtCombo.SelectedItem = DeepLApi.TgtLangs.First(kv => kv.Value == sw.Tgt).Key;
                    SrcCombo.SelectedItem = DeepLApi.SrcLangs.First(kv => kv.Value == sw.Src).Key;
                }
                finally { _autoSwitching = false; }
                _cfg.TgtLang = sw.Tgt;
                _cfg.SrcLang = sw.Src;
                _cfg.Save();
                srcLang = sw.Src;
                // Gemini was told the fallback target in the same request (see
                // TranslationPrompt.FallbackTarget), so its answer is normally in the new target
                // language already. DeepL always needs a second request, and so does a Gemini answer
                // that still looks like the source, because the model only polished the text.
                if (!gemini || TranslationPrompt.LooksUntranslated(src, result.Text))
                {
                    ClearPartialIfActive();
                    result = await Run(sw.Tgt);
                    ct.ThrowIfCancellationRequested();
                }
            }

            _streaming = false;
            CopyBtn.IsEnabled = true;
            TgtBox.Text = result.Text;
            SetExplanation(result.Explanation);
            _detected   = result.Detected;
            _failed = false;
            _retry.Stop();
            _retry.Interval = FirstRetryDelay;
            SetStatus(Loc.StatusTranslated(result.Detected, engineName, started.Elapsed));
        }
        catch (OperationCanceledException) { ClearPartialIfActive(); }
        catch (GeminiNotFoundException)
        {
            if (ct.IsCancellationRequested) return;
            ClearPartialIfActive();
            _failed = false;
            _lastSrc = "";
            SetStatus(Loc.StatusGeminiNotFound);
        }
        catch (OfflineException)
        {
            if (ct.IsCancellationRequested) return;
            ClearPartialIfActive();
            _failed = true;
            if (!_retry.IsEnabled) _retry.Start();
            SetStatus(Loc.StatusOffline);
        }
        catch (LimitReachedException)
        {
            if (ct.IsCancellationRequested) return;
            ClearPartialIfActive();
            // No automatic retry, because every attempt counts against the limit. The next edit
            // or Ctrl+Enter tries again.
            _failed  = false;
            _lastSrc = "";
            SetStatus(Loc.StatusLimitReached);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ClearPartialIfActive();
            // Not a network problem, so retrying the same text would fail the same way.
            // Clearing _lastSrc lets Ctrl+Enter or the next edit try again.
            _failed  = false;
            _lastSrc = "";
            SetStatus(Loc.StatusError + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref turnDone, 1);
            // Only the newest translation clears the flag. An older one that was cancelled must
            // not mark a newer one as finished.
            if (_cts.Token == ct)
            {
                _busy = false;
                if (_streaming)
                {
                    _streaming = false;
                    CopyBtn.IsEnabled = true;
                }
            }
        }
    }

    /// <summary>Stops everything that runs in the background, for when the app exits.</summary>
    public void StopBackgroundWork()
    {
        if (_stopped) return;
        _stopped = true;
        _lifetime.Cancel();
        _loginCts?.Cancel();
        _debounce.Stop();
        _refresh.Stop();
        _retry.Stop();
        (_http ?? Net.Shared).Reset -= OnConnectionsReset;
        Loc.Changed -= ApplyLocalization;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        CancelRunningTranslation();
        _geminiClient.Stop();
    }

    /// <summary>
    /// Stops the translation that is still running, if any. Its text is outdated, and a running
    /// request would otherwise keep going. Clearing _lastSrc makes sure the text is translated
    /// again even if it is changed back to what was being translated.
    /// </summary>
    public void CancelRunningTranslation()
    {
        if (!_busy) return;
        _cts.Cancel();
        _busy    = false;
        _lastSrc = "";
        if (_streaming)
        {
            _streaming = false;
            CopyBtn.IsEnabled = true;
            TgtBox.Text = "";
        }
        SetStatus(Loc.StatusReady);
    }

    void InvalidateTranslation(bool optionsChanged = true)
    {
        // The input or translation options changed. Cancel before waiting for the debounce,
        // otherwise an old answer could be shown under the new options or switch them back.
        CancelRunningTranslation();
        // New options need a new translation of the same text. A text edit does not: when the text
        // ends up as it was (one character typed and deleted again, or Ctrl+C+C on the text that is
        // already translated), sending it again would only use up quota. A translation that was
        // cancelled above or failed earlier has cleared _lastSrc or is retried below.
        if (optionsChanged || _failed) _lastSrc = "";
        _failed = false;
        _retry.Stop();
        _retry.Interval = FirstRetryDelay;
    }

    // ──────────────────────────────── Event handlers ─────────────────────────────────

    void SrcBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        _pastePending = true;
        var version = ++_pasteVersion;
        // Pasting fires before TextChanged. Clear the marker on the next dispatcher turn if
        // another handler cancels the paste or it inserts no text, so typing stays debounced.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_pasteVersion == version) _pastePending = false;
        }));
    }

    void SrcBox_Changed(object s, TextChangedEventArgs e)
    {
        var pasted = _pastePending;
        _pastePending = false;
        CharCount.Text = $"{SrcBox.Text.Length} / {DeepLApi.MaxChars}";
        // The running translation is for text that no longer exists, so stop it right away
        // instead of when the next one starts. Otherwise its result could overwrite the box, and
        // it would never be stopped when the text gets too short to translate.
        InvalidateTranslation(optionsChanged: false);
        _debounce.Stop();
        if (_loadingClipboard) return; // Ctrl+C+C and Swap start the request themselves.
        // A paste or another large insertion is finished text, so it is translated at once instead
        // of after the typing pause. Text over the limit also goes this way, so TranslateAsync can
        // say why nothing is translated.
        if (pasted || IsPasteLike(e.Changes.Select(c => c.AddedLength))) { _ = TranslateAsync(); return; }
        _debounce.Start();
    }

    /// <summary>A change that inserts this many characters at once is treated as a paste.</summary>
    internal const int PasteLikeChars = 20;

    internal static bool IsPasteLike(IEnumerable<int> addedLengths) =>
        addedLengths.Any(n => n >= PasteLikeChars);

    void SrcBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _debounce.Stop();
            _ = TranslateAsync();
            e.Handled = true;
        }
    }

    void Lang_Changed(object s, SelectionChangedEventArgs e)
    {
        if (_autoSwitching) return;
        if (SrcCombo.SelectedItem is null || TgtCombo.SelectedItem is null) return;
        InvalidateTranslation();
        _cfg.SrcLang = DeepLApi.SrcLangs[(string)SrcCombo.SelectedItem];
        _cfg.TgtLang = DeepLApi.TgtLangs[(string)TgtCombo.SelectedItem];
        _cfg.Save();
        _debounce.Stop();
        _debounce.Start();
    }

    void Tone_Changed(object s, RoutedEventArgs e)
    {
        if (_changingTone) return;
        _cfg.GeminiTone = ToneFormalRb.IsChecked   == true ? TranslationPrompt.ToneFormal
                        : ToneInformalRb.IsChecked == true ? TranslationPrompt.ToneInformal
                        :                                    TranslationPrompt.ToneNatural;
        _cfg.Save();
        if (!_gemini) return;
        InvalidateTranslation();
        _debounce.Stop();
        _debounce.Start();
    }

    void Engine_Changed(object s, RoutedEventArgs e)
    {
        InvalidateTranslation();
        _nextGen       = NextgenRb.IsChecked == true;
        _gemini        = GeminiRb.IsChecked  == true;
        _cfg.Engine    = _gemini ? "gemini" : _nextGen ? "nextgen" : "classic";
        _cfg.Save();
        // Every Gemini request counts against its usage limit, so wait for a slightly longer pause
        // in typing before sending. A paste is sent at once, see SrcBox_Changed.
        _debounce.Interval = TimeSpan.FromMilliseconds(_gemini ? 1000 : 800);
        UpdateBadge();
        // Gemini remembers its tone; DeepL hides the tone switch and word explanation.
        TonePanel.Visibility = _gemini ? Visibility.Visible : Visibility.Collapsed;
        if (!_gemini) SetExplanation(null);
        _changingTone = true;
        try
        {
            var tone = TranslationPrompt.NormalizeTone(_cfg.GeminiTone);
            ToneFormalRb.IsChecked = tone == TranslationPrompt.ToneFormal;
            ToneInformalRb.IsChecked = tone == TranslationPrompt.ToneInformal;
            ToneNaturalRb.IsChecked = tone == TranslationPrompt.ToneNatural;
        }
        finally { _changingTone = false; }
        if (IsLoaded)
            SetStatus(_gemini ? (_cfg.GeminiConnected ? Loc.StatusReady : Loc.StatusGeminiDisconnected)
                              : (_token != null ? Loc.StatusReady : Loc.StatusNotAuth));
        if (_gemini && _cfg.GeminiConnected) _geminiClient.WarmUp();
        else _geminiClient.Stop();
        if (IsLoaded && _gemini && _cfg.GeminiConnected && _geminiBadge.Length == 0)
            _ = CheckGeminiAsync(quiet: true);
        _debounce.Stop();
        _debounce.Start();
    }

    internal void Swap_Click(object s, RoutedEventArgs e)
    {
        if (SrcCombo.SelectedItem is not string srcName || TgtCombo.SelectedItem is not string tgtName) return;
        var (newSrc, newTgt) = DeepLApi.Swap(DeepLApi.SrcLangs[srcName], DeepLApi.TgtLangs[tgtName], _detected);

        InvalidateTranslation();
        _autoSwitching = true;
        try
        {
            SrcCombo.SelectedItem = DeepLApi.SrcLangs.First(kv => kv.Value == newSrc).Key;
            TgtCombo.SelectedItem = DeepLApi.TgtLangs.First(kv => kv.Value == newTgt).Key;
        }
        finally { _autoSwitching = false; }
        _cfg.SrcLang = newSrc;
        _cfg.TgtLang = newTgt;
        _cfg.Save();

        _detected = null;
        _lastSrc  = "";
        SetExplanation(null);
        if (TgtBox.Text.Length > 0)
        {
            _loadingClipboard = true;
            try { (SrcBox.Text, TgtBox.Text) = (TgtBox.Text, SrcBox.Text); }
            finally { _loadingClipboard = false; }
        }
        _debounce.Stop();
        if (SrcBox.Text.Trim().Length > 0) _debounce.Start();
    }

    void Clear_Click(object s, RoutedEventArgs e)
    {
        SrcBox.Clear();
        TgtBox.Clear();
        SetExplanation(null);
        _detected = null;
        _lastSrc  = "";
        SetStatus(Loc.StatusReady);
    }

    void Copy_Click(object s, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TgtBox.Text)) return;
        // Another program can hold the clipboard for a moment, which makes the call throw.
        try   { Clipboard.SetText(TgtBox.Text); SetStatus(Loc.StatusCopied); }
        catch (Exception) { SetStatus(Loc.StatusClipboardBusy); }
    }

    void Settings_Click(object s, RoutedEventArgs e)
    {
        // Update which auth items are visible before opening
        bool loggedIn = _token != null;
        MenuItemLogin.Visibility  = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        MenuItemSwitch.Visibility = loggedIn ? Visibility.Visible   : Visibility.Collapsed;
        MenuItemLogout.Visibility = loggedIn ? Visibility.Visible   : Visibility.Collapsed;
        MenuItemGeminiConnect.Visibility    = _cfg.GeminiConnected ? Visibility.Collapsed : Visibility.Visible;
        MenuItemGeminiDisconnect.Visibility = _cfg.GeminiConnected ? Visibility.Visible   : Visibility.Collapsed;

        var cm = SettingsBtn.ContextMenu;
        cm.PlacementTarget = SettingsBtn;
        // Below the button with the right edges aligned, so the menu stays inside the window.
        // The 10 is the room the menu template leaves on its right for the shadow.
        cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        cm.CustomPopupPlacementCallback = (popup, target, _) =>
            [new(new System.Windows.Point(target.Width - popup.Width + 10, target.Height + 4),
                 System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)];
        cm.IsOpen = true;
    }

    async void Login_Click(object s, RoutedEventArgs e)         => await DoLoginAsync();
    async void SwitchAccount_Click(object s, RoutedEventArgs e) => await DoLoginAsync();

    void Logout_Click(object s, RoutedEventArgs e)
    {
        _token             = null;
        _cfg.DlAccess      = null;
        _cfg.RefreshToken  = null;
        _cfg.Save();
        SetBadge("");
        SetStatus(Loc.StatusLoggedOut);
    }

    void Startup_Click(object s, RoutedEventArgs e)
    {
        StartupHelper.SetEnabled(MenuItemStartup.IsChecked);
    }

    void About_Click(object s, RoutedEventArgs e)
    {
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        const string repoUrl = "https://github.com/Naxterra/Nax-Translate";

        var dlg = new Window
        {
            Title                 = Loc.MenuAbout,
            Owner                 = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode            = ResizeMode.NoResize,
            ShowInTaskbar         = false,
            SizeToContent         = SizeToContent.WidthAndHeight,
            MinWidth              = 360,
            Background            = (System.Windows.Media.Brush)FindResource("BgWindow"),
            Foreground            = (System.Windows.Media.Brush)FindResource("FgMain"),
            FontFamily            = FontFamily,
            FontSize              = 13,
        };
        dlg.SourceInitialized += (_, _) => TitleBar.Apply(dlg);

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new System.Windows.Controls.Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/logo.png")),
            Width  = 32,
            Height = 32,
            Margin = new Thickness(0, 0, 12, 0),
        });
        var titleBlock = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleBlock.Children.Add(new TextBlock { Text = Loc.AppTitle, FontSize = 16, FontWeight = FontWeights.SemiBold });
        titleBlock.Children.Add(new TextBlock { Text = $"Version {ver}", FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource("FgMuted") });
        header.Children.Add(titleBlock);
        root.Children.Add(header);

        root.Children.Add(new TextBlock
        {
            Text         = Loc.AboutBlurb,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth     = 340,
            Foreground   = (System.Windows.Media.Brush)FindResource("FgSecondary"),
            Margin       = new Thickness(0, 0, 0, 14),
        });

        root.Children.Add(new TextBlock
        {
            Text       = $"{Loc.AboutAuthor}: Naxterra",
            Foreground = (System.Windows.Media.Brush)FindResource("FgSecondary"),
            Margin     = new Thickness(0, 0, 0, 4),
        });

        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(repoUrl))
        {
            NavigateUri    = new Uri(repoUrl),
            Foreground     = (System.Windows.Media.Brush)FindResource("Accent"),
            TextDecorations = null,
        };
        link.RequestNavigate += (_, nav) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(nav.Uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception) { }
            nav.Handled = true;
        };
        root.Children.Add(new TextBlock(link) { Margin = new Thickness(0, 0, 0, 20) });

        var ok = new System.Windows.Controls.Button
        {
            Content             = "OK",
            MinWidth            = 84,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            IsDefault           = true,
            IsCancel            = true,
        };
        ok.Click += (_, _) => dlg.Close();
        root.Children.Add(ok);

        dlg.Content = root;
        dlg.ShowDialog();
    }

    async Task DoLoginAsync()
    {
        // Cancel any previous in-flight login and wait for it to unwind so two browser logins
        // never fight over the scheme handler or OAuth callback state.
        var previous = _loginTask;
        _loginCts?.Cancel();
        using var loginCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loginCts = loginCts;
        if (previous != null)
        {
            try { await previous; } catch (Exception) { }
            if (!ReferenceEquals(_loginCts, loginCts) || _stopped) return;
        }
        var run = RunLoginCoreAsync(loginCts);
        _loginTask = run;
        await run;
    }

    async Task RunLoginCoreAsync(CancellationTokenSource loginCts)
    {
        SetStatus(Loc.StatusBrowser);

        // Some browsers never start the app from DeepL's "App öffnen" page. As a way around
        // that, the user can copy the page's address, and the login picks it up from the
        // clipboard. AuthManager only accepts it when its state matches this login.
        var clipWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        clipWatch.Tick += (_, _) =>
        {
            string text;
            try { text = Clipboard.GetText().Trim(); }
            catch (Exception) { return; }   // another program holds the clipboard right now
            if (!text.Contains("code=", StringComparison.Ordinal) || !AuthManager.HandleCallback(text))
                return;
            // The address holds a one-time login code, so it should not stay in the clipboard.
            try { Clipboard.Clear(); } catch (Exception) { }
        };
        clipWatch.Start();

        (string Access, string? Refresh, string? Identity)? result;
        try
        {
            result = await AuthManager.LoginAsync(loginCts.Token);
        }
        catch (Exception)
        {
            if (ReferenceEquals(_loginCts, loginCts) && !_stopped) SetStatus(Loc.StatusOffline);
            return;
        }
        finally
        {
            clipWatch.Stop();
            if (ReferenceEquals(_loginCts, loginCts))
            {
                _loginCts  = null;
                _loginTask = null;
            }
        }
        if (loginCts.IsCancellationRequested || _stopped) return;
        if (!result.HasValue)
        {
            SetStatus(Loc.StatusCancelled);
            return;
        }
        var (access, refresh, _) = result.Value;
        _token             = access;
        _cfg.DlAccess      = access;
        _cfg.RefreshToken  = refresh;
        _cfg.Save();
        SetBadge("Pro ✓");
        SetStatus(Loc.StatusLoggedIn);
    }

    void UiLang_Changed(object s, RoutedEventArgs e)
    {
        var lang = LangEnRb.IsChecked == true ? "en" : "de";
        _cfg.UiLang = lang;
        _cfg.Save();
        Loc.SetLanguage(lang);
    }

    internal void ShowForUser()
    {
        IntPtr hwnd;
        _restoring = true;
        try
        {
            // Restore the Win32 window state before and after Show() so WM_SIZE(SIZE_MINIMIZED)
            // never re-hides a tray-minimized window via OnStateChanged.
            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (!IsVisible) Show();

            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        }
        finally { _restoring = false; }

        if (hwnd != IntPtr.Zero) BringToForeground(hwnd);
        else Activate();
    }

    void BringToForeground(IntPtr hwnd)
    {
        // Never leave the window in the always-on-top Z-order band.
        if (Topmost) Topmost = false;

        if (Activate() && GetForegroundWindow() == hwnd) return;

        // Windows declines SetForegroundWindow when another app just processed Ctrl+C.
        // Temporarily attach to the current foreground thread's input queue so activation
        // genuinely transfers to this window. Raising the window with Topmost without
        // transferring foreground focus leaves it stuck in front when the user clicks back
        // into the already-active app.
        var fgHwnd = GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero && fgHwnd != hwnd && !IsHungAppWindow(fgHwnd))
        {
            var fgThread  = GetWindowThreadProcessId(fgHwnd, out _);
            var ourThread = GetCurrentThreadId();
            if (fgThread != 0 && fgThread != ourThread && AttachThreadInput(fgThread, ourThread, true))
            {
                try
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                    Activate();
                }
                finally
                {
                    AttachThreadInput(fgThread, ourThread, false);
                }
                return;
            }
        }

        SetForegroundWindow(hwnd);
    }

    const int SW_RESTORE = 9;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hwnd, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool BringWindowToTop(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsHungAppWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    // Called by App when Ctrl+C+C fires.
    public void OnCtrlCC()
    {
        if (_stopped) return;
        // Ctrl+C+C fires right after another program copied, so the clipboard can still be busy.
        string text;
        try   { text = Clipboard.GetText().Trim(); }
        catch (Exception)
        {
            ShowForUser();
            SetStatus(Loc.StatusClipboardBusy);
            return;
        }
        if (text.Length == 0) return;

        ShowForUser();
        SrcBox.Focus();
        _ = TranslateClipboardTextAsync(text);
    }

    internal Task TranslateClipboardTextAsync(string text)
    {
        _loadingClipboard = true;
        try { SrcBox.Text = text; }
        finally { _loadingClipboard = false; }
        SrcBox.CaretIndex = text.Length;
        // _lastSrc is kept, so the same clipboard is not sent again when it is already
        // translated. A failed attempt is still retried, because TranslateAsync checks _failed.
        _debounce.Stop();
        return TranslateAsync();
    }

    // ──────────────────────────── Minimize to tray ───────────────────────────────────

    void OnClosing(object? s, System.ComponentModel.CancelEventArgs e)
    {
        if (_stopped) return;
        e.Cancel = true;
        SaveSettings();
        Hide();
    }

    // ──────────────────────────── Localization ────────────────────────────────────────

    void ApplyLocalization()
    {
        TitleText.Text          = Loc.AppTitle;
        ConnectLabel.Text       = Loc.BtnConnect;
        ClearLabel.Text         = Loc.BtnClear;
        CopyLabel.Text          = Loc.BtnCopy;
        NoteHeader.Text         = Loc.WordMeaning;
        MenuItemLogin.Header    = Loc.MenuLogin;
        MenuItemSwitch.Header   = Loc.MenuSwitch;
        MenuItemLogout.Header   = Loc.MenuLogout;
        MenuItemGeminiConnect.Header    = Loc.MenuGeminiConnect;
        MenuItemGeminiDisconnect.Header = Loc.MenuGeminiDisconnect;
        MenuItemStartup.Header          = Loc.MenuStartup;
        MenuItemStartInTray.Header      = Loc.MenuStartInTray;
        MenuItemMinimizeToTray.Header   = Loc.MenuMinimizeToTray;
        MenuItemAbout.Header            = Loc.MenuAbout;
        ToneNaturalRb.Content   = Loc.ToneNatural;
        ToneFormalRb.Content    = Loc.ToneFormal;
        ToneInformalRb.Content  = Loc.ToneInformal;
        ToneNaturalRb.ToolTip   = Loc.ToneNaturalTip;
        ToneFormalRb.ToolTip    = Loc.ToneFormalTip;
        ToneInformalRb.ToolTip  = Loc.ToneInformalTip;
        Title                   = Loc.AppTitle;
    }

    // ──────────────────────────── Helpers ────────────────────────────────────────────

    // The badge shows the login of the picked engine: "Pro ✓" for DeepL, and "Gemini ✓" for Gemini.
    string _deeplBadge  = "";
    string _geminiBadge = "";

    void SetBadge(string text)
    {
        _deeplBadge = text;
        UpdateBadge();
    }

    void UpdateBadge()
    {
        var text = _gemini ? (_cfg.GeminiConnected ? _geminiBadge : "") : _deeplBadge;
        Badge.Text           = text;
        BadgePill.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SetStatus(string text) => StatusText.Text = text;

    void SetExplanation(string? explanation)
    {
        var hasNote = !string.IsNullOrWhiteSpace(explanation);
        NoteBox.Text = hasNote ? explanation!.Trim() : "";
        NoteCard.Visibility = hasNote ? Visibility.Visible : Visibility.Collapsed;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    /// <summary>Asks Windows to repaint the whole window, which makes WPF draw all of it again.</summary>
    void ForceRedraw()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) InvalidateRect(hwnd, IntPtr.Zero, true);
    }

    // Messages about the DeepL login. While Gemini is picked they would only confuse,
    // because Gemini needs no DeepL login.
    void SetAuthStatus(string text)
    {
        if (_gemini) { if (StatusText.Text == Loc.StatusChecking) SetStatus(Loc.StatusReady); return; }
        SetStatus(text);
    }

    // Moving or resizing only updates the setting in memory. It is written to disk when the
    // window is hidden or the app exits, instead of on every pixel of a drag.
    void RememberGeometry()
    {
        // Left/Top are -32000 while minimized because the WPF WindowState update lags.
        if (WindowState != WindowState.Normal || Left < -10000 || Top < -10000) return;
        _cfg.Geometry = string.Format(CultureInfo.InvariantCulture, "{0:F0},{1:F0},{2:F0},{3:F0}", Left, Top, Width, Height);
    }

    public void SaveSettings() => _cfg.Save();
}
