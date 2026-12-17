package app.clipdock.android

import android.content.ContentResolver
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.media.MediaCodec
import android.media.MediaExtractor
import android.media.MediaFormat
import android.media.MediaMuxer
import android.net.Uri
import android.os.Bundle
import android.os.Environment
import android.provider.MediaStore
import android.provider.MediaStore.MediaColumns as Col
import android.webkit.MimeTypeMap
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer

internal data class SavedFile(val uri: Uri, val name: String, val mime: String)
internal class UnsupportedMedia : Exception()

internal class MediaFiles(context: Context) {
    private val resolver = context.contentResolver
    private val owner = context.packageName
    private val collection = MediaStore.Downloads.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
    private val folder = Environment.DIRECTORY_DOWNLOADS + "/ClipDock/"

    private fun entries(pending: Boolean): List<SavedFile> {
        val args = Bundle().apply {
            putString(ContentResolver.QUERY_ARG_SQL_SELECTION,
                "${Col.RELATIVE_PATH} = ? AND ${Col.OWNER_PACKAGE_NAME} = ? AND ${Col.IS_PENDING} = ?")
            putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, arrayOf(folder, owner, if (pending) "1" else "0"))
            putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, "${Col.DATE_ADDED} DESC, ${Col._ID} DESC")
            putInt(MediaStore.QUERY_ARG_MATCH_PENDING, MediaStore.MATCH_INCLUDE)
        }
        val columns = arrayOf(Col._ID, Col.DISPLAY_NAME, Col.MIME_TYPE)
        return resolver.query(collection, columns, args, null)?.use { cursor ->
            buildList {
                while (cursor.moveToNext()) {
                    add(SavedFile(ContentUris.withAppendedId(collection, cursor.getLong(0)),
                        cursor.getString(1), cursor.getString(2)))
                }
            }
        } ?: throw IOException("Downloads unavailable")
    }

    fun saved() = entries(false)
    fun discardInterruptedCopies() {
        for (entry in entries(true)) resolver.delete(entry.uri, null, null)
    }

    /** Returns the name it is saved under. */
    fun publish(file: File, title: String, checkCancelled: () -> Unit): String {
        val extension = file.extension.lowercase()
        // Keep long multibyte titles and the extension within filesystem filename limits.
        val cleaned = title.replace(Regex("[\\p{Cntrl}/\\\\:]"), " ").trim(' ', '.').ifBlank { "ClipDock" }
        val name = cleaned.take(60).trimEnd { it.isHighSurrogate() }
        val values = ContentValues().apply {
            put(Col.DISPLAY_NAME, "$name.$extension")
            put(Col.MIME_TYPE, MimeTypeMap.getSingleton().getMimeTypeFromExtension(extension) ?: "application/octet-stream")
            put(Col.RELATIVE_PATH, folder)
            put(Col.IS_PENDING, 1)
        }
        val uri = resolver.insert(collection, values) ?: throw IOException("Cannot create download")
        var published = false
        try {
            val output = resolver.openOutputStream(uri, "w") ?: throw IOException("Cannot open download")
            output.use { dest ->
                file.inputStream().use { source ->
                    val buffer = ByteArray(128 * 1024)
                    while (true) {
                        checkCancelled()
                        val count = source.read(buffer)
                        if (count == -1) break
                        dest.write(buffer, 0, count)
                    }
                }
            }
            checkCancelled()
            values.clear()
            values.put(Col.IS_PENDING, 0)
            if (resolver.update(uri, values, null, null) != 1) throw IOException("Download disappeared")
            published = true
            return "$name.$extension"
        } finally {
            if (!published) resolver.delete(uri, null, null)
        }
    }
}

private fun MediaFormat.mime() = getString(MediaFormat.KEY_MIME).orEmpty()

/** A track on its way into the MP4: its number there, and the time of its last sample. */
private class Track(val number: Int, val frameUs: Long) { var lastUs = -1L }

/**
 * Validate a file that is complete as it came, or make one MP4 of a stream's pieces or of a picture and its separate sound.
 * [lengths]: the seconds each file's pieces add up to, or 0.
 */
internal fun finishMedia(parts: List<File>, remux: Boolean, lengths: List<Double>, work: File, checkCancelled: () -> Unit): File {
    if (parts.size !in 1..2 || parts.any { !it.isFile || it.length() == 0L }) throw UnsupportedMedia()
    val readers = mutableListOf<MediaExtractor>()
    try {
        for (part in parts) {
            val reader = MediaExtractor()
            readers.add(reader)
            reader.setDataSource(part.path)
        }
        if (parts.size == 1 && !remux) {
            val reader = readers.single()
            if ((0 until reader.trackCount).none {
                    val mime = reader.getTrackFormat(it).mime()
                    mime.startsWith("audio/") || mime.startsWith("video/")
                }) throw UnsupportedMedia()
            return parts.single()
        }

        val sound = parts.size == 1 && (0 until readers[0].trackCount).none { readers[0].getTrackFormat(it).mime().startsWith("video/") }
        val output = File(work, if (sound) "merged.m4a" else "merged.mp4")
        val muxer = MediaMuxer(output.path, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
        try {
            val tracks = readers.mapIndexed { index, reader ->
                // Of two files one is the picture and one the sound; a single one can hold both.
                val types = if (parts.size == 1) listOf("video/", "audio/") else listOf(if (index == 0) "video/" else "audio/")
                val found = types.mapNotNull { type ->
                    (0 until reader.trackCount).firstOrNull { reader.getTrackFormat(it).mime().startsWith(type) }
                }
                if (found.isEmpty()) throw UnsupportedMedia()
                found.associateWith { track ->
                    val format = reader.getTrackFormat(track)
                    reader.selectTrack(track)
                    if (format.containsKey(MediaFormat.KEY_ROTATION)) muxer.setOrientationHint(format.getInteger(MediaFormat.KEY_ROTATION))
                    // See writeFrames.
                    format.removeKey(MediaFormat.KEY_IS_ADTS)
                    val rate = if (format.containsKey(MediaFormat.KEY_SAMPLE_RATE)) format.getInteger(MediaFormat.KEY_SAMPLE_RATE) else 0
                    Track(muxer.addTrack(format), if (rate > 0) 1_024_000_000L / rate else 0)
                }
            }
            if (readers.any { it.sampleTrackIndex < 0 }) throw UnsupportedMedia()
            // An AAC priming packet may precede time zero, and a stream can begin at any time. Move all tracks by
            // the same amount so the muxer gets nonnegative timestamps and keeps sync.
            val originUs = readers.minOf { it.sampleTime }
            muxer.start()
            var buffer = ByteBuffer.allocateDirect(256 * 1024)
            val info = MediaCodec.BufferInfo()
            while (true) {
                checkCancelled()
                val index = readers.indices.filter { readers[it].sampleTrackIndex >= 0 }.minByOrNull { readers[it].sampleTime } ?: break
                val reader = readers[index]
                val size = reader.sampleSize
                if (size !in 0..(64L * 1024 * 1024) || reader.sampleFlags and MediaExtractor.SAMPLE_FLAG_ENCRYPTED != 0)
                    throw UnsupportedMedia()
                if (size > buffer.capacity()) buffer = ByteBuffer.allocateDirect(size.toInt())
                buffer.clear()
                val count = reader.readSampleData(buffer, 0)
                if (count != size.toInt()) throw UnsupportedMedia()
                val track = tracks[index].getValue(reader.sampleTrackIndex)
                val timeUs = maxOf(0L, reader.sampleTime - originUs)
                if (track.frameUs == 0L || !writeFrames(muxer, track, buffer, count, timeUs, info)) {
                    val flags = if (reader.sampleFlags and MediaExtractor.SAMPLE_FLAG_SYNC != 0) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                    info.set(0, count, timeUs, flags)
                    muxer.writeSampleData(track.number, buffer, info)
                    track.lastUs = timeUs
                }
                reader.advance()
            }
            // Pieces whose clocks do not fit together, or sound that cannot be read to its end, make a file that is too short.
            // Each file is held against its own pieces: sound may well end before the picture.
            val short = tracks.indices.any { file -> tracks[file].values.maxOf { it.lastUs } / 1e6 < lengths[file] * 0.9 - 2 }
            if (short || tracks.any { it.values.any { track -> track.lastUs < 0 } }) throw UnsupportedMedia()
            muxer.stop()
        } finally {
            muxer.release()
        }
        return output
    } catch (_: IllegalStateException) {
        throw UnsupportedMedia()
    } catch (_: IllegalArgumentException) {
        throw UnsupportedMedia()
    } finally {
        readers.forEach { it.release() }
    }
}

/**
 * The sound of a transport stream: a sample holds one or more AAC frames, each behind a header (ADTS) that has no place
 * in an MP4. False when the sample has no such header and can be written as it is.
 */
private fun writeFrames(muxer: MediaMuxer, track: Track, buffer: ByteBuffer, size: Int, startUs: Long, info: MediaCodec.BufferInfo): Boolean {
    fun byte(at: Int) = buffer.get(at).toInt() and 0xFF
    fun header(at: Int) = at + 7 <= size && byte(at) == 0xFF && byte(at + 1) and 0xF6 == 0xF0
    if (!header(0)) return false
    var at = 0
    var timeUs = startUs
    while (at < size) {
        if (!header(at)) throw UnsupportedMedia()
        val skip = if (byte(at + 1) and 1 == 1) 7 else 9
        val length = (byte(at + 3) and 3 shl 11) or (byte(at + 4) shl 3) or (byte(at + 5) shr 5)
        if (length <= skip || at + length > size) throw UnsupportedMedia()
        timeUs = maxOf(timeUs, track.lastUs + 1)
        info.set(at + skip, length - skip, timeUs, MediaCodec.BUFFER_FLAG_KEY_FRAME)
        muxer.writeSampleData(track.number, buffer, info)
        track.lastUs = timeUs
        at += length
        timeUs += track.frameUs
    }
    return true
}
