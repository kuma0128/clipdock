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
    init {
        service.getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL, service.getString(R.string.save_link), NotificationManager.IMPORTANCE_LOW))
    }

    fun show(status: Int, percent: Int?) = post(JobService.JOB_END_NOTIFICATION_POLICY_REMOVE) {
        setContentTitle(service.getString(status)).setProgress(100, percent ?: 0, percent == null).setOngoing(true)
    }

    /** [result]: what to tell someone who is not looking at the app; null when there is nothing to tell. */
    fun end(result: Pair<String, String>?) {
        if (result != null) post(JobService.JOB_END_NOTIFICATION_POLICY_DETACH) {
            setContentTitle(result.first).setContentText(result.second).setAutoCancel(true)
        }
        service.jobFinished(params, false)
    }

    private fun post(atEnd: Int, fill: Notification.Builder.() -> Unit) {
        val open = PendingIntent.getActivity(service, 0, Intent(service, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val notification = Notification.Builder(service, CHANNEL).setSmallIcon(R.drawable.download)
            .setContentIntent(open).setOnlyAlertOnce(true).apply(fill).build()
        service.setNotification(params, 1, notification, atEnd)
    }

    private companion object { const val CHANNEL = "transfers" }
}
