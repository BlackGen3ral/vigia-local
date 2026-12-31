package br.com.artho.vigialocal;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import org.json.JSONObject;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;

final class VigiaApi {
    static final String ORIGIN = "https://vigia-local.pages.dev";
    static final String LIVE_ORIGIN = "wss://vigia-local.arthurgabrielfera.workers.dev"; // the service itself, without the site in between
    static final long PHOTO_LIFETIME_MS = 10 * 60 * 1000L;

    static String login(String password) throws Exception {
        if (password.trim().length() < 6) throw new IOException("Digite a senha da loja.");
        return json(ORIGIN + "/api/login", null, new JSONObject().put("password", password)).getString("token");
    }

    static JSONObject events(String token) throws Exception { return json(ORIGIN + "/api/events?alerts=2", token, null); }
    static JSONObject arrivalsAfter(String token, long since) throws Exception {
        return json(ORIGIN + "/api/events?alerts=2&after=" + since, token, null);
    }
    static JSONObject update() throws Exception { return json(ORIGIN + "/api/android/update", null, null); }
    static Bitmap thumbnail(String event, String token) {
        if (!event.matches("[a-f0-9-]{36}")) return null;
        try {
            byte[] data = request(ORIGIN + "/api/event-thumbnail/" + event, token, null, 24 * 1024);
            return BitmapFactory.decodeByteArray(data, 0, data.length);
        } catch (Exception ignored) { return null; }
    }

    private static JSONObject json(String url, String token, JSONObject payload) throws Exception {
        return new JSONObject(new String(request(url, token, payload, 64 * 1024), StandardCharsets.UTF_8));
    }

    private static byte[] request(String url, String token, JSONObject payload, int limit) throws Exception {
        HttpURLConnection connection = (HttpURLConnection) new URL(url).openConnection();
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(6500);
        connection.setReadTimeout(6500);
        connection.setRequestProperty("User-Agent", "VigiaLocal-Android");
        if (token != null) connection.setRequestProperty("Authorization", "Bearer " + token);
        try {
            if (payload != null) {
                connection.setRequestMethod("POST");
                connection.setDoOutput(true);
                connection.setRequestProperty("Content-Type", "application/json");
                try (OutputStream output = connection.getOutputStream()) {
                    output.write(payload.toString().getBytes(StandardCharsets.UTF_8));
                }
            }
            int status = connection.getResponseCode();
            if (status >= 400 && status < 500)
                throw new IOException(status == 429 ? "Muitas tentativas. Aguarde alguns minutos."
                    : status == 401 && token == null ? "Senha incorreta."
                    : status == 401 || status == 404 ? "Este celular não tem mais acesso à loja." : "Tente novamente.");
            if (status != 200) throw new IOException("O serviço está indisponível agora.");
            try (InputStream input = connection.getInputStream(); ByteArrayOutputStream output = new ByteArrayOutputStream()) {
                byte[] buffer = new byte[4096];
                for (int count; (count = input.read(buffer)) != -1;) {
                    if (output.size() + count > limit) throw new IOException("Resposta maior que o limite.");
                    output.write(buffer, 0, count);
                }
                return output.toByteArray();
            }
        } finally { connection.disconnect(); }
    }

    private VigiaApi() {}
}
