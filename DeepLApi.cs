using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NaxTranslate;

/// <summary>DeepL rejected the access token, so it has to be renewed before trying again.</summary>
public sealed class AuthExpiredException() : Exception("DeepL rejected the login token.");

/// <summary>
/// DeepL refuses more translations for now because a usage limit was reached: 456 means the
/// character quota, 429 means too many requests. Retrying at once would only use up more of it.
/// </summary>
public sealed class LimitReachedException(int status) : Exception($"DeepL usage limit reached (HTTP {status}).")
{
    public int Status { get; } = status;
}

public static class DeepLApi
{
    const string ProEndpoint = "https://oneshot-pro.www.deepl.com/v1/translate";

    static readonly string InstanceId = Guid.NewGuid().ToString();

    sealed class TranslationRequest
    {
        [JsonPropertyName("text")]           public string[]  Text          { get; init; } = [];
        [JsonPropertyName("target_lang")]    public string    TargetLang    { get; init; } = "";
        [JsonPropertyName("source_lang")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                                             public string?   SourceLang    { get; init; }
        [JsonPropertyName("language_model")] public string    LanguageModel { get; init; } = "next-gen";
        [JsonPropertyName("app_information")]public AppInfo   AppInformation{ get; init; } = new();
    }

    sealed class AppInfo
    {
        [JsonPropertyName("os")]          public string Os         { get; init; } = "windows";
        [JsonPropertyName("os_version")]  public string OsVersion  { get; init; } = "";
        [JsonPropertyName("app_version")] public string AppVersion { get; init; } = "1.0.0";
        [JsonPropertyName("app_build")]   public string AppBuild   { get; init; } = "1.0.0";
        [JsonPropertyName("instance_id")] public string InstanceId { get; init; } = "";
    }

    sealed class TranslationResponse
    {
        [JsonPropertyName("translations")] public Translation[] Translations { get; init; } = [];
    }

    sealed class Translation
    {
        [JsonPropertyName("text")]                     public string  Text  { get; init; } = "";
        [JsonPropertyName("detected_source_language")] public string? DetectedSourceLanguage { get; init; }
    }

    public static readonly Dictionary<string, string> SrcLangs = new()
    {
        ["Automatisch"]   = "auto",
        ["Deutsch"]       = "de",
        ["Englisch"]      = "en",
        ["Türkisch"]      = "tr",
    };

    public static readonly Dictionary<string, string> TgtLangs = new()
    {
        ["Deutsch"]        = "de",
        ["Englisch (US)"]  = "en-US",
        ["Englisch (GB)"]  = "en-GB",
        ["Türkisch"]       = "tr",
    };

    /// <summary>The most characters one translation may send. Longer texts are never sent.</summary>
    public const int MaxChars = 5000;

    public static async Task<(string Text, string? DetectedLang)> TranslateAsync(
        string text,
        string tgtLang,
        string srcLang          = "auto",
        string? accessToken     = null,
        bool   nextGen          = false,
        CancellationToken ct    = default,
        ResilientHttp? http     = null)
    {
        // Every character counts against the account's quota, so a long clipboard must never
        // go out by accident. The window checks this too and explains it to the user.
        if (text.Length > MaxChars)
            throw new ArgumentException($"Text has {text.Length} characters, the limit is {MaxChars}.", nameof(text));

        var body = new TranslationRequest
        {
            Text          = [text],
            TargetLang    = tgtLang,
            SourceLang    = srcLang == "auto" ? null : srcLang,
            LanguageModel = nextGen ? "next-gen" : "latency_optimized",
            AppInformation = new AppInfo
            {
                OsVersion  = Environment.OSVersion.VersionString,
                InstanceId = InstanceId,
            },
        };

        using var resp = await (http ?? Net.Shared).SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, ProEndpoint)
            {
                Content = JsonContent.Create(body),
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (!string.IsNullOrEmpty(accessToken))
                req.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            return req;
        }, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AuthExpiredException();
        if ((int)resp.StatusCode is 456 or 429)
            throw new LimitReachedException((int)resp.StatusCode);
        // The body is JSON with a trace id that means nothing to the user, so only the code is shown.
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)resp.StatusCode}");

        var result = JsonSerializer.Deserialize<TranslationResponse>(raw);
        var first  = result?.Translations.FirstOrDefault()
                     ?? throw new Exception(Loc.NoTranslation);

        return (first.Text, first.DetectedSourceLanguage);
    }

    /// <summary>
    /// Returns the target to switch to when DeepL detected that the text is already in the
    /// target language: German goes to English (US), every other language to German.
    /// Returns null when the target can stay.
    /// </summary>
    public static string? AutoTarget(string? detectedLang, string tgtLang)
    {
        if (string.IsNullOrEmpty(detectedLang)) return null;
        var detected = detectedLang.Split('-')[0];
        var target   = tgtLang.Split('-')[0];
        if (!detected.Equals(target, StringComparison.OrdinalIgnoreCase)) return null;
        return detected.Equals("de", StringComparison.OrdinalIgnoreCase) ? "en-US" : "de";
    }

    /// <summary>
    /// Decides whether the languages switch after a translation came back in the target language.
    /// That happens with automatic detection, and also when a fixed source language does not match
    /// the text, for example German text with "English" picked as the source. In that case the
    /// source becomes the detected language, so the next request does not claim the wrong one.
    /// Returns null when nothing switches.
    /// </summary>
    public static (string Src, string Tgt)? AutoSwitch(string srcLang, string? detectedLang, string tgtLang)
    {
        if (AutoTarget(detectedLang, tgtLang) is not { } newTgt) return null;
        var detected = detectedLang!.Split('-')[0].ToLowerInvariant();
        if (srcLang == "auto") return ("auto", newTgt);
        // A fixed source that matches the text means the user really asked for the same language
        // on both sides, so nothing is switched.
        if (srcLang.Split('-')[0].Equals(detected, StringComparison.OrdinalIgnoreCase)) return null;
        var newSrc = SrcLangs.ContainsValue(detected) ? detected : "auto";
        return (newSrc, newTgt);
    }

    /// <summary>
    /// Returns the source and target codes after the swap button is pressed. With automatic
    /// detection the language DeepL detected takes the place of the source. When nothing was
    /// detected yet, or the old source is not a target language, the new target follows the
    /// same rule as <see cref="AutoTarget"/>: German goes to English (US), everything else to German.
    /// </summary>
    public static (string Src, string Tgt) Swap(string srcCode, string tgtCode, string? detectedLang)
    {
        var newSrc = tgtCode.Split('-')[0].ToLowerInvariant();
        var oldSrc = srcCode == "auto" ? detectedLang?.Split('-')[0].ToLowerInvariant() : srcCode;
        var newTgt = oldSrc == null ? null
                   : TgtLangs.Values.FirstOrDefault(v => v.Split('-')[0] == oldSrc);
        if (newTgt == null || newTgt.Split('-')[0] == newSrc)
            newTgt = newSrc == "de" ? "en-US" : "de";
        return (newSrc, newTgt);
    }

    public static bool IsTokenExpired(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return true;
            var base64 = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(pad));
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("exp", out var exp)) return true;
            var expiry = DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64());
            return expiry < DateTimeOffset.UtcNow.AddMinutes(2);
        }
        catch { return true; }
    }
}
