package app.clipdock.android

import android.app.Notification
import android.app.NotificationManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaExtractor
import android.media.MediaFormat
import android.os.SystemClock
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.uiautomator.By
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.security.MessageDigest

@RunWith(AndroidJUnit4::class)
class PasteDownloadTest {
    /** Decodes a whole track, in software: the emulator's own video decoder needs a graphics card. */
    private fun decodedFrames(reader: MediaExtractor, format: MediaFormat): Int {
        val mime = format.getString(MediaFormat.KEY_MIME)!!
        val name = MediaCodecList(MediaCodecList.ALL_CODECS).codecInfos
            .first { !it.isEncoder && it.isSoftwareOnly && mime in it.supportedTypes }.name
        val codec = MediaCodec.createByCodecName(name)
        try {
            codec.configure(format, null, null, 0)
            codec.start()
            reader.seekTo(0, MediaExtractor.SEEK_TO_CLOSEST_SYNC)
            val info = MediaCodec.BufferInfo()
            val deadline = SystemClock.elapsedRealtime() + 20000
            var frames = 0
            var sent = false
            while (SystemClock.elapsedRealtime() < deadline) {
                val input = if (sent) -1 else codec.dequeueInputBuffer(10000)
                if (input >= 0) {
                    val size = reader.readSampleData(codec.getInputBuffer(input)!!, 0)
                    sent = size < 0
                    codec.queueInputBuffer(input, 0, maxOf(size, 0), maxOf(reader.sampleTime, 0), if (sent) MediaCodec.BUFFER_FLAG_END_OF_STREAM else 0)
                    reader.advance()
                }
                val output = codec.dequeueOutputBuffer(info, 10000)
                if (output < 0) continue
                if (info.size > 0) frames++
                codec.releaseOutputBuffer(output, false)
                if (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) return frames
            }
            throw AssertionError("A track could not be decoded to its end: $format")
        } catch (error: MediaCodec.CodecException) {
            throw AssertionError("$name: ${error.diagnosticInfo}, $format", error)
        } finally { codec.release() }
    }

    @Test fun findsTheLink() {
        for ((text, link) in listOf(
            "  https://example.com/v?a=1#t " to "https://example.com/v?a=1#t", "海辺の朝 https://youtu.be/abc?si=x" to "https://youtu.be/abc?si=x",
            "見てね！https://vt.tiktok.com/ZS1/" to "https://vt.tiktok.com/ZS1/", "(https://youtu.be/ID)." to "https://youtu.be/ID",
            "映画 https://en.wikipedia.org/wiki/Alien_(film)" to "https://en.wikipedia.org/wiki/Alien_(film)",
            "blob:https://www.youtube.com/6b0c" to null, "ClipDock" to null, "" to null))
            assertEquals(text, link, linkIn(text))
    }

    @Test fun pasteAndSave() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val device = UiDevice.getInstance(instrumentation)
        val library = MediaFiles(context)
        val origin = "http://127.0.0.1:18741"
        val activity = instrumentation.startActivitySync(
            Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        )
        val pasteButton = By.text(context.getString(R.string.paste))
        fun paste(text: String) {
            assertNotNull("Paste control missing", device.wait(Until.findObject(pasteButton), 10000))
            instrumentation.runOnMainSync {
                activity.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("URL", text))
            }
            device.findObject(pasteButton).click()
        }
        fun save(path: String, name: String, words: String = ""): SavedFile {
            val before = library.saved().map { it.uri }.toSet()
            paste("$words$origin/$path")
            val deadline = SystemClock.elapsedRealtime() + 65000
            while (SystemClock.elapsedRealtime() < deadline) {
                val file = library.saved().firstOrNull { it.uri !in before }
                if (file != null) {
                    assertTrue(file.name, file.name.startsWith(name))
                    assertTrue(device.wait(Until.hasObject(By.text(file.name)), 5000))
                    return file
                }
                val failure = device.findObject(By.text(context.getString(R.string.error_download)))
                if (failure != null) fail("Download of $path failed: ${failure.text}")
                SystemClock.sleep(250)
            }
            throw AssertionError("Timed out downloading $path")
        }
        paste("ClipDock")
        assertTrue(device.wait(Until.hasObject(By.text(context.getString(R.string.error_invalid))), 5000))
        val video = save("watch", "ClipDock Sample")
        val audio = save("tone.wav", "tone")
        // With the words an app shares together with a link, and a connection that drops on the way.
        val flaky = save("flaky.wav", "flaky", "ClipDock の音声 ")
        for ((file, hashArg) in listOf(video to "videoHash", audio to "audioHash", flaky to "audioHash")) {
            val bytes = context.contentResolver.openInputStream(file.uri)!!.use { it.readBytes() }
            val digest = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
            assertEquals(InstrumentationRegistry.getArguments().getString(hashArg), digest)
        }
        // Separate picture and sound, a stream in pieces, the same one encrypted, and pieces of an MP4 without sound.
        for ((path, sound, seconds) in listOf(Triple("split.mpd", true, 0.5..0.8), Triple("segments.m3u8", true, 1.1..1.5),
            Triple("locked.m3u8", true, 1.1..1.5), Triple("packed.m3u8", true, 1.1..1.5), Triple("fragments.mpd", false, 0.4..0.8))) {
            val file = save(path, path.substringBefore('.'))
            assertEquals("video/mp4", file.mime)
            val reader = MediaExtractor()
            try {
                reader.setDataSource(context, file.uri, null)
                val formats = (0 until reader.trackCount).map { reader.getTrackFormat(it) }
                val types = formats.map { it.getString(MediaFormat.KEY_MIME)!! }
                assertTrue("$path: $types", types.any { it.startsWith("video/") } && types.any { it.startsWith("audio/") } == sound)
                for (track in formats) assertTrue("$path: $track", track.getLong(MediaFormat.KEY_DURATION) / 1e6 in seconds)
                // What a player does with it.
                formats.forEachIndexed { index, format ->
                    reader.selectTrack(index)
                    val frames = try { decodedFrames(reader, format) } catch (error: AssertionError) { throw AssertionError("$path: ${error.message}", error) }
                    assertTrue("$path: $frames frames of $format", frames > 5)
                    reader.unselectTrack(index)
                }
            } finally { reader.release() }
        }
        val ids = library.saved().map { it.uri }
        paste("$origin/live.m3u8")
        assertTrue(device.wait(Until.hasObject(By.text(context.getString(R.string.error_format))), 30000))
        paste("$origin/empty")
        assertTrue(device.wait(Until.hasObject(By.text(context.getString(R.string.error_download))), 30000))
        assertEquals(ids, library.saved().map { it.uri })

        // With another app in front and the screen off it goes on, and says how far it is and what came of it.
        val notifications = context.getSystemService(NotificationManager::class.java)
        fun titles() = notifications.activeNotifications.map { it.notification.extras.getCharSequence(Notification.EXTRA_TITLE).toString() }
        fun until(what: String, seconds: Int, condition: () -> Boolean) {
            val deadline = SystemClock.elapsedRealtime() + seconds * 1000
            while (!condition()) {
                assertTrue("$what; notifications: ${titles()}", SystemClock.elapsedRealtime() < deadline)
                SystemClock.sleep(200)
            }
        }
        paste("$origin/slow.wav")
        until("Android keeps the transfer running", 20) { (context.applicationContext as ClipDock).downloads.held }
        device.pressHome()
        until("The progress is shown outside the app", 20) { context.getString(R.string.downloading) in titles() }
        device.sleep()
        until("The file is saved with the screen off", 60) { library.saved().any { it.name.startsWith("slow") } }
        until("The result is told", 10) { titles().any { it.startsWith("slow") } }
        device.wakeUp()
    }
}
