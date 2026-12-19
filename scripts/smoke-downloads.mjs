// Optional real-engine integration test. Only synthetic media is used;
// app settings and history are never opened. Requires a previously built test project.
import assert from "node:assert/strict";
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { spawn, spawnSync } from "node:child_process";

// Programs carry ".exe" on Windows only; the same run checks the Mac's engine.
const exe = process.platform === "win32" ? ".exe" : "";
const tools = path.resolve(process.argv[2] || "artifacts/ClipDock-win-x64/tools");
const artifacts = path.resolve("artifacts"); fs.mkdirSync(artifacts, { recursive: true });
const root = fs.mkdtempSync(path.join(artifacts, "parallel-smoke-"));
const fixture = path.join(root, "fixture"); fs.mkdirSync(fixture);
function ffmpeg(args) {
  const result = spawnSync(path.join(tools, "ffmpeg" + exe), ["-hide_banner", "-loglevel", "error", "-y", ...args], { cwd: fixture, windowsHide: true, timeout: 30000 });
  assert.equal(result.status, 0, String(result.error || result.stderr));
}
ffmpeg(["-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "2", "-c:v", "libx264", "-threads", "2", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", path.join(fixture, "sample.mp4")]);
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-c:v", "libvpx-vp9", "-threads", "2", "-c:a", "libopus", path.join(fixture, "sample.webm")]);
// VP9 in an MP4, as Facebook sends its reels besides AV1.
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-c:v", "libvpx-vp9", "-threads", "2", "-c:a", "copy", path.join(fixture, "vp9.mp4")]);
// Long enough to be stopped while it becomes H.264.
ffmpeg(["-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30", "-f", "lavfi", "-i", "sine=frequency=550:sample_rate=48000", "-t", "40", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-b:v", "1M", "-threads", "4", "-c:a", "aac", path.join(fixture, "vp9-long.mp4")]);
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-c", "copy", "-hls_time", "1", "-hls_list_size", "0", path.join(fixture, "sample.m3u8")]);
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-map", "0:v:0", "-map", "0:a:0", "-c", "copy", "-f", "dash", "-seg_duration", "1", "-adaptation_sets", "id=0,streams=v id=1,streams=a", path.join(fixture, "sample.mpd")]);

// An upright video in three sizes, and one that only comes larger than the chosen quality.
const variants = [[270, 480], [480, 854], [720, 1280]].map(([width, height], index) => {
  ffmpeg(["-f", "lavfi", "-i", `testsrc2=size=${width}x${height}:rate=15`, "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "1", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-hls_time", "1", "-hls_list_size", "0", path.join(fixture, `upright${height}.m3u8`)]);
  return `#EXT-X-STREAM-INF:BANDWIDTH=${(index + 1) * 400000},RESOLUTION=${width}x${height},CODECS="avc1.4d401f,mp4a.40.2"\nupright${height}.m3u8\n`;
});
fs.writeFileSync(path.join(fixture, "upright.m3u8"), "#EXTM3U\n" + variants.join(""));
fs.writeFileSync(path.join(fixture, "large.m3u8"), "#EXTM3U\n" + variants[2]);
// Files that are no MP4, each with something that has no place in one: an odd size, colours players do not show, subtitles, a cover.
ffmpeg(["-f", "lavfi", "-i", "testsrc=size=321x181:rate=15", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "2", "-c:v", "libvpx-vp9", "-profile:v", "1", "-pix_fmt", "yuv444p", "-c:a", "libopus", path.join(fixture, "odd.webm")]);
fs.writeFileSync(path.join(fixture, "words.srt"), "1\n00:00:00,500 --> 00:00:01,500\nhello\n");
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-i", path.join(fixture, "words.srt"), "-map", "0", "-map", "1", "-c", "copy", "-c:s", "srt", path.join(fixture, "words.mkv")]);
ffmpeg(["-f", "lavfi", "-i", "testsrc=size=301x301", "-frames:v", "1", path.join(fixture, "cover.jpg")]);
ffmpeg(["-i", path.join(fixture, "sample.mp4"), "-i", path.join(fixture, "cover.jpg"), "-map", "0:a", "-map", "1", "-c", "copy", "-disposition:v", "attached_pic", path.join(fixture, "cover.m4a")]);
// Long enough to be stopped while it is converted.
ffmpeg(["-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", "1800", "-c:a", "aac", "-b:a", "64k", path.join(fixture, "long.m4a")]);
// Forty pieces of half a second, each with its number of frames known, to see that none is missing after a retry.
ffmpeg(["-f", "lavfi", "-i", "testsrc2=size=320x180:rate=20", "-t", "20", "-c:v", "libx264", "-preset", "ultrafast", "-g", "10", "-keyint_min", "10", "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-hls_time", "0.5", "-hls_list_size", "0", path.join(fixture, "pieces.m3u8")]);
// Sound for the same twenty seconds, as a stream of its own.
ffmpeg(["-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000", "-t", "20", "-c:a", "aac", "-b:a", "64k", "-hls_time", "0.5", "-hls_list_size", "0", "-hls_segment_filename", "sound%d.ts", "sound-all.m3u8"]);
ffmpeg(["-f", "lavfi", "-i", "testsrc=size=320x180:rate=15", "-f", "lavfi", "-i", "sine=frequency=700:sample_rate=48000", "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", path.join(fixture, "other.mp4")]);
for (const name of ["clip1.mp4", "clip2.mp4", "clip3.mp4"]) fs.copyFileSync(path.join(fixture, "sample.mp4"), path.join(fixture, name));
const page = (title, files) => `<!doctype html><title>${title}</title>${files.map(file => `<video src="${file}"></video>`).join("")}`;
fs.writeFileSync(path.join(fixture, "several.html"), page("Three clips", ["clip1.mp4", "clip2.mp4", "clip3.mp4"]));
// Sites tell the videos of a post apart at the end of the title and id, beyond what a file name keeps of them.
fs.writeFileSync(path.join(fixture, "a-post-whose-address-is-longer-than-a-file-name-may-keep-of-it.html"), page("長い投稿のタイトル".repeat(8), ["clip1.mp4", "clip2.mp4", "clip3.mp4"]));
fs.writeFileSync(path.join(fixture, "partly.html"), page("Two of three", ["clip1.mp4", "gone.mp4", "clip3.mp4"]));

// A live stream of six seconds, whose pieces appear as time goes by and which then ends.
const liveSince = {};
// The one that is stopped halfway goes on for twenty seconds.
const allPieces = fs.readFileSync(path.join(fixture, "pieces.m3u8"), "utf8").match(/#EXTINF:[^\n]*\n[^\n]*\.ts\n/g);
const allSound = fs.readFileSync(path.join(fixture, "sound-all.m3u8"), "utf8").match(/#EXTINF:[^\n]*\n[^\n]*\.ts\n/g);
fs.writeFileSync(path.join(fixture, "live.m3u8"), "");
fs.writeFileSync(path.join(fixture, "sound.m3u8"), "");
// Picture and sound as two live streams, as some sites send them.
fs.writeFileSync(path.join(fixture, "split.m3u8"), '#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="sound",NAME="Sound",DEFAULT=YES,AUTOSELECT=YES,URI="sound.m3u8"\n' +
  '#EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=320x180,CODECS="avc1.64000d",AUDIO="sound"\nlive.m3u8\n');
function livePlaylist(job, pieces = allPieces) {
  liveSince[job] ||= Date.now();
  const livePieces = pieces.slice(0, job === "stopped" || job === "split" ? 40 : 12);
  const there = Math.min(livePieces.length, 4 + Math.floor((Date.now() - liveSince[job]) / 500));
  return "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:0\n" + livePieces.slice(0, there).join("") + (there === livePieces.length ? "#EXT-X-ENDLIST\n" : "");
}

let flaky = 0, expired = 0, refused = 0; const halfway = [];
const released = new Set();
const active = new Map(); let maxConcurrentJobs = 0;
const server = http.createServer((req, res) => {
  const parts = new URL(req.url, "http://localhost").pathname.split("/").filter(Boolean);
  const [job, name] = parts;
  if (parts[0] === "release") { released.add(parts[1]); res.end(); return; }
  if (parts.length !== 2 || !/^[a-zA-Z0-9_.-]+$/.test(name) || !fs.existsSync(path.join(fixture, name))) {
    res.writeHead(404); res.end("Not found"); return;
  }
  // "/release/slow-changed" puts another video behind the same address.
  const data = fs.readFileSync(path.join(fixture, job === "slow-changed" && released.has(job) ? "other.mp4" : name));
  if (name === "live.m3u8" || name === "sound.m3u8") { res.writeHead(200, { "Content-Type": "application/vnd.apple.mpegurl" }); res.end(livePlaylist(job, name === "sound.m3u8" ? allSound : allPieces)); return; }
  if (name === "long.m4a" && req.method === "GET") { res.writeHead(200, { "Content-Type": "audio/mp4", "Content-Length": data.length }); res.end(data); return; }
  // All pieces come at once except one, which is refused until the save has failed ("/release" ends that).
  if (job.startsWith("pieces") && name.endsWith(".ts")) {
    const refused = Number(name.match(/(\d+)\.ts$/)[1]) === Number(job.split("-")[1]) && !released.has(job);
    res.writeHead(refused ? 404 : 200, { "Content-Type": "video/mp2t", "Content-Length": refused ? 0 : data.length });
    res.end(refused ? undefined : data); return;
  }
  // The page is read, then the video refused once ("expired") or every time ("refused"), or the connection drops halfway and
  // the rest is refused under the old address ("halfway").
  if (job === "halfway") res.setHeader("Last-Modified", "Thu, 17 Dec 2026 00:00:00 GMT"); // Tells that it is the same file.
  if (job === "halfway" && req.method === "GET") {
    halfway.push(req.headers.range || "all");
    if (halfway.length === 3) { res.writeHead(403); res.end(); return; }
    if (halfway.length === 2) { res.writeHead(200, { "Content-Type": "video/mp4", "Content-Length": data.length, "Accept-Ranges": "bytes" }); res.write(data.subarray(0, data.length >> 1), () => setTimeout(() => req.socket.destroy(), 50)); return; }
  }
  if (job === "expired" && req.method === "GET" && ++expired === 2 || job === "refused" && req.method === "GET" && ++refused % 2 === 0) { res.writeHead(403); res.end(); return; }
  // The connection drops halfway and stays away for the next three attempts.
  if (job === "flaky" && req.method === "GET" && ++flaky > 1 && flaky < 6) {
    if (flaky > 2) { req.socket.destroy(); return; }
    res.writeHead(200, { "Content-Type": "video/mp4", "Content-Length": data.length, "Accept-Ranges": "bytes" });
    res.write(data.subarray(0, data.length >> 1), () => setTimeout(() => req.socket.destroy(), 50)); return;
  }
  const mime = name.endsWith(".mpd") ? "application/dash+xml" : name.endsWith(".m3u8") ? "application/vnd.apple.mpegurl" : name.endsWith(".ts") ? "video/mp2t" : name.endsWith(".webm") ? "video/webm" : name.endsWith(".jpg") ? "image/jpeg" : name.endsWith(".html") ? "text/html; charset=utf-8" : "video/mp4";
  const range = req.headers.range?.match(/^bytes=(\d+)-(\d*)$/);
  let offset = range ? Number(range[1]) : 0;
  const end = range?.[2] ? Math.min(Number(range[2]), data.length - 1) : data.length - 1;
  if (offset > end) { res.writeHead(416); res.end(); return; }
  res.writeHead(range ? 206 : 200, { "Content-Type": mime, "Content-Length": end - offset + 1, "Accept-Ranges": "bytes",
    ...(range ? { "Content-Range": `bytes ${offset}-${end}/${data.length}` } : {}) });
  if (req.method === "HEAD") { res.end(); return; }
  // At once: what matters there is the conversion that follows.
  if (job === "halted") { res.end(data.subarray(offset, end + 1)); return; }
  active.set(job, (active.get(job) || 0) + 1);
  maxConcurrentJobs = Math.max(maxConcurrentJobs, active.size);
  const timer = setInterval(() => {
    const next = Math.min(offset + (job.startsWith("slow-") ? 512 : 2048), end + 1);
    res.write(data.subarray(offset, next)); offset = next;
    if (offset > end) { clearInterval(timer); res.end(); }
  }, job.startsWith("slow-") ? 80 : 40);
  res.on("close", () => {
    clearInterval(timer);
    const count = active.get(job) - 1;
    if (count) active.set(job, count); else active.delete(job);
  });
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
try {
  const address = `http://127.0.0.1:${server.address().port}`;
  const executable = path.resolve("tests/ClipDock.Checks/bin/Release/net10.0/ClipDock.Checks" + exe);
  const child = spawn(executable, ["--download-smoke", tools, address, path.join(root, "保存先 with spaces")], { windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
  child.stdout.pipe(process.stdout); child.stderr.pipe(process.stderr);
  const status = await new Promise((resolve, reject) => { child.once("error", reject); child.once("exit", resolve); });
  assert.equal(status, 0, "Real-engine checks failed");
  assert.ok(halfway.length === 5 && /^bytes=[1-9]/.test(halfway[4]), "A video refused halfway goes on where it was: " + halfway);
  assert.equal(maxConcurrentJobs, 2, "The HTTP server must observe two jobs transferring at once and never three");
  console.log(`PASS observed ${maxConcurrentJobs} simultaneous transfers; outputs: ${root}`);
} finally { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); }
