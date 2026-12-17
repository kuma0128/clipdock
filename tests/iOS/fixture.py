"""Serve original video and audio fixtures to the iPhone simulator."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import BytesIO
from pathlib import Path
import math
import socket
import struct
import time
import wave

buffer = BytesIO()
with wave.open(buffer, "wb") as sample:
    sample.setparams((1, 2, 8000, 0, "NONE", ""))
    sample.writeframes(b"".join(struct.pack("<h", int(4096 * math.sin(i * math.tau * 440 / 8000)))
                                for i in range(4000)))
page = b'<html><head><title>ClipDock Sample</title></head><body><video src="/sample.mp4" controls></video></body></html>'
manifest = b"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT0.6S">
<Period><AdaptationSet mimeType="video/mp4"><Representation id="v" codecs="avc1.64000A" bandwidth="45000">
<BaseURL>picture.mp4</BaseURL></Representation></AdaptationSet>
<AdaptationSet mimeType="audio/mp4"><Representation id="a" codecs="mp4a.40.2" bandwidth="24000">
<BaseURL>sound.m4a</BaseURL></Representation></AdaptationSet></Period></MPD>"""
hls = b"""#EXTM3U
#EXT-X-TARGETDURATION:1
#EXT-X-MEDIA-SEQUENCE:0
#EXTINF:0.664,
part0.ts
#EXTINF:0.600,
part1.ts
#EXT-X-ENDLIST
"""
# The same video encrypted, as some sites send it.
locked = hls.replace(b"part", b"locked").replace(
    b"#EXTINF", b'#EXT-X-KEY:METHOD=AES-128,URI="locked.key",IV=0x00000000000000000000000000000000\n#EXTINF', 1)
# Picture and sound apart, the sound as plain AAC with a tag before each piece.
packed = b"""#EXTM3U
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="sound",NAME="sound",DEFAULT=YES,URI="packed-sound.m3u8"
#EXT-X-STREAM-INF:BANDWIDTH=100000,RESOLUTION=160x90,CODECS="avc1.64000A,mp4a.40.2",AUDIO="sound"
segments.m3u8
"""
dash = b"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT0.6S">
<Period><AdaptationSet mimeType="video/mp4"><Representation id="v" codecs="avc1.64000A" bandwidth="45000">
<SegmentList timescale="10" duration="6"><Initialization sourceURL="init.m4s"/>
<SegmentURL media="part.m4s"/></SegmentList></Representation></AdaptationSet></Period></MPD>"""
fragmented = Path(__file__).with_name("fragmented.m4v").read_bytes()
first_fragment = fragmented.index(b"moof") - 4
responses = {
    "/segments.m3u8": ("application/vnd.apple.mpegurl", hls),
    "/live.m3u8": ("application/vnd.apple.mpegurl", hls.replace(b"#EXT-X-ENDLIST", b"")),
    "/part0.ts": ("video/mp2t", Path(__file__).with_name("part0.ts").read_bytes()),
    "/part1.ts": ("video/mp2t", Path(__file__).with_name("part1.ts").read_bytes()),
    "/locked.m3u8": ("application/vnd.apple.mpegurl", locked),
    "/locked.key": ("application/octet-stream", b"ClipDock test 16"),
    "/locked0.ts": ("video/mp2t", Path(__file__).with_name("locked0.ts").read_bytes()),
    "/locked1.ts": ("video/mp2t", Path(__file__).with_name("locked1.ts").read_bytes()),
    "/packed.m3u8": ("application/vnd.apple.mpegurl", packed),
    "/packed-sound.m3u8": ("application/vnd.apple.mpegurl", hls.replace(b"part", b"packed").replace(b".ts", b".aac")),
    "/packed0.aac": ("audio/aac", Path(__file__).with_name("packed0.aac").read_bytes()),
    "/packed1.aac": ("audio/aac", Path(__file__).with_name("packed1.aac").read_bytes()),
    "/fragments.mpd": ("application/dash+xml", dash),
    "/init.m4s": ("video/mp4", fragmented[:first_fragment]),
    "/part.m4s": ("video/mp4", fragmented[first_fragment:]),
    "/split.mpd": ("application/dash+xml", manifest),
    "/picture.mp4": ("video/mp4", Path(__file__).with_name("picture.mp4").read_bytes()),
    "/sound.m4a": ("audio/mp4", Path(__file__).with_name("sound.m4a").read_bytes()),
    "/sample.mp4": ("video/mp4", Path(__file__).with_name("sample.mp4").read_bytes()),
    "/tone.wav": ("audio/wav", buffer.getvalue()),
    "/slow.wav": ("audio/wav", buffer.getvalue()),
    "/flaky.wav": ("audio/wav", buffer.getvalue()),
    "/watch": ("text/html", page),
    "/empty": ("text/html", b"<html><title>No media</title></html>"),
}


class Handler(BaseHTTPRequestHandler):
    flaky = 0

    def do_GET(self):
        # Looked at once, then the connection drops halfway and is gone for the next attempt.
        if self.path == "/flaky.wav":
            Handler.flaky += 1
        if self.path == "/flaky.wav" and Handler.flaky == 3:
            self.connection.shutdown(socket.SHUT_RDWR)
            return
        if self.path not in responses:
            self.send_error(404)
            return
        mime, body = responses[self.path]
        self.send_response(200)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.path == "/flaky.wav" and Handler.flaky == 2:
            body = body[:len(body) // 2]
        if self.path != "/slow.wav":
            self.wfile.write(body)
            return
        try:
            for offset in range(0, len(body), 512):
                self.wfile.write(body[offset:offset + 512])
                time.sleep(0.75)
        except (BrokenPipeError, ConnectionResetError):
            pass  # The client can stop reading after probing or cancelling a download.


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", 18741), Handler).serve_forever()
