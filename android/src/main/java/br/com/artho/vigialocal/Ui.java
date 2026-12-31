package br.com.artho.vigialocal;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.graphics.drawable.*;
import android.view.*;
import android.widget.*;

/** Colors and building blocks shared by the screens. */
final class Ui {
    static final int BASE = 0xff101114, CARD = 0xff1a1c21, RAISED = 0xff272a31, INK = 0xfff4f5f7, MUTED = 0xffa0a6b2;
    static final int ACCENT = 0xff2f6fed, SOFT = 0xff5b95ff, LIVE = 0xff3dd68c;
    private static final Typeface MEDIUM = Typeface.create("sans-serif-medium", Typeface.NORMAL);

    static int dp(Context context, int value) { return Math.round(context.getResources().getDisplayMetrics().density * value); }

    static LinearLayout column(Context context) {
        LinearLayout layout = new LinearLayout(context);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    static LinearLayout card(Context context) {
        LinearLayout card = column(context);
        card.setPadding(dp(context, 18), dp(context, 16), dp(context, 18), dp(context, 18));
        card.setBackground(round(context, CARD, 18));
        return card;
    }

    static void add(LinearLayout parent, View child, int margin) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-1, -2);
        params.topMargin = dp(parent.getContext(), margin);
        parent.addView(child, params);
    }

    static TextView text(Context context, String value, int size, int color, boolean strong) {
        TextView view = new TextView(context);
        view.setText(value);
        view.setTextSize(size);
        view.setTextColor(color);
        if (strong) view.setTypeface(MEDIUM);
        if (size <= 15) view.setLineSpacing(0, 1.12f);
        return view;
    }

    static Button button(Context context, String value, boolean primary) {
        Button button = new Button(context);
        button.setAllCaps(false);
        button.setText(value);
        button.setTextSize(15);
        button.setTypeface(MEDIUM);
        button.setTextColor(new ColorStateList(new int[][]{{-android.R.attr.state_enabled}, {}}, new int[]{0x80f4f5f7, INK}));
        button.setBackground(ripple(context, primary ? ACCENT : RAISED, 12));
        button.setStateListAnimator(null);
        button.setMinHeight(dp(context, 48));
        button.setMinimumHeight(dp(context, 48));
        button.setPadding(dp(context, 18), 0, dp(context, 18), 0);
        return button;
    }

    static GradientDrawable round(Context context, int color, int radius) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(color);
        shape.setCornerRadius(dp(context, radius));
        return shape;
    }

    static Drawable ripple(Context context, int color, int radius) {
        return new RippleDrawable(ColorStateList.valueOf(0x33ffffff), round(context, color, radius), round(context, 0xffffffff, radius));
    }

    private Ui() {}
}
