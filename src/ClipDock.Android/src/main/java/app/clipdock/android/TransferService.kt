package app.clipdock.android

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.SystemClock

/**
 * Keeps ClipDock running while something is saved, with another app in front or the screen off. Without it Android stops
 * the app soon after it is left. The transfer itself belongs to [Downloads]; it also goes on when this never starts.
 */
class TransferService : JobService() {
    private val downloads get() = (application as ClipDock).downloads

    override fun onStartJob(params: JobParameters) = downloads.hold(Hold(this, params))

    // True: come back once there is a network again. The transfer waits for it as well.
    override fun onStopJob(params: JobParameters): Boolean {
        val stoppedByUser = params.stopReason == JobParameters.STOP_REASON_USER
        downloads.release(stoppedByUser)
        return !stoppedByUser
    }

    companion object {
        private const val JOB = 1

        fun request(context: Context) {
            val job = JobInfo.Builder(JOB, ComponentName(context, TransferService::class.java))
                .setUserInitiated(true).setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY).build()
            // Refused, for example while the user has stopped such work: saving then needs the app in front, as it always did.
            runCatching { context.getSystemService(JobScheduler::class.java).schedule(job) }
        }

        fun withdraw(context: Context) = context.getSystemService(JobScheduler::class.java).cancel(JOB)
    }
}

/** The running job and the notification Android requires of it. */
internal class Hold(private val service: JobService, private val params: JobParameters) {
    private var shown = 0
    private var shownAt = 0L

    fun show(status: Int, percent: Int?) {
        // Android drops updates that come faster than a few times a second, and the last one is the result.
        val now = SystemClock.elapsedRealtime()
        if (status == shown && now - shownAt < 1000) return
        shown = status
        shownAt = now
        service.setNotification(params, NOTICE, notice(service) {
            setContentTitle(service.getString(status)).setProgress(100, percent ?: 0, percent == null).setOngoing(true)
        }, JobService.JOB_END_NOTIFICATION_POLICY_REMOVE)
    }

    /** [result]: what to tell someone who is not looking at the app; null when there is nothing to tell. */
    fun end(result: Pair<String, String>?) {
        if (result != null) tellOutside(service, result)
        service.jobFinished(params, false)
    }
}

private const val CHANNEL = "transfers"
// Apart, so that the end of the job takes away the progress and never the result.
private const val NOTICE = 1
private const val RESULT = 2

/** Says what came of a transfer. Without the permission for notifications nothing is shown. */
internal fun tellOutside(context: Context, result: Pair<String, String>) =
    context.getSystemService(NotificationManager::class.java).notify(RESULT, notice(context) {
        setContentTitle(result.first).setContentText(result.second).setAutoCancel(true)
    })

private fun notice(context: Context, fill: Notification.Builder.() -> Unit): Notification {
    context.getSystemService(NotificationManager::class.java).createNotificationChannel(
        NotificationChannel(CHANNEL, context.getString(R.string.save_link), NotificationManager.IMPORTANCE_LOW))
    // As from the home screen, which brings back the screen that is there instead of opening another one.
    val open = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        .setClass(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    return Notification.Builder(context, CHANNEL).setSmallIcon(R.drawable.download)
        .setContentIntent(PendingIntent.getActivity(context, 0, open, PendingIntent.FLAG_IMMUTABLE)).apply(fill).build()
}
