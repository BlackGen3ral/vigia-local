package br.com.artho.vigialocal;

import android.graphics.*;
import android.os.*;
import org.json.*;
import java.io.IOException;
import java.net.URI;
import java.util.concurrent.*;

/** Keeps one live camera on screen and reconnects by itself until stopped. */
final class LiveFeed {
    interface Listener {
        void liveState(boolean online, JSONArray cameras, int camera);
        void livePicture(Bitmap picture, int camera);
        void liveLost(int status);
    }
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService sender = Executors.newSingleThreadExecutor();
    private final Listener listener;
    private final String token;
    private volatile boolean stopped;
    private volatile int camera;
    private volatile LiveSocket socket;

    LiveFeed(String token, int camera, Listener listener) {
        this.token = token;
        this.camera = camera;
        this.listener = listener;
        new Thread(this::run, "Vigia ao vivo").start();
    }

    void watch(int selected) {
        camera = selected;
        LiveSocket current = socket;
        if (current != null && !stopped) sender.execute(() -> {
            try { current.send("{\"camera\":" + selected + "}"); } catch (IOException e) { current.close(); }
        });
    }

    void stop() {
        stopped = true;
        LiveSocket current = socket;
        // Closing a secure connection touches the network, which is not allowed on the main thread.
        sender.execute(() -> { if (current != null) current.close(); });
        sender.shutdown();
    }

    private void run() {
        int failures = 0;
        while (!stopped) {
            int status = 0;
            long started = SystemClock.elapsedRealtime();
            try (LiveSocket current = new LiveSocket(URI.create(VigiaApi.LIVE_ORIGIN + "/api/live/watch?camera=" + camera), token)) {
                socket = current;
                if (stopped) return;
                current.listen(new LiveSocket.Listener() {
                    @Override public void text(String message) throws IOException {
                        try {
                            JSONObject state = new JSONObject(message);
                            JSONArray cameras = state.optJSONArray("cameras");
                            int selected = state.optInt("camera");
                            post(() -> listener.liveState(state.optBoolean("online"), cameras == null ? new JSONArray() : cameras, selected));
                        } catch (JSONException e) { throw new IOException(e); }
                    }
                    @Override public void picture(byte[] data) throws IOException {
                        Bitmap picture = data.length < 2 ? null : BitmapFactory.decodeByteArray(data, 1, data.length - 1);
                        current.send("ok"); // the next pictures come only as fast as this phone shows them
                        int from = data.length == 0 ? 0 : data[0] & 255;
                        if (picture != null) post(() -> listener.livePicture(picture, from));
                    }
                });
            } catch (LiveSocket.Refused e) { status = e.status; }
            catch (IOException | RuntimeException ignored) { }
            finally { socket = null; }
            if (stopped) return;
            int lost = status;
            post(() -> listener.liveLost(lost));
            failures = SystemClock.elapsedRealtime() - started > 30000 ? 0 : failures + 1;
            SystemClock.sleep(Math.min(20000, 1000L << Math.min(failures, 5)));
        }
    }

    private void post(Runnable action) { main.post(() -> { if (!stopped) action.run(); }); }
}
