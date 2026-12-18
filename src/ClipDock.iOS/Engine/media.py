"""Fetch one public media item with the downloaders available on the device."""
import json
import re
import time
from pathlib import Path
from urllib.parse import urlsplit

from yt_dlp import YoutubeDL
from yt_dlp.downloader.dash import DashSegmentsFD
from yt_dlp.downloader.hls import HlsFD
from yt_dlp.downloader.http import HttpFD
from yt_dlp.networking.exceptions import HTTPError, RequestError
from yt_dlp.utils import DownloadError


class MediaError(Exception):
    pass


# What the site's answer means, the more specific first; the apps explain each in the display language.
REASONS = (
    ("protected", (" drm",)),
    ("live", ("live event will begin", "premieres in", "is_upcoming")),
    ("offline", ("not currently live",)),
    ("region", ("in your country", "in your region", "in your location", "from your location", "geo restrict", "geo-restrict")),
    ("login", ("sign in to", "sign in if", "--cookies", "login required", "log in", "logged-in", "need to log in", "private video",
               "members-only", "member only", "registered users", "requires authentication", "http error 401",
               "age-restricted", "for subscribers", "requires payment")),
    ("refused", ("http error 403", "http error 429", "too many requests", "ip address is blocked", "try again later", "not available on this app")),
    ("missing", ("http error 404", "http error 410", ": not found", "video unavailable", "video is unavailable", "has been removed",
                 "no longer available", "does not exist", "is unavailable", "not available")),
    ("page", ("unsupported url", "no media found", "does not contain a video", "no video formats found", "no video could be found")),
)


def reason(error):
    """The kind of failure an engine error tells of, or "download" when it tells none."""
    text = " " + str(error).lower()
    if "requested format is not available" in text:
        return "format"  # The site answered, but only with a kind of stream this device cannot save.
    return next((kind for kind, phrases in REASONS if any(phrase in text for phrase in phrases)), "download")


class QuietLogger:
    # Extractor diagnostics may contain signed URLs or cookies.
    def debug(self, message): pass
    def warning(self, message): pass
    def error(self, message): pass


FILES = {"http": HttpFD, "https": HttpFD}
SEGMENTS = {"m3u8": HlsFD, "m3u8_native": HlsFD, "http_dash_segments": DashSegmentsFD}


# H.264 and HEVC, or nothing said. Most iPhones cannot play AV1, which YouTube offers a little larger than the rest.
PLAYABLE = "[vcodec~=?'^(avc|h26|hev|hvc)']"


def whole(protocols, separate_first, kind=""):
    """Picture and sound, the best first."""
    supported = "[protocol~='^(" + "|".join(protocols) + ")$']"
    picture = f"[ext=mp4]{kind}{supported}"
    combined, separate = f"b{picture}", f"bv{picture}+ba[ext=m4a]{supported}"
    return [*((separate, combined) if separate_first else (combined, separate)),
            # HLS names the sound "mp4" as well.
            f"bv{picture}+ba[ext=mp4]{supported}"]


def without_tags(path):
    """Sound in pieces of plain AAC has a tag (ID3) before each piece, which Android takes for the end of all sound."""
    clean = path.with_suffix(".clean")
    with path.open("rb") as source:
        # A picture can be larger than the memory: it is only looked at.
        if source.read(3) != b"ID3":
            return
        source.seek(0)
        with clean.open("wb") as target:
            while len(head := source.read(7)) == 7:
                if head.startswith(b"ID3"):
                    head += source.read(3)
                    source.seek(head[6] << 21 | head[7] << 14 | head[8] << 7 | head[9], 1)
                    continue
                size = (head[3] & 3) << 11 | head[4] << 3 | head[5] >> 5
                if head[0] != 0xFF or head[1] & 0xF6 != 0xF0 or size < 7:
                    return  # Another kind of sound.
                target.write(head + source.read(size - 7))
    clean.replace(path)


def playlist_length(manifest):
    """The seconds its pieces add up to; 0 when some of them, such as advertisements, are left out."""
    if "#ANVATO-SEGMENT-INFO" in manifest or "#UPLYNK-SEGMENT" in manifest:
        return 0
    return sum(float(seconds) for seconds in re.findall(r"^#EXTINF:\s*([\d.]+)", manifest, re.MULTILINE))


def download(link, directory, progress, *, segmented=False):
    """Return a title and local filenames. The caller owns the temporary directory.

    segmented: streams in pieces count as much as files. Otherwise they are taken where a site has nothing else.
    """
    protocols = {**FILES, **SEGMENTS}
    supported = "[protocol~='^(" + "|".join(protocols) + ")$']"
    formats = "/".join([
        *([] if segmented else whole(FILES, False, PLAYABLE)), *whole(protocols, True, PLAYABLE),
        *whole(protocols, True), *(f"{kind}{supported}" for kind in ("b", "ba", "bv")),
    ])
    options = {
        "format": formats, "noplaylist": True, "playlistend": 1,
        # Full HD is as much as a phone shows; a film in 4K would fill it.
        "format_sort": ["lang", "res:1080", "vcodec:h264", "acodec:aac"],
        "extract_flat": "in_playlist", "cachedir": False, "socket_timeout": 20,
        "js_runtimes": {}, "quiet": True, "noprogress": True,
        "logger": QuietLogger(), "skip_unavailable_fragments": False,
    }

    def update(percent):
        if not progress(percent):
            raise MediaError("cancelled")

    def wait(n):
        """Before another attempt, longer each time: a phone that changes networks is back within a minute."""
        end = time.monotonic() + min(2 ** n, 20)
        while time.monotonic() < end:
            update(-1)  # Says so when the user has had enough.
            time.sleep(0.2)

    options.update(retries=8, fragment_retries=6, retry_sleep_functions={"http": wait, "fragment": wait})

    update(-1)
    with YoutubeDL(options) as engine:
        info = engine.extract_info(link, download=False)
        if (info and info.get("_type") in ("multi_video", "playlist")
                and info.get("extractor_key") in ("Twitter", "Generic")):
            entry = next(iter(info.get("entries") or []), None)
            info = engine.process_ie_result(entry, download=False) if entry else None
        if info and info.get("is_live"):
            raise MediaError("live")
        if not info or info.get("_type", "video") != "video":
            raise MediaError("single")
        tracks = info.get("requested_formats") or [info]
        if len(tracks) == 1:
            # Preserve both kinds of media when the source offers both.
            for codec in ("vcodec", "acodec"):
                if info.get(codec) == "none" and any(
                    f.get(codec) not in (None, "none") and f.get("ext") != "mhtml"
                    for f in info.get("formats", [])
                ):
                    raise MediaError("format")
        files, lengths = [], []
        remux = len(tracks) == 2
        for index, track in enumerate(tracks):
            url = track.get("url", "")
            if urlsplit(url).scheme not in ("http", "https") or track.get("has_drm"):
                raise MediaError("format")
            ext = track.get("ext", "")
            if not (ext.isascii() and ext.isalnum() and len(ext) <= 8):
                raise MediaError("format")
            # The iPhone cannot open these; better said before they are fetched than after.
            if segmented and ext in ("webm", "mkv", "ogv", "flv", "avi", "wmv"):
                raise MediaError("format")
            path = Path(directory) / f"track{index}.{ext}"

            def hook(status):
                total = status.get("total_bytes") or status.get("total_bytes_estimate")
                percent = min(1, status.get("downloaded_bytes", 0) / total) if total else None
                update(int(100 * (index + percent) / len(tracks)) if percent is not None else -1)

            update(int(100 * index / len(tracks)))
            descriptor = {**info, **track}
            descriptor.pop("requested_formats", None)
            downloader_type = protocols.get(track.get("protocol"))
            if not downloader_type:
                raise MediaError("format")
            downloader = downloader_type(engine, options)
            if downloader_type is HlsFD:
                manifest = descriptor.get("hls_media_playlist_data")
                if not manifest:
                    with engine.urlopen(downloader._prepare_url(descriptor, url)) as response:
                        descriptor["url"] = response.url
                        manifest = response.read().decode("utf-8-sig")
                if "#EXT-X-ENDLIST" not in {line.strip() for line in manifest.splitlines()}:
                    raise MediaError("live")  # Still being streamed.
                if not HlsFD.can_download(manifest, descriptor):
                    raise MediaError("format")
                descriptor["hls_media_playlist_data"] = manifest
            remux |= downloader_type is not HttpFD
            downloader.add_progress_hook(hook)
            ok, _ = downloader.download(str(path), descriptor)
            if not ok or not path.is_file() or not path.stat().st_size:
                raise MediaError("download")
            if downloader_type is HlsFD:
                without_tags(path)
            files.append(path.name)
            # To notice when the pieces did not make a whole.
            lengths.append(playlist_length(manifest) if downloader_type is HlsFD else 0)
        return {"title": info.get("title") or "ClipDock", "files": files, "remux": remux, "lengths": lengths}


def run(link, directory, progress, *, segmented=False):
    try:
        try:
            result = download(link, directory, progress, segmented=segmented)
        except HTTPError as error:
            # The page was read, and the video behind it refused. Asked for once more, the new address mostly works.
            if error.status not in (403, 410):
                raise
            for file in Path(directory).iterdir():
                file.unlink()
            result = download(link, directory, progress, segmented=segmented)
        return json.dumps(result)
    except MediaError as error:
        return json.dumps({"error": str(error)})
    except (DownloadError, RequestError) as error:
        return json.dumps({"error": reason(error)})
    except OSError:
        return '{"error":"download"}'
