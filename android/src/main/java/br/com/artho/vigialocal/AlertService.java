package br.com.artho.vigialocal;

import android.app.*;
import android.content.*;
import android.graphics.Bitmap;
import android.media.AudioAttributes;
import android.media.RingtoneManager;
import android.os.IBinder;
import org.json.*;
import java.util.concurrent.*;

public final class AlertService extends Service {
    static final String PREFS = "vigia";
    static final String ENABLED = "alerts";
    static final String TOKEN = "store";
    static final String CURSOR = "cursor";
    private static final String BACKGROUND = "monitor";
    private static final String ARRIVALS = "chegadas";
    private ScheduledExecutorService worker;
    private volatile ArrivalVoice voice;

    static void channels(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        NotificationChannel background = new NotificationChannel(BACKGROUND, "Vigia em segundo plano", NotificationManager.IMPORTANCE_LOW);
        NotificationChannel arrivals = new NotificationChannel(ARRIVALS, "Chegadas e testes", NotificationManager.IMPORTANCE_HIGH);
        arrivals.enableVibration(true);
        arrivals.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        arrivals.setSound(RingtoneManager.getDefaultUri(RingtoneManager.TYPE_NOTIFICATION),
            new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION).build());
        manager.createNotificationChannel(background);
        manager.createNotificationChannel(arrivals);
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        SharedPreferences prefs = getSharedPreferences(PREFS, MODE_PRIVATE);
        if (!prefs.getBoolean(ENABLED, false) || prefs.getString(TOKEN, null) == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        channels(this);
        startForeground(100, new Notification.Builder(this, BACKGROUND).setSmallIcon(R.drawable.ic_alert)
            .setContentTitle("Vigia Local ativo").setContentText("Buscando avisos da sua loja.")
            .setOngoing(true).setContentIntent(open()).build());
        if (worker == null) {
            voice = new ArrivalVoice(this);
            worker = Executors.newSingleThreadScheduledExecutor();
            worker.scheduleWithFixedDelay(() -> {
                // A thrown exception cancels all future runs of a periodic task.
                try { poll(prefs); }
                catch (RuntimeException ignored) { /* Retry without advancing the cursor. */ }
                try { AndroidUpdate.get(this).check(false); }
                catch (RuntimeException ignored) { /* Updates are independent of alerts. */ }
            }, 0, 25, TimeUnit.SECONDS);
        }
        return START_STICKY;
    }

    private void poll(SharedPreferences prefs) {
        String token = prefs.getString(TOKEN, null);
        if (token == null || !prefs.getBoolean(ENABLED, false)) return;

        try {
            long since = prefs.getLong(CURSOR, 0);
            JSONArray events = VigiaApi.arrivalsAfter(token, since).getJSONArray("events");
            long newest = since;
            for (int i = events.length() - 1; i >= 0; i--) {
                JSONObject event = events.getJSONObject(i);
                long time = event.getLong("time");
                newest = Math.max(time, newest);
                if (event.optBoolean("notified", true) && time > since && time >= System.currentTimeMillis() - 120000) {
                    if (!token.equals(prefs.getString(TOKEN, null)) || !prefs.getBoolean(ENABLED, false)) return;
                    showArrival(event, token);
                }
            }
            if (token.equals(prefs.getString(TOKEN, null))) prefs.edit().putLong(CURSOR, newest).apply();
        } catch (Exception ignored) {
            // Keep the cursor so the next successful request can catch up.
        }
    }

    private void showArrival(JSONObject event, String token) {
        boolean test = "test".equals(event.optString("kind"));
        String[] place = ArrivalVoice.place(event.optString("kind"));
        String id = event.optString("id");
        int people = Math.max(1, event.optInt("people", 1));
        Notification.Builder notification = new Notification.Builder(this, ARRIVALS)
            .setSmallIcon(R.drawable.ic_alert)
            .setContentTitle(place != null ? place[0] : test ? "Teste do Vigia Local" : "Entrada registrada")
            .setContentText(place != null ? place[1] : test ? "Seu celular recebeu o aviso de teste." : ArrivalVoice.message(people))
            .setVisibility(Notification.VISIBILITY_PRIVATE).setAutoCancel(true).setContentIntent(open());
        if (!test && event.optBoolean("hasThumbnail")) {
            long expiresAt = event.optLong("time") + VigiaApi.PHOTO_LIFETIME_MS;
            if (expiresAt > System.currentTimeMillis()) {
                Bitmap image = VigiaApi.thumbnail(id, token);
                long remaining = expiresAt - System.currentTimeMillis();
                if (image != null && remaining > 0) {
                    notification.setStyle(new Notification.BigPictureStyle().bigPicture(image));
                    notification.setTimeoutAfter(remaining);
                }
            }
        }
        ArrivalVoice currentVoice = voice;
        if (!test && currentVoice != null && (place != null ? currentVoice.announce(place[1], null, ARRIVALS) : currentVoice.announce(people, ARRIVALS))) {
            notification.setGroup("vigia-spoken").setGroupAlertBehavior(Notification.GROUP_ALERT_SUMMARY);
        }
        getSystemService(NotificationManager.class).notify(id.hashCode(), notification.build());
    }

    private PendingIntent open() {
        Intent intent = new Intent(this, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(this, 0, intent, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
    }
    @Override public IBinder onBind(Intent intent) { return null; }
    @Override public void onDestroy() {
        if (worker != null) worker.shutdownNow();
        if (voice != null) voice.close();
        super.onDestroy();
    }
}
