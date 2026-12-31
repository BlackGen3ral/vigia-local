package br.com.artho.vigialocal;

import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;
import android.content.res.AssetFileDescriptor;
import android.media.AudioAttributes;
import android.media.AudioManager;
import android.media.MediaPlayer;
import android.os.Handler;
import android.os.Looper;
import android.speech.tts.TextToSpeech;
import java.io.IOException;
import java.util.Locale;

final class ArrivalVoice {
    private static final AudioAttributes AUDIO = new AudioAttributes.Builder()
        .setUsage(AudioAttributes.USAGE_NOTIFICATION)
        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build();
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Context context;
    private TextToSpeech speech;
    private MediaPlayer player;
    private volatile boolean ready;
    private volatile boolean closed;

    ArrivalVoice(Context context) {
        this.context = context;
        speech = new TextToSpeech(context, result -> main.post(() -> {
            if (closed || result != TextToSpeech.SUCCESS) return;
            ready = speech.setLanguage(new Locale("pt", "BR")) >= TextToSpeech.LANG_AVAILABLE;
            speech.setAudioAttributes(AUDIO);
        }));
    }

    static String message(int people) {
        return people == 1 ? "Uma pessoa chegou." : people + " pessoas chegaram.";
    }

    // Title and sentence of a notice about the building; null for people entering.
    static String[] place(String kind) {
        return switch (kind) {
            case "gate" -> new String[] {"Portão da garagem aberto", "O portão da garagem está aberto."};
            case "pool" -> new String[] {"Pessoa na piscina", "Tem uma pessoa na piscina."};
            case "outside" -> new String[] {"Pessoa na área externa", "Tem uma pessoa na área externa."};
            case "offline" -> new String[] {"O Vigia parou", "O computador desligou, ficou sem internet ou o Vigia foi fechado."};
            case "online" -> new String[] {"O Vigia voltou", "O computador está vigiando de novo."};
            case "camera" -> new String[] {"Câmera da entrada parou", "O Vigia está sem imagem da entrada."};
            case "camera2" -> new String[] {"Câmera da garagem parou", "O Vigia está sem imagem da garagem."};
            case "camera3" -> new String[] {"Câmera da piscina parou", "O Vigia está sem imagem da piscina."};
            case "camera4" -> new String[] {"Câmera da área externa parou", "O Vigia está sem imagem da área externa."};
            case "arrival", "test" -> null;
            default -> new String[] {"Aviso do Vigia", "Atualize o app para ver este aviso."};
        };
    }

    static boolean danger(String kind) { return kind.equals("gate") || kind.equals("pool") || kind.equals("outside"); }

    boolean announce(int people, String channelId) { return announce(message(people), people + ".mp3", channelId, 0); }

    boolean announce(String text, String clipName, String channelId, long delay) {
        if (closed) return false;
        var notifications = context.getSystemService(NotificationManager.class);
        var audio = context.getSystemService(AudioManager.class);
        NotificationChannel channel = notifications.getNotificationChannel(channelId);
        if (!notifications.areNotificationsEnabled() || channel == null
            || channel.getImportance() < NotificationManager.IMPORTANCE_DEFAULT || channel.getSound() == null
            || audio.getRingerMode() != AudioManager.RINGER_MODE_NORMAL
            || notifications.getCurrentInterruptionFilter() != NotificationManager.INTERRUPTION_FILTER_ALL) return false;

        AssetFileDescriptor recording = null;
        try { if (clipName != null) recording = context.getAssets().openFd(clipName); }
        catch (IOException ignored) { /* Device speech is available without a packaged clip. */ }
        if (recording == null && !ready) return false;
        var clip = recording;
        main.postDelayed(() -> {
            if (clip != null) {
                try (clip) {
                    if (closed) return;
                    releasePlayer();
                    if (ready) speech.stop();
                    player = new MediaPlayer();
                    player.setAudioAttributes(AUDIO);
                    player.setDataSource(clip.getFileDescriptor(), clip.getStartOffset(), clip.getLength());
                    player.setOnPreparedListener(MediaPlayer::start);
                    player.setOnCompletionListener(done -> releasePlayer());
                    player.setOnErrorListener((failed, what, extra) -> {
                        releasePlayer();
                        speak(text);
                        return true;
                    });
                    player.prepareAsync();
                    return;
                } catch (IOException | RuntimeException e) { releasePlayer(); }
            }
            speak(text);
        }, delay);
        return true;
    }

    private void speak(String text) {
        if (ready && !closed) speech.speak(text, TextToSpeech.QUEUE_FLUSH, null, "vigia-arrival");
    }

    private void releasePlayer() {
        if (player == null) return;
        player.release();
        player = null;
    }

    void close() {
        closed = true;
        releasePlayer();
        speech.shutdown();
    }
}
