package br.com.artho.vigialocal;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Bitmap;
import android.os.*;
import android.view.*;
import android.widget.*;

/** The live picture with its state, play and full-screen controls. */
final class LiveStage extends FrameLayout {
    private final ImageView picture;
    private final LinearLayout center, chip;
    private final TextView title, detail, chipText;
    private final View dot;
    private final ImageButton expand;
    private final Button play;
    private boolean full;

    LiveStage(Context context, Runnable start, Runnable toggleFull) {
        super(context);
        setBackground(Ui.round(context, 0xff08090b, 18));
        setClipToOutline(true);
        picture = new ImageView(context);
        picture.setScaleType(ImageView.ScaleType.FIT_CENTER);
        addView(picture, new LayoutParams(-1, -1));

        center = Ui.column(context);
        center.setGravity(Gravity.CENTER);
        center.setPadding(Ui.dp(context, 28), 0, Ui.dp(context, 28), 0);
        title = Ui.text(context, "", 17, Ui.INK, true);
        title.setGravity(Gravity.CENTER);
        detail = Ui.text(context, "", 14, 0xffc9cdd6, false);
        detail.setGravity(Gravity.CENTER);
        play = Ui.button(context, "Assistir ao vivo", true);
        android.graphics.drawable.Drawable triangle = context.getDrawable(R.drawable.ic_play);
        triangle.setBounds(0, 0, Ui.dp(context, 20), Ui.dp(context, 20));
        play.setCompoundDrawablesRelative(triangle, null, null, null);
        play.setCompoundDrawablePadding(Ui.dp(context, 6));
        play.setOnClickListener(view -> start.run());
        center.addView(play, new LinearLayout.LayoutParams(-2, Ui.dp(context, 48)));
        Ui.add(center, title, 0);
        Ui.add(center, detail, 6);
        addView(center, new LayoutParams(-1, -1));

        chip = new LinearLayout(context);
        chip.setGravity(Gravity.CENTER_VERTICAL);
        chip.setBackground(Ui.round(context, 0xd91a1c21, 10));
        chip.setPadding(Ui.dp(context, 11), 0, Ui.dp(context, 11), 0);
        dot = new View(context);
        dot.setBackground(Ui.round(context, Ui.LIVE, 4));
        chip.addView(dot, new LinearLayout.LayoutParams(Ui.dp(context, 8), Ui.dp(context, 8)));
        chipText = Ui.text(context, "Ao vivo", 13, Ui.INK, true);
        chipText.setPadding(Ui.dp(context, 7), 0, 0, 0);
        chip.addView(chipText);
        LayoutParams corner = new LayoutParams(-2, Ui.dp(context, 32), Gravity.TOP | Gravity.START);
        corner.setMargins(Ui.dp(context, 12), Ui.dp(context, 12), 0, 0);
        addView(chip, corner);

        expand = new ImageButton(context);
        expand.setBackground(Ui.ripple(context, 0xd91a1c21, 12));
        expand.setImageTintList(ColorStateList.valueOf(Ui.INK));
        expand.setOnClickListener(view -> toggleFull.run());
        LayoutParams end = new LayoutParams(Ui.dp(context, 48), Ui.dp(context, 48), Gravity.BOTTOM | Gravity.END);
        end.setMargins(0, 0, Ui.dp(context, 8), Ui.dp(context, 8));
        addView(expand, end);
        setFull(false);
        message("", "", false);
    }

    void show(Bitmap image) {
        picture.setImageBitmap(image);
        center.setVisibility(GONE);
        chip.setVisibility(VISIBLE);
        expand.setVisibility(VISIBLE);
    }

    /** Replaces the picture, so an old image is never mistaken for a live one. */
    void message(String heading, String text, boolean canPlay) {
        picture.setImageDrawable(null);
        chip.setVisibility(GONE);
        expand.setVisibility(full ? VISIBLE : GONE);
        center.setVisibility(VISIBLE);
        play.setVisibility(canPlay ? VISIBLE : GONE);
        title.setVisibility(heading.isEmpty() ? GONE : VISIBLE);
        title.setText(heading);
        detail.setVisibility(text.isEmpty() ? GONE : VISIBLE);
        detail.setText(text);
    }

    void name(String camera) { picture.setContentDescription("Imagem ao vivo: " + camera); }

    void setFull(boolean value) {
        full = value;
        expand.setImageResource(full ? R.drawable.ic_shrink : R.drawable.ic_expand);
        expand.setContentDescription(full ? "Sair da tela cheia" : "Ver em tela cheia");
        setBackground(Ui.round(getContext(), 0xff08090b, full ? 0 : 18));
        requestLayout();
    }

    @Override protected void onMeasure(int width, int height) {
        if (!full) height = MeasureSpec.makeMeasureSpec(Math.max(Ui.dp(getContext(), 190), MeasureSpec.getSize(width) * 9 / 16), MeasureSpec.EXACTLY);
        super.onMeasure(width, height);
    }
}
