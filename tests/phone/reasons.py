"""How the phones' engine (media.py) tells why a save failed, for messages of yt-dlp as it words them."""
import os
import sys
from pathlib import Path

root = Path(globals().get("__file__") or os.environ["CLIPDOCK_ROOT"] + "/tests/phone/reasons.py").resolve().parents[2]
sys.path.insert(0, str(root / "src" / "ClipDock.iOS" / "Engine"))
import media  # noqa: E402

COOKIES = " Use --cookies-from-browser or --cookies for the authentication. See  https://github.com/yt-dlp/yt-dlp/wiki/FAQ  for how to manually pass cookies"
CASES = [
    ("login", "ERROR: [youtube] a: Sign in to confirm your age. This video may be inappropriate for some users." + COOKIES),
    ("login", "ERROR: [youtube] a: Sign in to confirm you’re not a bot." + COOKIES),
    ("login", "ERROR: [youtube] a: Private video. Sign in if you've been granted access to this video"),
    ("login", "ERROR: [vimeo] 1: The web client only works when logged-in. Use --cookies, --cookies-from-browser, --username and --password, --netrc-cmd, or --netrc (vimeo) to provide account credentials."),
    ("login", "ERROR: [twitch:vod] 1: This video is only available for subscribers"),
    ("login", "ERROR: [a] b: Please sign in. Use --cookies, --cookies-from-browser, --username and --password or --netrc to provide account credentials"),
    ("login", "ERROR: [Instagram] a: Instagram sent an empty media response. Check if this post is accessible in your browser without being logged-in."),
    ("login", "ERROR: [Reddit] a: Account authentication is required. Use --cookies, --cookies-from-browser, --username and --password, --netrc-cmd, or --netrc (reddit) to provide account credentials."),
    ("region", "ERROR: [youtube] a: Video unavailable. The uploader has not made this video available in your country"),
    ("region", "ERROR: [a] b: This content is not available in your region"),
    ("missing", "ERROR: [youtube] a: This video is unavailable"),
    ("missing", "ERROR: [vimeo] 1: Unable to download webpage: HTTP Error 404: Not Found (caused by <HTTPError 404: Not Found>)"),
    ("missing", "ERROR: [dailymotion] x1: Not found."),
    ("missing", "ERROR: [twitter] 1: Requested tweet is unavailable"),
    ("refused", "ERROR: [generic] a: Unable to download webpage: HTTP Error 403: Forbidden (caused by <HTTPError 403: Forbidden>)"),
    ("refused", "ERROR: [TikTok] 1: Your IP address is blocked from accessing this post"),
    ("refused", "ERROR: [generic] a: Unable to download webpage: HTTP Error 429: Too Many Requests"),
    # YouTube says so to a device that asked too often; the video is there.
    ("refused", "ERROR: [youtube] a: Video unavailable. This content isn't available, try again later."),
    ("refused", "ERROR: [youtube] a: The following content is not available on this app.. Watch on the latest version of YouTube."),
    ("page", "ERROR: Unsupported URL: https://example.com/"),
    ("page", "ERROR: [Instagram] a: No video formats found!; please report this issue on  https://github.com/yt-dlp/yt-dlp/issues"),
    ("protected", "ERROR: [a] b: This video is DRM protected"),
    ("live", "ERROR: [youtube] a: This live event will begin in 3 hours."),
    ("live", "ERROR: [youtube] a: Premieres in 2 hours"),
    ("offline", "ERROR: [twitch:stream] a: The channel is not currently live"),
    ("offline", "ERROR: [youtube:tab] UCx: The channel is not currently live"),
    ("format", "ERROR: [generic] a: Requested format is not available. Use --list-formats for a list of available formats"),
    # Nothing on the phones says more than to check the connection and the link.
    ("download", "ERROR: [generic] a: Unable to download webpage: Failed to resolve 'a.example' ([Errno 11001] getaddrinfo failed)"),
    ("download", "ERROR: [generic] a: Unable to download webpage: [SSL: CERTIFICATE_VERIFY_FAILED] certificate verify failed: certificate has expired"),
    ("download", "ERROR: [a] b: An extractor error has occurred. (caused by KeyError('data')); please report this issue on  https://github.com/yt-dlp/yt-dlp/issues"),
    ("download", "ERROR: [a] b: Unable to download JSON metadata: HTTP Error 400: Bad Request"),
]

wrong = [(kind, media.reason(Exception(text)), text) for kind, text in CASES if media.reason(Exception(text)) != kind]
for kind, found, text in wrong:
    print(f"FAIL expected {kind}, got {found}: {text}")
print(f"{len(CASES) - len(wrong)} of {len(CASES)} engine errors are told by their kind")
sys.stdout.flush()
if wrong:
    sys.exit(1)
