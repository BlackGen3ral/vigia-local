package br.com.artho.vigialocal;

import android.app.NotificationManager;
import android.content.*;

public final class RestoreAlerts extends BroadcastReceiver {
    @Override public void onReceive(Context context, Intent intent) {
        String action = intent.getAction();
        if (!Intent.ACTION_BOOT_COMPLETED.equals(action) &&
                !Intent.ACTION_MY_PACKAGE_REPLACED.equals(action)) return;
        SharedPreferences prefs = context.getSharedPreferences(AlertService.PREFS, Context.MODE_PRIVATE);
        if (!prefs.getBoolean(AlertService.ENABLED, false)
                || prefs.getString(AlertService.TOKEN, null) == null
                || !context.getSystemService(NotificationManager.class).areNotificationsEnabled()) return;
        try {
            context.startForegroundService(new Intent(context, AlertService.class));
        } catch (IllegalStateException | SecurityException restricted) {
            // MainActivity retries on the next launch when background starts are restricted.
        }
    }
}
