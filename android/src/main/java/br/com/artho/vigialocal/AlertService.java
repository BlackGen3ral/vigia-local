package br.com.artho.vigialocal;

import android.app.*;
import android.content.*;
import android.graphics.Bitmap;
import android.media.AudioAttributes;
import android.media.RingtoneManager;
import android.net.Uri;
import android.os.IBinder;
import android.os.SystemClock;
import org.json.*;
import java.util.concurrent.*;

public final class AlertService extends Service {
    static final String PREFS = "vigia";
    static final String ENABLED = "alerts";
    static final String TOKEN = "store";
    static final String CURSOR = "cursor";
    private static final String BACKGROUND = "monitor";
    private static final String ARRIVALS = "chegadas";
    private static final String DANGER = "perigo";
    private static final String STATE = "funcionamento";
    private NoticeLink link;
    private long nextLook; // used only by the worker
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
        NotificationChannel danger = new NotificationChannel(DANGER, "Perigo: portão e área externa", NotificationManager.IMPORTANCE_HIGH);
        danger.enableVibration(true);
        danger.setVibrationPattern(new long[] {0, 500, 150, 500, 150, 500});
        danger.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        danger.setSound(Uri.parse("android.resource://" + context.getPackageName() + "/raw/perigo"),
            new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION).build());
        NotificationChannel state = new NotificationChannel(STATE, "Vigia ou câmera parou", NotificationManager.IMPORTANCE_HIGH);
        state.enableVibration(true);
        manager.createNotificationChannel(danger);
        manager.createNotificationChannel(state);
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
            link = new NoticeLink(this, prefs.getString(TOKEN, ""), () -> {
                try { worker.execute(() -> look(prefs)); }
                catch (RejectedExecutionException closing) { /* The service is stopping. */ }
            });
            worker.scheduleWithFixedDelay(() -> {
                // A thrown exception cancels all future runs of a periodic task.
                // While the service can tell this phone at once, looking is only a safety net.
                if (!link.connected() || SystemClock.elapsedRealtime() >= nextLook) look(prefs);
                try { AndroidUpdate.get(this).check(false); }
                catch (RuntimeException ignored) { /* Updates are independent of alerts. */ }
            }, 0, 25, TimeUnit.SECONDS);
        }
        return START_STICKY;
    }

    private void look(SharedPreferences prefs) {
        nextLook = SystemClock.elapsedRealtime() + 120000;
        try { poll(prefs); }
        catch (RuntimeException ignored) { /* Retry without advancing the cursor. */ }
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
        String kind = event.optString("kind");
        boolean danger = ArrivalVoice.danger(kind), back = kind.equals("online");
        String channel = danger ? DANGER : back ? BACKGROUND : place != null ? STATE : ARRIVALS;
        Notification.Builder notification = new Notification.Builder(this, channel)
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
        // Danger and stops keep their own sound and vibration, and the voice comes right after it.
        if (place != null) { if (currentVoice != null && !back) currentVoice.announce(danger ? place[1] : place[0] + ".", null, channel, danger ? 2000 : 1500); }
        else if (!test && currentVoice != null && currentVoice.announce(people, ARRIVALS)) {
            notification.setGroup("vigia-spoken").setGroupAlertBehavior(Notification.GROUP_ALERT_SUMMARY);
        }
        // "Voltou" takes the place of "parou".
        boolean entrance = back || kind.equals("offline") || kind.equals("camera");
        getSystemService(NotificationManager.class).notify(entrance ? 101 : id.hashCode(), notification.build());
    }

    private PendingIntent open() {
        Intent intent = new Intent(this, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP);
        return PendingIntent.getActivity(this, 0, intent, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
    }
    @Override public IBinder onBind(Intent intent) { return null; }
    @Override public void onDestroy() {
        if (link != null) link.close();
        if (worker != null) worker.shutdownNow();
        if (voice != null) voice.close();
        super.onDestroy();
    }
}
