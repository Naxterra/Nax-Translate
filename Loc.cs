namespace NaxTranslate;

public static class Loc
{
    public static string Current { get; private set; } = "de";
    public static event Action? Changed;

    public static void SetLanguage(string lang)
    {
        if (Current == lang) return;
        Current = lang;
        Changed?.Invoke();
    }

    static bool En => Current == "en";

    public static string AppTitle        => "Nax-Translate";
    public static string AboutBlurb      => En ? "A fast translator for Windows with DeepL Pro and Gemini."
                                               : "Ein schneller Übersetzer für Windows mit DeepL Pro und Gemini.";
    public static string AboutAuthor     => En ? "Author"                                  : "Autor";
    public static string BtnConnect      => En ? "Settings"                                : "Einstellungen";
    public static string MenuLogin        => En ? "Log in to DeepL"                         : "Bei DeepL anmelden";
    public static string MenuSwitch      => En ? "Switch DeepL account"                    : "DeepL-Konto wechseln";
    public static string MenuLogout      => En ? "Log out of DeepL"                        : "Von DeepL abmelden";
    public static string MenuGeminiConnect => En ? "Connect Gemini" : "Mit Gemini verbinden";
    public static string MenuGeminiDisconnect => En ? "Disconnect Gemini" : "Gemini trennen";
    public static string StatusGeminiChecking => En ? "Checking the Gemini sign-in…" : "Gemini-Anmeldung wird geprüft…";
    public static string StatusGeminiConnected => En ? "Connected to Gemini." : "Mit Gemini verbunden.";
    public static string StatusGeminiDisconnectedNow => En ? "Gemini is disconnected. No text is sent until you connect it again." : "Gemini ist getrennt. Bis zur nächsten Verbindung wird kein Text verschickt.";
    public static string StatusGeminiDisconnected => En ? "Gemini is disconnected. Click ⚙ Settings → Connect Gemini." : "Gemini ist getrennt. Bitte ⚙ Einstellungen → Mit Gemini verbinden.";
    public static string StatusGeminiNotSignedIn => En ? "Sign in to the agy CLI with your Google account by running \"agy\" once, then connect again." : "Einmal „agy“ starten und mit dem Google-Konto anmelden, dann erneut verbinden.";
    public static string StatusGeminiNotFound => En ? "Install the agy CLI, sign in with Google by running \"agy\" once, then connect again." : "Die agy CLI installieren, einmal „agy“ starten und mit Google anmelden, dann erneut verbinden.";
    public static string StatusGeminiAuthTimeout => En ? "Gemini sign-in check timed out." : "Zeitüberschreitung bei der Gemini-Anmeldeprüfung.";
    public static string StatusGeminiTimeout => En ? "Gemini translation timed out. Please try again." : "Zeitüberschreitung bei der Gemini-Übersetzung. Bitte erneut versuchen.";
    public static string StatusGeminiFailed => En ? "Gemini could not complete the translation. Check your sign-in and usage limit, then try again." : "Gemini konnte die Übersetzung nicht abschließen. Anmeldung und Nutzungslimit prüfen und erneut versuchen.";
    public static string StatusGeminiUnexpectedTool => En ? "Gemini tried to use a tool. The translation was rejected." : "Gemini wollte ein Werkzeug verwenden. Die Übersetzung wurde verworfen.";
    public static string StatusGeminiAgentUnconfirmed => En ? "The agy CLI did not confirm the tool-free translation agent, so no text was sent. An update of the agy CLI may need a newer Nax-Translate." : "Die agy CLI hat den Übersetzungsagenten ohne Werkzeuge nicht bestätigt, daher wurde kein Text gesendet. Nach einem Update der agy CLI ist eventuell ein neueres Nax-Translate nötig.";
    public static string BtnClear        => En ? "Clear"                                   : "Löschen";
    public static string BtnCopy         => En ? "Copy"                                    : "Kopieren";
    public static string WordMeaning     => En ? "Meaning"                                 : "Bedeutung";
    public static string StatusReady     => En ? "Ready"                                   : "Bereit";
    public static string StatusChecking  => En ? "Checking login…"                         : "Anmeldung wird geprüft…";
    public static string StatusBrowser   => En ? "Log in in the browser, then click \"Open app\". If nothing happens, copy the page address from the address bar."
                                               : "Im Browser anmelden, dann „App öffnen“ klicken. Passiert nichts, die Adresse aus der Adressleiste kopieren.";
    public static string StatusLoggedIn  => En ? "Logged in."                              : "Angemeldet.";
    public static string StatusLoggedOut => En ? "Logged out."                             : "Abgemeldet.";
    public static string StatusCancelled => En ? "Login cancelled or failed."              : "Anmeldung abgebrochen oder fehlgeschlagen.";
    public static string StatusNotAuth   => En ? "Not logged in to DeepL. Click ⚙ Settings." : "Nicht bei DeepL angemeldet. Bitte ⚙ Einstellungen klicken.";
    public static string StatusCopied    => En ? "Copied."                                 : "Kopiert.";
    public static string StatusClipboardBusy => En ? "The clipboard is in use by another program. Please try again."
                                                   : "Die Zwischenablage wird von einem anderen Programm benutzt. Bitte noch einmal versuchen.";
    public static string StatusUnusableReply => En ? "The answer was not a translation, even after asking twice. Please try again or pick another engine."
                                                   : "Die Antwort war auch beim zweiten Versuch keine Übersetzung. Bitte noch einmal versuchen oder eine andere Übersetzung wählen.";
    public static string NoTranslation   => En ? "No translation received."                : "Keine Übersetzung erhalten.";
    public static string StatusLimitReached => En ? "DeepL is not accepting more translations right now because a usage limit was reached. Please try again later."
                                                  : "DeepL nimmt gerade keine weiteren Übersetzungen an, weil ein Nutzungslimit erreicht ist. Bitte später noch einmal versuchen.";
    public static string StatusTooLong(int length) =>
        En ? $"The text has {length} characters and was not sent. Please shorten it to {DeepLApi.MaxChars}."
           : $"Der Text hat {length} Zeichen und wurde nicht verschickt. Bitte auf {DeepLApi.MaxChars} kürzen.";
    public static string StatusTranslating => En ? "Translating…"                          : "Übersetze…";
    public static string StatusError     => En ? "Error: "                                 : "Fehler: ";
    public static string StatusOffline   => En ? "No connection to DeepL. Retrying automatically…"
                                               : "Keine Verbindung zu DeepL. Neuer Versuch läuft automatisch…";

    public static string ToneNatural      => En ? "Natural"                                 : "Natürlich";
    public static string ToneFormal       => En ? "Formal"                                  : "Sie";
    public static string ToneInformal     => En ? "Informal"                                : "Du";
    public static string ToneNaturalTip   => En ? "Translates naturally and picks du or Sie to suit the text."
                                                : "Übersetzt natürlich und wählt du oder Sie passend zum Text.";
    public static string ToneFormalTip    => En ? "Uses the formal form of address (Sie)." : "Verwendet die förmliche Anrede (Sie).";
    public static string ToneInformalTip  => En ? "Uses the informal form of address (du)." : "Verwendet die vertraute Anrede (du).";

    public static string MenuStartup      => En ? "Start with Windows"                      : "Mit Windows starten";
    public static string MenuAbout        => En ? "About"                                   : "Über";
    public static string MenuStartInTray  => En ? "Start in the tray"                       : "Im Infobereich starten";
    public static string MenuMinimizeToTray => En ? "Minimize to the tray"                  : "In den Infobereich minimieren";
    public static string TrayOpen         => En ? "Open"                                    : "Öffnen";
    public static string TrayExit         => En ? "Exit"                                    : "Beenden";
    public static string TrayStartedHint  => En ? "Runs in the tray. Click here or the tray icon to open it, or press Ctrl+C+C to translate."
                                                : "Läuft im Infobereich. Zum Öffnen hier oder auf das Symbol klicken, oder mit Strg+C+C übersetzen.";

    public static string StatusTranslated(string? lang, string engine, TimeSpan took)
    {
        var secs = took.TotalSeconds.ToString("0.0", En ? System.Globalization.CultureInfo.InvariantCulture
                                                        : System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
        return lang != null
            ? (En ? $"Translated by {engine} in {secs} s (detected: {lang})" : $"Übersetzt mit {engine} in {secs} s (erkannt: {lang})")
            : (En ? $"Translated by {engine} in {secs} s" : $"Übersetzt mit {engine} in {secs} s");
    }
}
