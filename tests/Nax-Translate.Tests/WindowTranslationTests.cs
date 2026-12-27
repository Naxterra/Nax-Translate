using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using DataFormats = System.Windows.DataFormats;
using MenuItem = System.Windows.Controls.MenuItem;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;

namespace NaxTranslate.Tests;

[CollectionDefinition("Window translation", DisableParallelization = true)]
public sealed class WindowTranslationCollection : ICollectionFixture<WindowDispatcher>;

// These tests create hidden WPF controls on their own dispatcher. They never run App.OnStartup,
// show a window, install the keyboard hook, or use the real login or translation services.
public sealed class WindowDispatcher : IDisposable
{
    readonly Thread _thread;
    readonly Dispatcher _dispatcher;

    public WindowDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            try
            {
                // Load the real styles into a plain WPF application. Constructing the production
                // App would queue its startup code even without calling Run.
                var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var assembly = typeof(WindowDispatcher).Assembly;
                using var stream = assembly.GetManifestResourceStream(
                    assembly.GetManifestResourceNames().Single(n => n.EndsWith("AppResources.xaml")))!;
                var root = XDocument.Load(stream).Root!;
                var ns = root.Name.Namespace;
                var resources = new XElement(ns + "ResourceDictionary",
                    root.Attributes().Where(a => a.IsNamespaceDeclaration),
                    root.Element(ns + "Application.Resources")!.Elements());
                app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception ex) { ready.TrySetException(ex); }
        }) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    public Task Run(Func<Task> test) =>
        _dispatcher.InvokeAsync(test).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(10));

    public void Dispose()
    {
        _dispatcher.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(5));
    }
}

[Collection("Window translation")]
public sealed class WindowTranslationTests(WindowDispatcher dispatcher)
{
    sealed class PendingGemini
    {
        public CancellationToken Token;
        public string Tone = "";
        public string Text = "", Target = "", Source = "";
        public bool Explain;
        public Action<string>? OnPartial;
        public readonly TaskCompletionSource<(string Text, string? DetectedLang, string? Explanation)> Answer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SetResult(string text, string? detected, string? explanation = null) =>
            Answer.SetResult((text, detected, explanation));
    }

    sealed class FakeGemini : IGeminiClient
    {
        public readonly List<PendingGemini> Requests = [];
        public readonly TaskCompletionSource<PendingGemini> FirstRequest =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Warmups, Stops;
        public void WarmUp() => Warmups++;
        public void Stop() => Stops++;
        public Task<bool> Auth = Task.FromResult(true);
        public Task<bool> CheckAuthAsync(CancellationToken ct = default) => Auth.WaitAsync(ct);
        public Task<(string Text, string? DetectedLang, string? Explanation)> TranslateAsync(string text, string target,
            string source, string? model, string tone, CancellationToken ct, Action<string>? onPartial = null, bool explain = false)
        {
            var request = new PendingGemini { Token = ct, Tone = tone, Text = text, Target = target, Source = source, OnPartial = onPartial, Explain = explain };
            Requests.Add(request);
            FirstRequest.TrySetResult(request);
            return request.Answer.Task;
        }
    }

    sealed class PendingRequest
    {
        public CancellationToken Token;
        public readonly TaskCompletionSource<HttpResponseMessage> Response =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(string text = "Old answer", string detected = "EN")
        {
            var response = FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                translations = new[] { new { text, detected_source_language = detected } },
            }));
            if (!Response.TrySetResult(response)) response.Dispose();
        }
    }

    sealed class Harness : IDisposable
    {
        readonly string _dir = Path.Combine(Path.GetTempPath(), "NaxTranslate.Tests", Guid.NewGuid().ToString("N"));
        readonly ResilientHttp _http;
        public readonly List<PendingRequest> Requests = [];
        public readonly FakeGemini Gemini = new();
        public readonly Config Settings;
        public bool CompleteUnexpectedRequests;
        public readonly MainWindow Window;

        public Harness(bool gemini = false)
        {
            var cfg = Config.Load(Path.Combine(_dir, "config.json"));
            Settings = cfg;
            cfg.GeminiConnected = gemini;
            cfg.Engine = gemini ? "gemini" : "classic";
            _http = new ResilientHttp(() => new FakeHandler((_, ct) =>
            {
                var request = new PendingRequest { Token = ct };
                Requests.Add(request);
                if (CompleteUnexpectedRequests && Requests.Count > 1) request.Complete();
                return request.Response.Task;
            }), attemptTimeout: TimeSpan.FromSeconds(5), retryDelays: []);
            Window = new MainWindow(cfg, _http, Gemini);
        }

        public Task Start(string text = "Hello world")
        {
            Window.SrcBox.Text = text;
            return Window.TranslateAsync();
        }

        public void Dispose()
        {
            Window.StopBackgroundWork();
            Window.Close();
            foreach (var request in Requests) request.Complete();
            foreach (var request in Gemini.Requests) request.Answer.TrySetCanceled();
            _http.Dispose();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public Task typing_translates_automatically_after_the_pause() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        h.Window.SrcBox.Text = "Hell";
        h.Window.SrcBox.AppendText("o");
        Assert.Empty(h.Gemini.Requests);

        var request = await h.Gemini.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Hello", request.Text);
        request.SetResult("Hallo", "EN");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("Hallo", h.Window.TgtBox.Text);
        Assert.Single(h.Gemini.Requests);
    });

    [Theory]
    [InlineData("Hello", "Hallo")]
    [InlineData("The train arrives tomorrow.", "Der Zug kommt morgen an.")]
    public Task clipboard_text_starts_immediately_and_reuses_the_displayed_result(string text, string translation) => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Window.TranslateClipboardTextAsync(text);
        var request = Assert.Single(h.Gemini.Requests);
        Assert.Equal(text, request.Text);
        Assert.Equal(text.Length, h.Window.SrcBox.CaretIndex);
        request.SetResult(translation, "EN");
        await run;

        await h.Window.TranslateClipboardTextAsync(text);
        Assert.Equal(translation, h.Window.TgtBox.Text);
        Assert.Single(h.Gemini.Requests);
    });

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("nextgen")]
    [InlineData("gemini")]
    public Task changing_translation_selection_cancels_request_before_debounce(string selection) => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        var run = h.Start();
        var pending = Assert.Single(h.Requests);

        switch (selection)
        {
            case "source": h.Window.SrcCombo.SelectedItem = "Englisch"; break;
            case "target": h.Window.TgtCombo.SelectedItem = "Türkisch"; break;
            case "nextgen": h.Window.NextgenRb.IsChecked = true; break;
            case "gemini": h.Window.GeminiRb.IsChecked = true; break;
        }

        // Check synchronously, before a timer can start a replacement request.
        var cancelledImmediately = pending.Token.IsCancellationRequested;
        pending.Complete();
        await run;
        Assert.True(cancelledImmediately, "the obsolete request kept running during debounce");
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.Single(h.Requests);
    });

    [Fact]
    public Task old_detection_cannot_override_newly_selected_target() => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        h.CompleteUnexpectedRequests = true;
        var run = h.Start("Hallo Welt");
        h.Window.TgtCombo.SelectedItem = "Türkisch";
        h.Requests[0].Complete(detected: "DE");
        await run;

        Assert.Equal("Türkisch", h.Window.TgtCombo.SelectedItem);
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.Single(h.Requests);
    });

    [Fact]
    public Task automatic_language_switch_still_translates_in_the_corrected_direction() => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        h.CompleteUnexpectedRequests = true;
        var run = h.Start("Hallo Welt");
        h.Requests[0].Complete(detected: "DE");
        await run;

        Assert.Equal("Englisch (US)", h.Window.TgtCombo.SelectedItem);
        Assert.Equal("Old answer", h.Window.TgtBox.Text);
        Assert.Equal(2, h.Requests.Count);
        Assert.Contains("DeepL", h.Window.StatusText.Text);
    });

    [Fact]
    public Task late_old_response_cannot_replace_new_result() => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        var oldRun = h.Start();
        var newRun = h.Start("A newer sentence");
        h.Requests[1].Complete("New answer");
        await newRun;
        h.Requests[0].Complete();
        await oldRun;

        Assert.Equal("New answer", h.Window.TgtBox.Text);
    });

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("over limit")]
    public Task editing_text_cancels_request_even_when_new_text_cannot_translate(string text) => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        var run = h.Start();
        var pending = Assert.Single(h.Requests);
        h.Window.SrcBox.Text = text == "over limit" ? new string('a', DeepLApi.MaxChars + 1) : text;
        var cancelledImmediately = pending.Token.IsCancellationRequested;
        pending.Complete();
        await run;
        await h.Window.TranslateAsync();

        Assert.True(cancelledImmediately);
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.Single(h.Requests);
    });

    [Fact]
    public Task stopping_window_cancels_request_and_prevents_another_translation() => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        var run = h.Start();
        var pending = Assert.Single(h.Requests);
        h.Window.StopBackgroundWork();
        var cancelled = pending.Token.IsCancellationRequested;
        pending.Complete();
        await run;
        await h.Window.TranslateAsync();

        Assert.True(cancelled);
        Assert.Single(h.Requests);
        Assert.Empty(h.Window.TgtBox.Text);
    });

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("tone")]
    [InlineData("deepl")]
    [InlineData("text")]
    [InlineData("short text")]
    [InlineData("over limit")]
    [InlineData("disconnect")]
    [InlineData("stop")]
    public Task changing_gemini_options_cancels_immediately_and_ignores_late_answers(string change) => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Start();
        var request = Assert.Single(h.Gemini.Requests);
        switch (change)
        {
            case "source": h.Window.SrcCombo.SelectedItem = "Englisch"; break;
            case "target": h.Window.TgtCombo.SelectedItem = "Türkisch"; break;
            case "tone": h.Window.ToneFormalRb.IsChecked = true; break;
            case "deepl": h.Window.ClassicRb.IsChecked = true; break;
            case "text": h.Window.SrcBox.Text = "A newer sentence"; break;
            case "short text": h.Window.SrcBox.Text = "hi"; break;
            case "over limit": h.Window.SrcBox.Text = new string('a', DeepLApi.MaxChars + 1); break;
            case "disconnect": h.Window.MenuItemGeminiDisconnect.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); break;
            case "stop": h.Window.StopBackgroundWork(); break;
        }
        var cancelled = request.Token.IsCancellationRequested;
        request.SetResult("Old answer", "DE");
        await run;

        Assert.True(cancelled);
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.Empty(h.Requests);
        if (change == "target") Assert.Equal("Türkisch", h.Window.TgtCombo.SelectedItem);
    });

    [Fact]
    public Task disconnect_during_gemini_sign_in_check_cannot_reconnect_later() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var auth = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Gemini.Auth = auth.Task;
        h.Window.MenuItemGeminiConnect.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        h.Window.MenuItemGeminiDisconnect.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        auth.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(h.Settings.GeminiConnected);
        Assert.Equal(Loc.StatusGeminiDisconnectedNow, h.Window.StatusText.Text);
        Assert.Empty(h.Gemini.Requests);
    });

    [Theory]
    [InlineData("tr", "de", "emniyet şeridi", "Standstreifen")]
    [InlineData("tr", "en-US", "emniyet şeridi", "emergency lane")]
    [InlineData("de", "en-US", "Ehre", "honor")]
    [InlineData("de", "tr", "Ehre", "onur")]
    [InlineData("en", "de", "honor", "Ehre")]
    [InlineData("en", "tr", "honor", "onur")]
    [InlineData("de", "en-US", "ja", "yes")]
    [InlineData("de", "tr", "ja", "evet")]
    [InlineData("en", "de", "no", "nein")]
    [InlineData("en", "tr", "no", "hayır")]
    [InlineData("tr", "de", "su", "Wasser")]
    [InlineData("tr", "en-US", "su", "water")]
    [InlineData("en", "de", "I", "ich")]
    [InlineData("en", "tr", "I", "ben")]
    public Task each_direction_keeps_selected_languages_and_displays_one_completed_translation(
        string source, string target, string text, string translation) => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var sourceName = DeepLApi.SrcLangs.First(kv => kv.Value == source).Key;
        var targetName = DeepLApi.TgtLangs.First(kv => kv.Value == target).Key;
        h.Window.SrcCombo.SelectedItem = sourceName;
        h.Window.TgtCombo.SelectedItem = targetName;
        var run = h.Start(text);
        var request = Assert.Single(h.Gemini.Requests);
        Assert.Equal((text, target, source), (request.Text, request.Target, request.Source));
        request.SetResult(translation, source.ToUpperInvariant());
        await run;
        Assert.Equal(translation, h.Window.TgtBox.Text);
        Assert.Equal(targetName, h.Window.TgtCombo.SelectedItem);
        Assert.Equal(sourceName, h.Window.SrcCombo.SelectedItem);
        Assert.Single(h.Gemini.Requests);
    });

    [Theory]
    [InlineData("auto", "de", "DE", "Hallo Welt", "Hello world", "en-US", "auto")]
    [InlineData("auto", "en-US", "EN", "Hello world", "Hallo Welt", "de", "auto")]
    [InlineData("auto", "tr", "TR", "Merhaba dünya", "Hallo Welt", "de", "auto")]
    [InlineData("en", "de", "DE", "Hallo Welt", "Hello world", "en-US", "de")]
    [InlineData("tr", "en-US", "EN", "Hello world", "Hallo Welt", "de", "en")]
    [InlineData("de", "tr", "TR", "Merhaba dünya", "Hallo Welt", "de", "tr")]
    public Task text_already_in_target_language_switches_target_without_second_gemini_request(
        string source, string target, string detected, string text, string translation, string nextTarget, string nextSource) => dispatcher.Run(async () =>
    {
        // The request includes the fallback. Source detection updates the dropdowns without a second turn.
        using var h = new Harness(gemini: true);
        h.Window.SrcCombo.SelectedItem = DeepLApi.SrcLangs.First(kv => kv.Value == source).Key;
        h.Window.TgtCombo.SelectedItem = DeepLApi.TgtLangs.First(kv => kv.Value == target).Key;
        var run = h.Start(text);
        var request = Assert.Single(h.Gemini.Requests);
        request.SetResult(translation, detected);
        await run;
        Assert.Single(h.Gemini.Requests);
        Assert.Equal(translation, h.Window.TgtBox.Text);
        Assert.Equal(DeepLApi.TgtLangs.First(kv => kv.Value == nextTarget).Key, h.Window.TgtCombo.SelectedItem);
        Assert.Equal(DeepLApi.SrcLangs.First(kv => kv.Value == nextSource).Key, h.Window.SrcCombo.SelectedItem);
    });

    [Fact]
    public Task pasted_text_is_translated_without_waiting_for_typing_pause() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        // Setting the whole text at once is what a paste does.
        h.Window.SrcBox.Text = "This sentence was pasted in one piece.";
        var request = Assert.Single(h.Gemini.Requests);
        request.SetResult("Dieser Satz wurde am Stück eingefügt.", "EN");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("Dieser Satz wurde am Stück eingefügt.", h.Window.TgtBox.Text);
    });

    [Fact]
    public void single_typed_characters_wait_for_typing_pause_but_paste_does_not()
    {
        Assert.False(MainWindow.IsPasteLike([1]));
        Assert.False(MainWindow.IsPasteLike([MainWindow.PasteLikeChars - 1]));
        Assert.True(MainWindow.IsPasteLike([MainWindow.PasteLikeChars]));
        Assert.True(MainWindow.IsPasteLike([1, 250]));
    }

    [Theory]
    [InlineData("I")]
    [InlineData("su")]
    [InlineData("ehre")]
    [InlineData("emniyet şeridi")]
    [InlineData("nineteen characters")]
    public Task explicit_short_paste_starts_one_translation_immediately(string text) => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var data = new System.Windows.DataObject(DataFormats.UnicodeText, text);
        h.Window.SrcBox.RaiseEvent(new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText));
        h.Window.SrcBox.Text = text;

        // Check before yielding: the one-second typing timer cannot have fired yet.
        var request = Assert.Single(h.Gemini.Requests);
        Assert.Equal(text, request.Text);
        request.SetResult("Übersetzung", "EN");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("Übersetzung", h.Window.TgtBox.Text);
        await h.Window.TranslateAsync();
        Assert.Single(h.Gemini.Requests);
    });

    [Fact]
    public Task cancelled_paste_does_not_make_the_next_typed_character_send_immediately() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var data = new System.Windows.DataObject(DataFormats.UnicodeText, "unused");
        var paste = new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText);
        h.Window.SrcBox.RaiseEvent(paste);
        paste.CancelCommand();
        await Dispatcher.Yield(DispatcherPriority.Background);

        h.Window.SrcBox.Text = "a";
        Assert.Empty(h.Gemini.Requests);
    });

    [Fact]
    public Task model_answer_that_ignored_other_target_gets_second_request() => dispatcher.Run(async () =>
    {
        // German text, German target, and the model only polished the text instead of using English.
        using var h = new Harness(gemini: true);
        h.Window.TgtCombo.SelectedItem = "Deutsch";
        var run = h.Start("Hallo Welt");
        h.Gemini.Requests[0].SetResult("Hallo Welt", "DE");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(2, h.Gemini.Requests.Count);
        h.Gemini.Requests[1].SetResult("Hello world", "DE");
        await run;
        Assert.Equal("Hello world", h.Window.TgtBox.Text);
        Assert.Equal("Englisch (US)", h.Window.TgtCombo.SelectedItem);
    });

    [Fact]
    public Task text_edited_back_to_translated_text_is_not_sent_again() => dispatcher.Run(async () =>
    {
        using var h = new Harness();
        var run = h.Start("Hello world");
        h.Requests[0].Complete("Hallo Welt");
        await run;

        // One character typed and deleted again, then the typing pause ends.
        h.Window.SrcBox.Text = "Hello world!";
        h.Window.SrcBox.Text = "Hello world";
        await h.Window.TranslateAsync();
        Assert.Single(h.Requests);
        Assert.Equal("Hallo Welt", h.Window.TgtBox.Text);
    });

    [Fact]
    public Task remark_instead_of_translation_is_asked_again_and_never_shown() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Start("baby dont hurt me");
        h.Gemini.Requests[0].Answer.SetException(new UnusableReplyException());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(2, h.Gemini.Requests.Count);
        h.Gemini.Requests[1].SetResult("Baby, tu mir nicht weh", "EN");
        await run;
        Assert.Equal("Baby, tu mir nicht weh", h.Window.TgtBox.Text);
    });

    [Fact]
    public Task second_remark_is_reported_and_no_third_request_is_made() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Start("baby dont hurt me");
        h.Gemini.Requests[0].Answer.SetException(new UnusableReplyException());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        h.Gemini.Requests[1].Answer.SetException(new UnusableReplyException());
        await run;
        Assert.Equal(2, h.Gemini.Requests.Count);
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.Contains(Loc.StatusUnusableReply, h.Window.StatusText.Text);
    });

    [Fact]
    public void polished_text_counts_as_untranslated_but_real_translation_does_not()
    {
        const string source = "Unwahrscheinlich würde ich sagen, die Nachfrage ist immer noch sehr hoch";
        Assert.True(TranslationPrompt.LooksUntranslated(source, "Unwahrscheinlich, würde ich sagen. Die Nachfrage ist immer noch sehr hoch."));
        Assert.False(TranslationPrompt.LooksUntranslated(source, "Unlikely, I'd say. Demand is still very high."));
        Assert.True(TranslationPrompt.LooksUntranslated("Hallo Welt", "hallo welt"));
        Assert.False(TranslationPrompt.LooksUntranslated("Hallo Welt", "Hello world"));
    }

    [Fact]
    public Task gemini_routing_uses_its_own_tone_and_never_contacts_other_engines() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        h.Window.ToneFormalRb.IsChecked = true;
        var run = h.Start();
        var request = Assert.Single(h.Gemini.Requests);
        Assert.Equal("formal", request.Tone);
        Assert.Equal("formal", h.Settings.GeminiTone);
        request.SetResult("Hallo Welt", "EN");
        await run;
        Assert.Equal("Hallo Welt", h.Window.TgtBox.Text);
        Assert.Contains("Gemini", h.Window.StatusText.Text);
        Assert.Empty(h.Requests);
    });

    [Fact]
    public Task disconnected_gemini_sends_nothing_and_its_backend_follows_selection_and_exit() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        Assert.True(h.Gemini.Warmups > 0);
        var stops = h.Gemini.Stops;
        h.Window.ClassicRb.IsChecked = true;
        Assert.Equal(++stops, h.Gemini.Stops);
        h.Window.GeminiRb.IsChecked = true;
        h.Window.MenuItemGeminiDisconnect.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.False(h.Settings.GeminiConnected);
        await h.Start();
        Assert.Empty(h.Gemini.Requests);
        Assert.Equal(Loc.StatusGeminiDisconnected, h.Window.StatusText.Text);
        var beforeExit = h.Gemini.Stops;
        h.Window.StopBackgroundWork();
        Assert.True(h.Gemini.Stops > beforeExit);
    });

    [Fact]
    public Task gemini_answer_for_text_already_in_target_switches_dropdown_without_second_request() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        h.Window.TgtCombo.SelectedItem = "Deutsch";
        var run = h.Start("Hallo Welt");
        Assert.Single(h.Gemini.Requests).SetResult("Hello world", "DE");
        await run;
        Assert.Single(h.Gemini.Requests);
        Assert.Equal("Englisch (US)", h.Window.TgtCombo.SelectedItem);
    });

    [Fact]
    public Task swap_with_translation_exchanges_languages_and_texts_without_premature_send() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        h.Window.SrcCombo.SelectedItem = "Englisch";
        h.Window.TgtCombo.SelectedItem = "Deutsch";
        var run = h.Start("This is a long enough sentence to trigger paste detection.");
        Assert.Single(h.Gemini.Requests).SetResult("Das ist ein langer genuger Satz für die Erkennung.", "EN");
        await run;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        h.Window.Swap_Click(h.Window, new RoutedEventArgs());

        Assert.Equal("Deutsch", h.Window.SrcCombo.SelectedItem);
        Assert.Equal("Englisch (US)", h.Window.TgtCombo.SelectedItem);
        Assert.Equal("Das ist ein langer genuger Satz für die Erkennung.", h.Window.SrcBox.Text);
        Assert.Equal("This is a long enough sentence to trigger paste detection.", h.Window.TgtBox.Text);
        // Swap must not fire an immediate paste-like request before the debounce timer.
        Assert.Single(h.Gemini.Requests);
    });

    [Fact]
    public Task swap_without_translation_keeps_source_text_and_swaps_languages() => dispatcher.Run(() =>
    {
        using var h = new Harness(gemini: true);
        h.Window.SrcCombo.SelectedItem = "Englisch";
        h.Window.TgtCombo.SelectedItem = "Deutsch";
        h.Window.SrcBox.Text = "Hallo";

        h.Window.Swap_Click(h.Window, new RoutedEventArgs());

        Assert.Equal("Deutsch", h.Window.SrcCombo.SelectedItem);
        Assert.Equal("Englisch (US)", h.Window.TgtCombo.SelectedItem);
        Assert.Equal("Hallo", h.Window.SrcBox.Text);
        Assert.Empty(h.Window.TgtBox.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void off_screen_saved_geometry_is_clamped_into_virtual_screen()
    {
        var screen = new Rect(0, 0, 1920, 1080);
        var rect = MainWindow.ParseGeometry("3000,2000,940,560", screen, 640, 400);
        Assert.NotNull(rect);
        Assert.Equal(980, rect.Value.Left);
        Assert.Equal(520, rect.Value.Top);
        Assert.Equal(940, rect.Value.Width);
        Assert.Equal(560, rect.Value.Height);

        var tiny = MainWindow.ParseGeometry("-500,-200,100,100", screen, 640, 400);
        Assert.NotNull(tiny);
        Assert.Equal(0, tiny.Value.Left);
        Assert.Equal(0, tiny.Value.Top);
        Assert.Equal(640, tiny.Value.Width);
        Assert.Equal(400, tiny.Value.Height);

        Assert.Null(MainWindow.ParseGeometry("Infinity,0,940,560", new Rect(0, 0, 0, 0), 640, 400));
        Assert.Null(MainWindow.ParseGeometry("NaN,0,940,560", screen, 640, 400));
    }

    [Fact]
    public Task streaming_shows_partial_text_disables_copy_and_clears_on_failure() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Start("Hello world");
        var req = Assert.Single(h.Gemini.Requests);
        req.OnPartial?.Invoke("Hallo");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.Equal("Hallo", h.Window.TgtBox.Text);
        Assert.False(h.Window.CopyBtn.IsEnabled);

        req.Answer.SetException(new Exception(Loc.StatusGeminiFailed));
        await run;

        Assert.Empty(h.Window.TgtBox.Text);
        Assert.True(h.Window.CopyBtn.IsEnabled);

        // A late partial callback arriving after a timeout/failure must never overwrite TgtBox or disable CopyBtn.
        req.OnPartial?.Invoke("Late stale partial");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(h.Window.TgtBox.Text);
        Assert.True(h.Window.CopyBtn.IsEnabled);
    });

    [Fact]
    public Task word_explanation_card_shows_for_word_and_hides_on_clear_or_deepl() => dispatcher.Run(async () =>
    {
        using var h = new Harness(gemini: true);
        var run = h.Start("Standstreifen");
        var req = Assert.Single(h.Gemini.Requests);
        Assert.True(req.Explain);
        req.SetResult("hard shoulder", "DE", "Befestigter Seitenstreifen auf Autobahnen für Pannenfälle.");
        await run;

        Assert.Equal("hard shoulder", h.Window.TgtBox.Text);
        Assert.Equal(Visibility.Visible, h.Window.NoteCard.Visibility);
        Assert.Equal("Befestigter Seitenstreifen auf Autobahnen für Pannenfälle.", h.Window.NoteBox.Text);

        h.Window.ClassicRb.IsChecked = true;
        Assert.Equal(Visibility.Collapsed, h.Window.NoteCard.Visibility);
        Assert.Empty(h.Window.NoteBox.Text);
    });

    [Fact]
    public Task show_for_user_restores_window_without_leaving_topmost_enabled() => dispatcher.Run(() =>
    {
        using var h = new Harness();
        h.Window.Topmost = true;
        h.Window.WindowState = WindowState.Minimized;

        h.Window.ShowForUser();

        Assert.Equal(WindowState.Normal, h.Window.WindowState);
        Assert.True(h.Window.IsVisible);
        Assert.False(h.Window.Topmost);
        h.Window.Hide();
        return Task.CompletedTask;
    });
}
