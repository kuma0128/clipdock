package app.clipdock.android

import android.app.Application
import android.net.Uri
import android.os.Handler
import android.os.Looper
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.chaquo.python.PyObject
import com.chaquo.python.Python
import com.chaquo.python.android.AndroidPlatform
import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.util.concurrent.CancellationException
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

class ClipDock : Application() {
    internal val downloads by lazy { Downloads(this) }
}

/** Chaquopy exposes this bound Java method to the shared Python engine. */
class TransferProgress(private val cancelled: AtomicBoolean, private val report: (Int) -> Unit) {
    private var previous = Int.MIN_VALUE
    fun update(percent: Int): Boolean {
        if (percent != previous) {
            previous = percent
            report(percent)
        }
        return !cancelled.get()
    }
}

/** The link in what was copied: apps often share it inside a sentence, together with the title. */
internal fun linkIn(text: String): String? {
    val whole = text.trim()
    if (Regex("https?://\\S+", RegexOption.IGNORE_CASE).matches(whole)) return whole
    var link = Regex("(?<!blob:)https?://[^\\s<>\"“”「」『』（）【】、。，！？]+", RegexOption.IGNORE_CASE).find(whole)?.value ?: return null
    while (link.last() in ".,;:!?*'" || link.last() == ')' && link.count { it == ')' } > link.count { it == '(' }) link = link.dropLast(1)
    return link
}

/** The site's answer, said in the display language. */
internal class Refusal(val text: Int) : Exception()

internal class Downloads(private val app: Application) {
    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val library = MediaFiles(app)
    private val work = File(app.cacheDir, "transfer")
    private var cancellation: AtomicBoolean? = null
    private var started = false
    private var hold: Hold? = null
    /** Whether someone has the app in front of them. */
    var visible = false
    val held get() = hold != null
    var files by mutableStateOf(emptyList<SavedFile>())
        private set
    var status by mutableStateOf<Int?>(null)
        private set
    var percent by mutableStateOf<Int?>(null)
        private set
    var error by mutableStateOf<Int?>(null)
        private set

    init {
        worker.execute {
            work.deleteRecursively()
            runCatching { library.discardInterruptedCopies() }
        }
    }

    fun refresh() {
        worker.execute {
            try {
                val saved = library.saved()
                main.post { files = saved }
            } catch (_: Exception) {
                main.post { error = R.string.error_library }
            }
        }
    }

    fun paste(text: String) {
        if (cancellation != null) return
        val link = linkIn(text)
        val uri = link?.let(Uri::parse)
        if (link == null || uri?.host.isNullOrBlank() || uri?.encodedUserInfo != null) {
            error = R.string.error_invalid
            return
        }
        val stop = AtomicBoolean(false)
        cancellation = stop
        started = true
        error = null
        tell(R.string.checking_link, null)
        TransferService.request(app)
        worker.execute {
            var name = ""
            val failure = try {
                name = save(link, stop)
                null
            } catch (_: CancellationException) {
                null
            } catch (refusal: Refusal) {
                refusal.text
            } catch (_: UnsupportedMedia) {
                R.string.error_format
            } catch (_: IOException) {
                R.string.error_storage
            } catch (_: Exception) {
                R.string.error_download
            } finally {
                work.deleteRecursively()
            }
            main.post {
                cancellation = null
                status = null
                percent = null
                error = if (stop.get()) null else failure
                refresh()
                val ended = hold
                hold = null
                val result = when {
                    visible || stop.get() -> null
                    failure != null -> "ClipDock" to app.getString(failure)
                    else -> name to app.getString(R.string.saved_files)
                }
                if (ended != null) ended.end(result)
                else {
                    // It has not started yet, or Android ended it when the network was gone.
                    TransferService.withdraw(app)
                    if (result != null) tellOutside(app, result)
                }
            }
        }
    }

    private fun tell(text: Int, value: Int?) {
        status = text
        percent = value
        hold?.show(text, value)
    }

    /** False when there is nothing left to stay for. */
    fun hold(new: Hold): Boolean {
        if (cancellation == null) {
            // Started again for a transfer that ended with the app's process.
            if (!started) tellOutside(app, "ClipDock" to app.getString(R.string.error_download))
            return false
        }
        hold = new
        new.show(status ?: R.string.downloading, percent)
        return true
    }

    fun release(stoppedByUser: Boolean) {
        hold = null
        if (stoppedByUser) cancel()
    }

    fun cancel() {
        val stop = cancellation ?: return
        stop.set(true)
        tell(R.string.cancelling, percent)
    }

    /** Returns the name of the saved file. */
    private fun save(link: String, stop: AtomicBoolean): String {
        fun checkCancelled() { if (stop.get()) throw CancellationException() }
        if (!work.mkdirs() && !work.isDirectory) throw IOException("Cannot create work directory")
        if (!Python.isStarted()) Python.start(AndroidPlatform(app))
        val listener = TransferProgress(stop) { value ->
            main.post {
                if (cancellation === stop && !stop.get())
                    tell(if (value >= 0) R.string.downloading else status ?: R.string.checking_link, value.takeIf { it >= 0 })
            }
        }
        val callback = PyObject.fromJava(listener)["update"] ?: error("Missing progress callback")
        val result = Python.getInstance().getModule("android_media").callAttr("run", link, work.path, callback)
        checkCancelled()
        val media = JSONObject(result.toString())
        when (media.optString("error")) {
            "" -> Unit
            "format", "single" -> throw UnsupportedMedia()
            "live" -> throw Refusal(R.string.error_live)
            "offline" -> throw Refusal(R.string.error_offline)
            "login" -> throw Refusal(R.string.error_login)
            "missing" -> throw Refusal(R.string.error_missing)
            "region" -> throw Refusal(R.string.error_region)
            "protected" -> throw Refusal(R.string.error_protected)
            "page" -> throw Refusal(R.string.error_page)
            "refused" -> throw Refusal(R.string.error_refused)
            else -> throw IllegalArgumentException("Cannot fetch media")
        }
        val names = media.getJSONArray("files")
        val parts = (0 until names.length()).map { File(work, names.getString(it)) }
        main.post { if (!stop.get()) tell(R.string.saving_file, null) }
        val file = finishMedia(parts, media.optBoolean("remux"), parts.indices.map { media.getJSONArray("lengths").getDouble(it) }, work, ::checkCancelled)
        checkCancelled()
        return library.publish(file, media.getString("title"), ::checkCancelled)
    }
}
