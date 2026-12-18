using System.Text.RegularExpressions;
using Localization = ClipDock.Core.Localization;

namespace ClipDock.App;

// Says in the display language what a failed save means and what to do next, above the engine's own words. The engine
// reports in English and with advice for its command line; its message stays below, since it names the exact cause.
public static partial class DownloadFailure
{
    private const string TwitterHint = "Xの動画情報を取得できませんでした。ログインや投稿の公開条件が影響する場合があります。「ログイン」からClipDock内でXにログインし、「この保存にログイン情報を使う」をONにして再試行してください。接続済みならログインし直すか、ClipDockを開き直して保存エンジンを更新してください。";

    // A drive that was unplugged, a folder without the right to write, a network share that is gone.
    internal const string DestinationHint = "保存先のフォルダーに書き込めません。ドライブがつながっているか確認するか、「保存先を変更」で別の場所を選んでから保存し直してください。";

    private const string SpaceHint = "保存先の空き容量が足りません。空きを増やすか、「保存先を変更」で別の場所を選んでから保存し直してください。";
    private const string InUseHint = "前回の作業ファイルを、ほかのプログラムが使用しています。少し待ってから再試行してください。";
    private const string ConnectionHint = "サイトに接続できませんでした。インターネット接続とURLを確認して、再試行してください。";

    // The first cause with a matching phrase applies, so the more specific ones come first.
    private static readonly (string Hint, string[] Phrases)[] Causes =
    [
        (SpaceHint,
            ["No space left on device", "[Errno 28]", "[WinError 112]"]),
        (InUseHint, ["being used by another process", "[WinError 32]"]),
        (DestinationHint, ["Permission denied", "[WinError 3]", "[WinError 5]", "[WinError 21]", "unable to open for writing"]),
        ("DRM（コピー防止）で保護された動画のため、保存できません。", [" DRM"]),
        ("お住まいの地域からは視聴できない動画です。", ["in your country", "in your region", "in your location", "from your location", "geo restriction", "geo-restrict"]),
        ("音声を取り出せませんでした。音声のない動画か、受け取ったファイルが動画ではない可能性があります。ブラウザーでページを開いて確認してください。", ["unable to obtain file audio codec"]),
        ("まだ始まっていない配信・プレミア公開です。始まってから再試行してください。", ["live event will begin", "Premieres in", "Premiere will begin"]),
        ("いまは配信されていません。配信中にもう一度試すか、過去の配信の動画ページのURLを入力してください。", ["not currently live"]),
        ("ログインが必要な動画です。「ログイン」からサイトにサインインし、「この保存にログイン情報を使う」をONにして再試行してください。",
            ["Sign in to", "Sign in if", "--cookies", "login required", "need to log in", "Private video", "members-only", "registered users", "requires authentication", "HTTP Error 401",
                "age-restricted", "without being logged-in", "for subscribers", "channel's members", "member only", "requires payment", "有料です"]),
        ("短い間にアクセスが集中したため、サイトに制限されています。時間をおいて再試行してください。", ["HTTP Error 429", "Too Many Requests", "rate-limit", "rate limit", "try again later"]),
        ("サイトに接続を拒否されました。時間をおいて再試行してください。ログインが必要なサイトなら、「ログイン」からサインインしてください。", ["HTTP Error 403", "IP address is blocked", "not available on this app"]),
        ("動画が見つかりません。削除や非公開になっていないか、ブラウザーでページを開いて確認してください。",
            ["HTTP Error 404", "HTTP Error 410", ": Not found", "video is unavailable", "Video unavailable", "has been removed", "no longer available", "been terminated", "does not exist",
                "recording is not available", "Video not available", "tweet is unavailable", "content isn't available"]),
        ("このページからの保存には対応していません。動画そのもののページのURLか確認してください。", ["Unsupported URL", "No media found", "does not contain a video"]),
        ("動画が見つかりませんでした。写真だけの投稿でないか確認してください。動画があるのに保存できないときは、ClipDockを開き直すと、保存エンジンの更新を確認します。", ["No video formats found", "is not a video"]),
        ("選んだ形式で保存できる動画・音声がありません。別の形式や画質を選ぶか、動画そのもののページのURLか確認してください。", ["Requested format is not available"]),
        ("安全な接続を確認できませんでした。パソコンの日付と時刻が正しいか確認してから、再試行してください。", ["CERTIFICATE_VERIFY_FAILED"]),
        ("受け取ったファイルをMP4・MP3に変換できませんでした。保存先の空き容量を確認するか、別の画質や形式で試してください。", ["conversion failed"]),
        (ConnectionHint,
            ["getaddrinfo failed", "Failed to resolve", "timed out", "Connection refused", "Connection reset", "Connection aborted", "Network is unreachable", "RemoteDisconnected", "TransportError", "HTTP Error 5"]),
        ("動画の情報を読み取れませんでした。サイトの変更が原因のことがあります。ClipDockを開き直すと、保存エンジンの更新を確認します。",
            ["Unable to extract", "Failed to extract", "please report this issue"])
    ];

    // Advice for the engine's command line, and the second copy of a network error.
    [GeneratedRegex(@"(;? ?please report this issue on .*|( If it is not, then)? ?\buse --[a-z].*| \(caused by .*\))$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex EngineAdvice();

    // The disk is full or not there, a file is in use, or the line is down: what was fetched so far is as good as before. Not
    // an answer of the site, which can fail for "the rest from here" alone.
    internal static bool IsPassing(string error) => !error.Contains("HTTP Error", StringComparison.OrdinalIgnoreCase) && Causes.Where(cause => cause.Hint is SpaceHint or InUseHint or DestinationHint or ConnectionHint)
        .Any(cause => cause.Phrases.Any(phrase => error.Contains(phrase, StringComparison.OrdinalIgnoreCase)));

    // The page was read, and the video behind it refused.
    internal static bool IsStaleAddress(string error) => error.Contains("unable to download video data: HTTP Error 403", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("unable to download video data: HTTP Error 410", StringComparison.OrdinalIgnoreCase);

    public static string Describe(string? url, string? detail)
    {
        var message = WithoutHints(detail ?? "", out var known);
        var lines = message.Split('\n');
        var errors = lines.Where(line => line.StartsWith("ERROR:", StringComparison.Ordinal)).ToArray();
        // Warnings on the way to an error are not what went wrong.
        if (errors.Length > 0) message = string.Join('\n', lines.Where(line => !line.StartsWith("WARNING:", StringComparison.Ordinal)));
        // A message from the history has lost the engine's advice, perhaps the only words that told the cause.
        var hint = Hint(url, errors.Length > 0 ? string.Join('\n', errors) : message) ?? known;
        return hint is null ? message : Localization.Text(hint) + "\n" + WithoutAdvice(message);
    }

    // One piece of advice can end where another begins.
    private static string WithoutAdvice(string message)
    {
        while (EngineAdvice().Replace(message, "") is var shorter && shorter != message) message = shorter;
        return message;
    }

    private static string? Hint(string? url, string error)
    {
        bool Says(string phrase) => error.Contains(phrase, StringComparison.OrdinalIgnoreCase);
        if (Says("No video could be found in this tweet")) return IsTwitter(url) ? TwitterHint : null;
        return Causes.FirstOrDefault(cause => cause.Phrases.Any(Says)).Hint;
    }

    private static bool IsTwitter(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var page) && page.Scheme is "http" or "https" &&
        (ClipDock.Core.SiteSessionScope.IsDomain(page.Host, "x.com") || ClipDock.Core.SiteSessionScope.IsDomain(page.Host, "twitter.com"));

    // History keeps the described message, possibly in another display language or from an older version.
    private static string WithoutHints(string detail, out string? known)
    {
        known = null;
        var hints = Causes.Select(cause => cause.Hint).Append(TwitterHint)
            .SelectMany(hint => Localization.Languages.Select(language => (Hint: hint, Text: Localization.Text(hint, language) + "\n"))).ToArray();
        while (hints.FirstOrDefault(hint => detail.StartsWith(hint.Text, StringComparison.Ordinal)) is { Hint: { } hint, Text: { } text })
        {
            known = hint;
            detail = detail[text.Length..];
        }
        while (detail.StartsWith("Xの動画情報を取得できませんでした。", StringComparison.Ordinal) && detail.IndexOf('\n') is var newline && newline >= 0)
            detail = detail[(newline + 1)..];
        return detail;
    }
}
