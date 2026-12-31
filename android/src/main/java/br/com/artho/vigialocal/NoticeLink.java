package br.com.artho.vigialocal;

import android.content.Context;
import android.net.*;
import android.os.PowerManager;
import java.io.IOException;
import java.net.URI;

/** A quiet connection that says when there is something new, so notices do not wait for the next look. */
final class NoticeLink {
    private static final int IDLE_MS = 55000;
    private final String token;
    private final Runnable look;
    private final ConnectivityManager network;
    private final PowerManager.WakeLock awake;
    private final Object pause = new Object();
    private volatile boolean closed, connected;
    private volatile LiveSocket socket;
    private final ConnectivityManager.NetworkCallback changes = new ConnectivityManager.NetworkCallback() {
        private Network current;
        @Override public void onAvailable(Network available) {
            boolean changed = current != null && !current.equals(available);
            current = available;
            // The old connection belongs to the network that was left behind.
            LiveSocket old = socket;
            if (changed && old != null) new Thread(old::close, "Vigia troca de rede").start();
            synchronized (pause) { pause.notifyAll(); }
        }
    };

    NoticeLink(Context context, String token, Runnable look) {
        this.token = token;
        this.look = look;
        network = context.getSystemService(ConnectivityManager.class);
        awake = context.getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "vigia:aviso");
        awake.setReferenceCounted(false);
        network.registerDefaultNetworkCallback(changes);
        new Thread(this::run, "Vigia avisos").start();
    }

    boolean connected() { return connected; }

    private void run() {
        int failures = 0;
        while (!closed) {
            try (LiveSocket current = new LiveSocket(URI.create(VigiaApi.LIVE_ORIGIN + "/api/live/notices"), token, IDLE_MS)) {
                socket = current;
                if (closed) return;
                connected = true;
                failures = 0;
                look.run(); // whatever happened while disconnected
                current.listen(new LiveSocket.Listener() {
                    @Override public void text(String message) {
                        awake.acquire(12000); // enough to fetch the notice, sound and speak
                        look.run();
                    }
                    @Override public void picture(byte[] data) { }
                });
            } catch (IOException | RuntimeException ignored) { /* The regular look continues meanwhile. */ }
            finally { socket = null; connected = false; }
            synchronized (pause) {
                if (closed) return;
                try { pause.wait(Math.min(60000, 2000L << Math.min(failures++, 5))); }
                catch (InterruptedException e) { return; }
            }
        }
    }

    void close() {
        closed = true;
        network.unregisterNetworkCallback(changes);
        LiveSocket current = socket;
        // Closing a secure connection touches the network, which is not allowed on the main thread.
        if (current != null) new Thread(current::close, "Vigia encerra avisos").start();
        synchronized (pause) { pause.notifyAll(); }
        if (awake.isHeld()) awake.release();
    }
}
