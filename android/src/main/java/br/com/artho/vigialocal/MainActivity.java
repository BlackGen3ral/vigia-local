package br.com.artho.vigialocal;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.*;
import android.content.pm.*;
import android.content.res.*;
import android.graphics.Bitmap;
import android.net.*;
import android.os.*;
import android.provider.Settings;
import android.text.InputType;
import android.text.format.DateUtils;
import android.text.method.PasswordTransformationMethod;
import android.view.*;
import android.widget.*;
import org.json.*;
import java.text.DateFormat;
import java.util.*;
import java.util.concurrent.*;

public final class MainActivity extends Activity implements AndroidUpdate.Listener, LiveFeed.Listener {
    private static final String CAMERA = "camera";
    private static final int LIVE = 0, ARRIVALS = 1, OPTIONS = 2;
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final ExecutorService photoWorker = Executors.newSingleThreadExecutor();
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable autoRefresh = new Runnable() {
        @Override public void run() { refresh(); main.postDelayed(this, 20000); }
    };
    private SharedPreferences prefs;
    private FrameLayout root, pages;
    private final View[] screens = new View[3];
    private final LinearLayout[] tabs = new LinearLayout[3];
    private int screen = LIVE;
    private LinearLayout history, cameraChips, liveColumn;
    private TextView status, alertStatus, feedback, today, lastArrival, total, liveTitle;
    private Button alertButton, update;
    private boolean fetching, resumed, waitingInstallPermission;
    private AndroidUpdate updater;
    private TextView updateStatus;
    private AlertDialog arrivalPhoto;
    private final Map<String, Bitmap> photos = new HashMap<>();
    private final Set<String> loadingPhotos = new HashSet<>();
    private JSONObject latestEvents;

    private LiveStage stage;
    private LiveFeed feed;
    private JSONArray cameras = new JSONArray();
    private int camera;
    private boolean fullScreen, chosenToWatch;
    private final Runnable noPicture = () -> {
        if (feed != null && stage != null) stage.message("Sem imagem desta câmera", "Aguardando o computador da loja enviar o vídeo.", false);
    };

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        prefs = getSharedPreferences(AlertService.PREFS, MODE_PRIVATE);
        AlertService.channels(this);
        updater = AndroidUpdate.get(this);
        waitingInstallPermission = state != null && state.getBoolean("installPermission");
        camera = prefs.getInt(CAMERA, 0);
        if (state != null) screen = state.getInt("screen");
        render();
        updater.check(false);
    }

    @Override public void onResume() {
        super.onResume();
        resumed = true;
        if (waitingInstallPermission) {
            waitingInstallPermission = false;
            if (getPackageManager().canRequestPackageInstalls()) updater.prompted = false;
        }
        updater.attach(this);
        updater.check(false);
        if (alertButton != null) updateAlertState();
        if (enabled() && permissionGranted())
            startForegroundService(new Intent(this, AlertService.class));
        main.removeCallbacks(autoRefresh);
        main.post(autoRefresh);
        if (screen == LIVE) openLive();
    }
    @Override public void onPause() {
        resumed = false;
        stopLive();
        if (arrivalPhoto != null) arrivalPhoto.dismiss();
        updater.detach(this);
        main.removeCallbacks(autoRefresh);
        super.onPause();
    }
    @Override public void onSaveInstanceState(Bundle state) { state.putBoolean("installPermission", waitingInstallPermission); state.putInt("screen", screen); super.onSaveInstanceState(state); }
    @Override public void onDestroy() { worker.shutdownNow(); photoWorker.shutdownNow(); super.onDestroy(); }

    private void render() {
        stopLive();
        String token = prefs.getString(AlertService.TOKEN, null);
        root = new FrameLayout(this);
        root.setBackgroundColor(Ui.BASE);
        LinearLayout frame = Ui.column(this);
        pages = new FrameLayout(this);
        frame.addView(pages, new LinearLayout.LayoutParams(-1, 0, 1));
        root.addView(frame, new FrameLayout.LayoutParams(-1, -1));
        root.setOnApplyWindowInsetsListener((view, insets) -> {
            if (Build.VERSION.SDK_INT >= 30) {
                android.graphics.Insets bars = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout() | WindowInsets.Type.ime());
                if (fullScreen) root.setPadding(0, 0, 0, 0);
                else root.setPadding(bars.left, bars.top, bars.right, bars.bottom);
            }
            return insets;
        });
        alertButton = null;
        history = null;
        status = null;
        stage = null;
        feedback = Ui.text(this, "", 14, Ui.MUTED, false);
        feedback.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        feedback.setVisibility(View.GONE);
        updateStatus = Ui.text(this, "", 14, Ui.MUTED, false);
        update = Ui.button(this, "Verificar atualização", false);
        update.setOnClickListener(view -> { if (updater.ready) installUpdate(); else updater.check(true); });

        if (token == null) pages.addView(linkScreen());
        else {
            screens[LIVE] = liveScreen();
            screens[ARRIVALS] = arrivalsScreen();
            screens[OPTIONS] = optionsScreen();
            for (View page : screens) pages.addView(page);
            LinearLayout navigation = new LinearLayout(this);
            navigation.setPadding(dp(8), dp(6), dp(8), dp(6));
            navigation.setBackgroundColor(Ui.CARD);
            tab(navigation, LIVE, "Ao vivo", R.drawable.ic_camera);
            tab(navigation, ARRIVALS, "Chegadas", R.drawable.ic_people);
            tab(navigation, OPTIONS, "Ajustes", R.drawable.ic_settings);
            frame.addView(navigation, new LinearLayout.LayoutParams(-1, -2));
            updateAlertState();
        }
        updateChanged();
        setContentView(root);
        if (token != null) select(screen);
        if (latestEvents != null && token != null) showEvents(latestEvents);
    }

    private void tab(LinearLayout navigation, int index, String label, int icon) {
        LinearLayout tab = Ui.column(this);
        tab.setGravity(Gravity.CENTER);
        tab.setBackground(Ui.ripple(this, 0, 14));
        tab.setPadding(0, dp(7), 0, dp(7));
        ImageView image = new ImageView(this);
        image.setImageResource(icon);
        tab.addView(image, new LinearLayout.LayoutParams(dp(24), dp(24)));
        TextView text = Ui.text(this, label, 12, Ui.MUTED, true);
        text.setGravity(Gravity.CENTER);
        Ui.add(tab, text, 3);
        tab.setOnClickListener(view -> select(index));
        tab.setMinimumHeight(dp(56));
        tabs[index] = tab;
        navigation.addView(tab, new LinearLayout.LayoutParams(0, -2, 1));
    }

    private void select(int index) {
        screen = index;
        for (int i = 0; i < 3; i++) {
            screens[i].setVisibility(i == index ? View.VISIBLE : View.GONE);
            tabs[i].setSelected(i == index);
            int color = i == index ? Ui.SOFT : Ui.MUTED;
            ((ImageView) tabs[i].getChildAt(0)).setImageTintList(ColorStateList.valueOf(color));
            ((TextView) tabs[i].getChildAt(1)).setTextColor(color);
        }
        if (index != LIVE) stopLive();
        else if (resumed) openLive();
    }

    private ScrollView page(LinearLayout content) {
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        int side = Math.max(dp(18), (getResources().getDisplayMetrics().widthPixels - dp(620)) / 2);
        content.setPadding(side, dp(20), side, dp(24));
        scroll.addView(content);
        return scroll;
    }

    private View linkScreen() {
        LinearLayout content = Ui.column(this);
        ImageView icon = new ImageView(this);
        icon.setImageResource(R.drawable.ic_vigia);
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(56), dp(56));
        iconParams.topMargin = dp(28);
        content.addView(icon, iconParams);
        Ui.add(content, Ui.text(this, "Conecte sua loja", 28, Ui.INK, true), 22);
        Ui.add(content, Ui.text(this, "Digite a senha da loja. Ela é criada no Vigia do computador, em Equipe e avisos.", 15, Ui.MUTED, false), 8);
        LinearLayout card = Ui.card(this);
        Ui.add(content, card, 24);
        TextView label = Ui.text(this, "Senha da loja", 14, Ui.MUTED, false);
        Ui.add(card, label, 0);
        EditText input = new EditText(this);
        input.setId(View.generateViewId());
        label.setLabelFor(input.getId());
        input.setSingleLine();
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        input.setTextColor(Ui.INK);
        input.setMinHeight(dp(50));
        input.setPadding(dp(14), 0, dp(14), 0);
        input.setBackground(Ui.round(this, Ui.BASE, 12));
        Ui.add(card, input, 8);
        CheckBox show = new CheckBox(this);
        show.setText("Mostrar senha");
        show.setTextSize(14);
        show.setTextColor(Ui.MUTED);
        show.setButtonTintList(ColorStateList.valueOf(Ui.SOFT));
        show.setMinHeight(dp(48));
        show.setOnCheckedChangeListener((view, visible) -> {
            input.setTransformationMethod(visible ? null : PasswordTransformationMethod.getInstance());
            input.setSelection(input.length());
        });
        Ui.add(card, show, 4);
        Button link = Ui.button(this, "Entrar", true);
        Ui.add(card, link, 6);
        link.setOnClickListener(view -> bind(input.getText().toString(), link));
        Ui.add(content, feedback, 14);
        Ui.add(content, updateStatus, 28);
        Ui.add(content, update, 8);
        Ui.add(content, Ui.text(this, "Versão " + version(), 13, Ui.MUTED, false), 14);
        return page(content);
    }

    private View liveScreen() {
        liveColumn = Ui.column(this);
        liveTitle = Ui.text(this, "Entrada da loja", 26, Ui.INK, true);
        Ui.add(liveColumn, liveTitle, 0);
        status = Ui.text(this, "Consultando o computador da loja…", 14, Ui.MUTED, false);
        Ui.add(liveColumn, status, 3);
        stage = new LiveStage(this, () -> { chosenToWatch = true; startLive(); }, () -> setFullScreen(!fullScreen));
        Ui.add(liveColumn, stage, 16);
        HorizontalScrollView strip = new HorizontalScrollView(this);
        strip.setHorizontalScrollBarEnabled(false);
        cameraChips = new LinearLayout(this);
        strip.addView(cameraChips);
        Ui.add(liveColumn, strip, 12);
        showCameras();

        LinearLayout summary = Ui.card(this);
        Ui.add(liveColumn, summary, 16);
        Ui.add(summary, Ui.text(this, "Chegadas hoje", 15, Ui.INK, true), 0);
        today = Ui.text(this, "—", 40, Ui.INK, true);
        Ui.add(summary, today, 2);
        lastArrival = Ui.text(this, "", 14, Ui.MUTED, false);
        Ui.add(summary, lastArrival, 0);
        Button all = Ui.button(this, "Ver chegadas", false);
        all.setOnClickListener(view -> select(ARRIVALS));
        Ui.add(summary, all, 14);
        return page(liveColumn);
    }

    private View arrivalsScreen() {
        LinearLayout content = Ui.column(this);
        Ui.add(content, Ui.text(this, "Chegadas", 26, Ui.INK, true), 0);
        total = Ui.text(this, "", 14, Ui.MUTED, false);
        Ui.add(content, total, 3);
        history = Ui.column(this);
        Ui.add(content, history, 12);
        Ui.add(history, Ui.text(this, "Carregando…", 14, Ui.MUTED, false), 8);
        return page(content);
    }

    private View optionsScreen() {
        LinearLayout content = Ui.column(this);
        Ui.add(content, Ui.text(this, "Ajustes", 26, Ui.INK, true), 0);
        LinearLayout alerts = Ui.card(this);
        Ui.add(content, alerts, 18);
        Ui.add(alerts, Ui.text(this, "Avisos", 17, Ui.INK, true), 0);
        alertStatus = Ui.text(this, "", 14, Ui.MUTED, false);
        Ui.add(alerts, alertStatus, 6);
        alertButton = Ui.button(this, "Ativar avisos", true);
        Ui.add(alerts, alertButton, 14);
        alertButton.setOnClickListener(view -> toggleAlerts());
        Button system = Ui.button(this, "Som e notificações", false);
        Ui.add(alerts, system, 8);
        system.setOnClickListener(view -> startActivity(new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
            .putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName())));
        Ui.add(alerts, feedback, 8);

        LinearLayout updates = Ui.card(this);
        Ui.add(content, updates, 12);
        Ui.add(updates, Ui.text(this, "Atualizações", 17, Ui.INK, true), 0);
        Ui.add(updates, Ui.text(this, "Versão " + version(), 14, Ui.MUTED, false), 6);
        Ui.add(updates, updateStatus, 2);
        Ui.add(updates, update, 14);

        Button unlink = Ui.button(this, "Desvincular este celular", false);
        Ui.add(content, unlink, 20);
        unlink.setOnClickListener(view -> new AlertDialog.Builder(this)
            .setTitle("Desvincular a loja?").setMessage("O celular deixa de receber os avisos e de ver as câmeras. Para voltar, digite a senha da loja.")
            .setNegativeButton("Cancelar", null).setPositiveButton("Desvincular", (dialog, which) -> {
                stopService(new Intent(this, AlertService.class));
                prefs.edit().remove(AlertService.TOKEN).remove(AlertService.CURSOR).remove(AlertService.ENABLED).remove(CAMERA).apply();
                latestEvents = null;
                photos.clear();
                cameras = new JSONArray();
                camera = 0;
                screen = LIVE;
                render();
            }).show());
        return page(content);
    }

    // Starts by itself on Wi-Fi. On mobile data it waits for a tap, because video uses the data plan.
    private void openLive() {
        if (stage == null || feed != null) return;
        ConnectivityManager network = getSystemService(ConnectivityManager.class);
        if (chosenToWatch || !network.isActiveNetworkMetered()) startLive();
        else stage.message("", "Você está nos dados móveis. O vídeo usa cerca de 12 MB por minuto.", true);
    }

    private void startLive() {
        String token = prefs.getString(AlertService.TOKEN, null);
        if (token == null || !resumed || feed != null) return;
        stage.message("Conectando…", "", false);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        feed = new LiveFeed(token, camera, this);
    }

    private void stopLive() {
        if (fullScreen) setFullScreen(false);
        main.removeCallbacks(noPicture);
        if (feed != null) feed.stop();
        feed = null;
        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        if (stage != null) stage.message("", "", true);
    }

    @Override public void liveState(boolean online, JSONArray shared, int selected) {
        if (stage == null) return;
        cameras = shared;
        if (shared.length() > 0) camera = selected;
        showCameras();
        main.removeCallbacks(noPicture);
        if (!online && latestEvents != null && !latestEvents.optBoolean("online"))
            stage.message("Computador da loja sem conexão", "O vídeo volta quando o Vigia do computador estiver ligado e com internet.", false);
        else if (!online || shared.length() == 0)
            stage.message("Câmera não liberada", "No Vigia do computador, abra Equipe e avisos e ligue Permitir ver a câmera no celular.", false);
        else {
            stage.message("Abrindo a câmera…", "", false);
            main.postDelayed(noPicture, 10000);
        }
    }

    @Override public void livePicture(Bitmap picture, int from) {
        if (stage == null || from != camera) return;
        main.removeCallbacks(noPicture);
        main.postDelayed(noPicture, 6000);
        stage.show(picture);
    }

    @Override public void liveLost(int code) {
        if (stage == null) return;
        main.removeCallbacks(noPicture);
        if (code == 429) stage.message("Muitos celulares assistindo", "Tentando novamente em instantes.", false);
        else if (code == 401 || code == 404) stage.message("Acesso inválido", "Desvincule este celular em Ajustes e entre com a senha da loja.", false);
        else stage.message("Reconectando…", "Confira a internet do celular.", false);
    }

    private void showCameras() {
        cameraChips.removeAllViews();
        String name = "Entrada da loja";
        for (int i = 0; i < cameras.length(); i++) {
            JSONObject item = cameras.optJSONObject(i);
            if (item == null) continue;
            int id = item.optInt("id");
            if (id == camera) name = item.optString("name");
            if (cameras.length() == 1) continue;
            Button chip = Ui.button(this, item.optString("name"), id == camera);
            chip.setSelected(id == camera);
            chip.setOnClickListener(view -> watch(id));
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-2, dp(48));
            params.rightMargin = dp(8);
            cameraChips.addView(chip, params);
        }
        liveTitle.setText(name);
        stage.name(name);
    }

    private void watch(int id) {
        if (id == camera) return;
        camera = id;
        prefs.edit().putInt(CAMERA, id).apply();
        showCameras();
        if (feed == null) { chosenToWatch = true; startLive(); }
        else {
            stage.message("Abrindo a câmera…", "", false);
            feed.watch(id);
        }
    }

    private void setFullScreen(boolean enabled) {
        if (fullScreen == enabled || stage == null) return;
        fullScreen = enabled;
        ((ViewGroup) stage.getParent()).removeView(stage);
        stage.setFull(enabled);
        if (enabled) root.addView(stage, new FrameLayout.LayoutParams(-1, -1));
        else {
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-1, -2);
            params.topMargin = dp(16);
            liveColumn.addView(stage, 2, params);
        }
        setRequestedOrientation(enabled ? ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE : ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED);
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController bars = getWindow().getInsetsController();
            if (bars != null) {
                bars.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                if (enabled) bars.hide(WindowInsets.Type.systemBars()); else bars.show(WindowInsets.Type.systemBars());
            }
        } else getWindow().getDecorView().setSystemUiVisibility(enabled
            ? View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY : 0);
        root.requestApplyInsets();
    }

    @Override public void onBackPressed() {
        if (fullScreen) setFullScreen(false);
        else if (prefs.getString(AlertService.TOKEN, null) != null && screen != LIVE) select(LIVE);
        else super.onBackPressed();
    }

    @Override public void onConfigurationChanged(Configuration changed) {
        super.onConfigurationChanged(changed);
        if (prefs.getString(AlertService.TOKEN, null) == null) return;
        int side = Math.max(dp(18), (getResources().getDisplayMetrics().widthPixels - dp(620)) / 2);
        for (View page : screens) {
            View content = ((ScrollView) page).getChildAt(0);
            content.setPadding(side, content.getPaddingTop(), side, content.getPaddingBottom());
        }
    }

    private void bind(String input, Button link) {
        link.setEnabled(false);
        tell("Entrando…");
        worker.execute(() -> {
            try {
                String token = VigiaApi.login(input);
                JSONObject result = VigiaApi.events(token);
                runOnUiThread(() -> {
                    if (isDestroyed()) return;
                    prefs.edit().putString(AlertService.TOKEN, token).apply();
                    latestEvents = result;
                    render();
                    select(LIVE);
                });
            } catch (Exception e) {
                runOnUiThread(() -> {
                    if (isDestroyed()) return;
                    tell(e instanceof java.io.IOException && e.getMessage() != null &&
                        !e.getMessage().contains("https") ? e.getMessage() : "Não foi possível vincular. Confira a senha e a internet.");
                    link.setEnabled(true);
                });
            }
        });
    }

    private void tell(String message) {
        feedback.setText(message);
        feedback.setVisibility(message.isEmpty() ? View.GONE : View.VISIBLE);
    }

    private void refresh() {
        String token = prefs.getString(AlertService.TOKEN, null);
        if (token == null || fetching) return;
        fetching = true;
        worker.execute(() -> {
            try {
                JSONObject result = VigiaApi.events(token);
                runOnUiThread(() -> {
                    if (!isDestroyed() && token.equals(prefs.getString(AlertService.TOKEN, null))) showEvents(result);
                });
            } catch (Exception ignored) {
                runOnUiThread(() -> {
                    if (!isDestroyed() && status != null) status.setText("Sem conexão com o serviço. Tentando novamente.");
                });
            } finally { runOnUiThread(() -> fetching = false); }
        });
    }

    private void showEvents(JSONObject result) {
        latestEvents = result;
        if (history == null) return;
        status.setText(result.optBoolean("online") ? "Vigiando a entrada agora" : "O computador da loja está desligado ou sem internet.");
        long since = result.optLong("countingSince");
        total.setText(since > 0 ? result.optLong("totalEntries") + " entradas desde " + DateFormat.getDateInstance(DateFormat.SHORT).format(new Date(since)) : "");
        JSONArray events = result.optJSONArray("events");
        int length = events == null ? 0 : events.length(), people = 0;
        boolean allToday = length > 0;
        JSONObject last = null;
        history.removeAllViews();
        String group = null;
        Set<String> valid = new HashSet<>();
        for (int index = 0; index < length; index++) {
            JSONObject event = events.optJSONObject(index);
            if (event == null) continue;
            long time = event.optLong("time");
            boolean test = "test".equals(event.optString("kind")), entry = !test && ArrivalVoice.place(event.optString("kind")) == null;
            if (!DateUtils.isToday(time)) allToday = false;
            else if (entry) people += Math.max(1, event.optInt("people", 1));
            if (entry && last == null) last = event;
            String day = DateUtils.isToday(time) ? "Hoje" : DateUtils.isToday(time + DateUtils.DAY_IN_MILLIS) ? "Ontem"
                : DateFormat.getDateInstance(DateFormat.LONG).format(new Date(time));
            if (!day.equals(group)) {
                Ui.add(history, Ui.text(this, day, 15, Ui.MUTED, true), group == null ? 6 : 22);
                group = day;
            }
            Ui.add(history, arrivalRow(event, test, valid), 8);
        }
        photos.keySet().retainAll(valid);
        // The service returns the latest 60; a full page of today means there may be more.
        today.setText(people + (allToday && length >= 60 ? "+" : ""));
        lastArrival.setText(last == null ? "Ninguém entrou ainda." : "Última: " + (System.currentTimeMillis() - last.optLong("time") < DateUtils.MINUTE_IN_MILLIS ? "agora"
            : DateUtils.getRelativeTimeSpanString(last.optLong("time"), System.currentTimeMillis(), DateUtils.MINUTE_IN_MILLIS)));
        if (length == 0) Ui.add(history, Ui.text(this, "Quando alguém entrar na loja, aparece aqui.", 15, Ui.MUTED, false), 8);
    }

    private View arrivalRow(JSONObject event, boolean test, Set<String> valid) {
        long time = event.optLong("time"), expiresAt = time + VigiaApi.PHOTO_LIFETIME_MS;
        String id = event.optString("id");
        int people = Math.max(1, event.optInt("people", 1));
        String[] place = ArrivalVoice.place(event.optString("kind"));
        String name = place != null ? place[0] : test ? "Aviso de teste" : people == 1 ? "1 pessoa" : people + " pessoas";
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(56));
        row.setPadding(dp(16), dp(10), dp(16), dp(10));
        boolean photo = event.optBoolean("hasThumbnail") && expiresAt > System.currentTimeMillis();
        row.setBackground(photo ? Ui.ripple(this, Ui.CARD, 16) : Ui.round(this, Ui.CARD, 16));
        if (photo) {
            valid.add(id);
            ImageView image = new ImageView(this);
            image.setScaleType(ImageView.ScaleType.CENTER_CROP);
            image.setBackground(Ui.round(this, Ui.RAISED, 10));
            image.setClipToOutline(true);
            image.setTag(id);
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(dp(96), dp(58));
            params.rightMargin = dp(14);
            row.addView(image, params);
            loadPhoto(id, image);
            row.setContentDescription(name + ", " + DateFormat.getTimeInstance(DateFormat.SHORT).format(new Date(time)) + ". Ver foto.");
            row.setOnClickListener(view -> showArrivalPhoto(id, expiresAt));
        }
        TextView title = Ui.text(this, name, 16, test ? Ui.MUTED : Ui.INK, true);
        row.addView(title, new LinearLayout.LayoutParams(0, -2, 1));
        row.addView(Ui.text(this, DateFormat.getTimeInstance(DateFormat.SHORT).format(new Date(time)), 15, Ui.MUTED, false));
        return row;
    }

    private void loadPhoto(String id, ImageView image) {
        Bitmap ready = photos.get(id);
        if (ready != null) { image.setImageBitmap(ready); return; }
        String token = prefs.getString(AlertService.TOKEN, null);
        if (token == null || !loadingPhotos.add(id)) return;
        photoWorker.execute(() -> {
            Bitmap bitmap = VigiaApi.thumbnail(id, token);
            main.post(() -> {
                loadingPhotos.remove(id);
                if (bitmap == null || isDestroyed() || !token.equals(prefs.getString(AlertService.TOKEN, null))) return;
                photos.put(id, bitmap);
                ImageView current = history == null ? null : history.findViewWithTag(id);
                if (current != null) current.setImageBitmap(bitmap);
            });
        });
    }

    private void showArrivalPhoto(String id, long expiresAt) {
        String token = prefs.getString(AlertService.TOKEN, null);
        long remaining = expiresAt - System.currentTimeMillis();
        if (token == null || !resumed || remaining <= 0) {
            tell("A imagem desta passagem expirou.");
            return;
        }
        LinearLayout body = Ui.column(this);
        body.setPadding(dp(20), dp(12), dp(20), dp(12));
        TextView message = Ui.text(this, "Carregando imagem…", 14, Ui.MUTED, false);
        ImageView image = new ImageView(this);
        image.setAdjustViewBounds(true);
        image.setContentDescription("Imagem da câmera no momento da entrada");
        Ui.add(body, message, 0);
        Ui.add(body, image, 8);
        AlertDialog dialog = new AlertDialog.Builder(this)
            .setTitle("Foto da chegada").setView(body).setPositiveButton("Fechar", null).create();
        Runnable expire = () -> {
            image.setImageDrawable(null);
            message.setText("A imagem desta passagem expirou.");
            message.setVisibility(View.VISIBLE);
        };
        dialog.setOnDismissListener(ignored -> {
            main.removeCallbacks(expire);
            image.setImageDrawable(null);
            if (arrivalPhoto == dialog) arrivalPhoto = null;
        });
        arrivalPhoto = dialog;
        dialog.show();
        main.postDelayed(expire, remaining);
        photoWorker.execute(() -> {
            Bitmap bitmap = VigiaApi.thumbnail(id, token);
            main.post(() -> {
                if (!dialog.isShowing() || !token.equals(prefs.getString(AlertService.TOKEN, null))) return;
                if (System.currentTimeMillis() >= expiresAt) { expire.run(); return; }
                if (bitmap == null) { message.setText("A imagem está indisponível."); return; }
                image.setImageBitmap(bitmap);
                message.setVisibility(View.GONE);
            });
        });
    }

    private boolean enabled() { return prefs.getBoolean(AlertService.ENABLED, false); }
    private boolean permissionGranted() {
        return Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED;
    }

    private void updateAlertState() {
        boolean active = enabled() && permissionGranted();
        alertButton.setBackground(Ui.ripple(this, active ? Ui.RAISED : Ui.ACCENT, 12));
        alertButton.setText(active ? "Pausar avisos" : "Ativar avisos");
        alertStatus.setText(active ? "Ligados. O celular avisa mesmo com o app fechado." :
            "Desligados. Ative para saber das chegadas, do portão e se o Vigia parar, mesmo com o app fechado.");
    }

    private void toggleAlerts() {
        if (enabled() && permissionGranted()) {
            prefs.edit().putBoolean(AlertService.ENABLED, false).apply();
            stopService(new Intent(this, AlertService.class));
            updateAlertState();
        } else if (!permissionGranted() && Build.VERSION.SDK_INT >= 33) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, 10);
        } else { enableAlerts(); }
    }

    @Override public void onRequestPermissionsResult(int request, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(request, permissions, results);
        if (request != 10 || isDestroyed()) return;
        if (permissionGranted()) enableAlerts();
        else tell("Permita as notificações em Configurações de som para ativar os avisos.");
    }

    private void enableAlerts() {
        if (prefs.getString(AlertService.TOKEN, null) == null) return;
        prefs.edit().putBoolean(AlertService.ENABLED, true)
            .putLong(AlertService.CURSOR, System.currentTimeMillis()).apply();
        try {
            startForegroundService(new Intent(this, AlertService.class));
            tell("Para confirmar a entrega, use Enviar aviso de teste no Windows.");
        } catch (RuntimeException e) {
            prefs.edit().putBoolean(AlertService.ENABLED, false).apply();
            tell("O Android não conseguiu iniciar os avisos. Tente novamente com o app aberto.");
        }
        updateAlertState();
    }

    @Override public void updateChanged() {
        if (update == null || isDestroyed()) return;
        updateStatus.setText(updater.message);
        update.setEnabled(!updater.busy);
        update.setText(updater.busy ? "Baixando atualização…" : updater.ready
            ? (getPackageManager().canRequestPackageInstalls() ? "Instalar atualização" : "Permitir atualização")
            : updater.failed ? "Tentar atualização novamente" : "Verificar atualização");
        if (updater.ready && resumed && !updater.prompted && getPackageManager().canRequestPackageInstalls())
            installUpdate();
    }

    private void installUpdate() {
        if (!updater.ready || !resumed) return;
        try {
            if (!getPackageManager().canRequestPackageInstalls()) {
                waitingInstallPermission = true;
                updateStatus.setText("Permita atualizações do Vigia Local nesta tela do Android e volte ao app.");
                startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:"+getPackageName())));
                return;
            }
            updater.prompted = true;
            Intent install = new Intent(Intent.ACTION_VIEW)
                .setDataAndType(UpdateProvider.uri(this), "application/vnd.android.package-archive")
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            startActivity(install);
        } catch (RuntimeException e) {
            updateStatus.setText("Não foi possível abrir o instalador do Android. Toque em Instalar atualização para tentar novamente.");
        }
    }

    private String version() {
        try { return getPackageManager().getPackageInfo(getPackageName(), 0).versionName; }
        catch (PackageManager.NameNotFoundException e) { return ""; }
    }
    private int dp(int value) { return Ui.dp(this, value); }
}
