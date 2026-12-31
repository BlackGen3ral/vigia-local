#!/usr/bin/env bash
# Compiles the Android app without Gradle, for a quick local check and for installing a test copy
# beside the real app. Releases are still built and signed by the workflow.
# Usage: JDK=<jdk 17> BUILD_TOOLS=<build-tools 35> PLATFORM=<android-35> scripts/check-android.sh [output folder]
# With LOCAL_PORT=<port> the test copy talks only to a service on this computer (adb reverse tcp:<port> tcp:<port>).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && (pwd -W 2>/dev/null || pwd))"
out="${1:-$root/android/build/check}"
version="$(sed -n "s/.*orElse('\(.*\)').*/\1/p" "$root/android/build.gradle")"
rm -rf "$out/work"; mkdir -p "$out/work/classes" "$out/work/gen" "$out/work/dex"
main="$root/android/src/main"
sources="$main/java"; cleartext=""
if [ -n "${LOCAL_PORT:-}" ]; then
  cp -r "$main/java" "$out/work/java"; sources="$out/work/java"; cleartext='s/usesCleartextTraffic="false"/usesCleartextTraffic="true"/'
  sed -i -e "s|https://vigia-local.pages.dev|http://127.0.0.1:$LOCAL_PORT|" -e "s|wss://vigia-local[a-z.]*|ws://127.0.0.1:$LOCAL_PORT|" "$sources/br/com/artho/vigialocal/VigiaApi.java"
fi
voice=(); [ -d "$root/voice" ] && voice=(-A "$root/voice")
sed -e 's/<manifest /<manifest package="br.com.artho.vigialocal" /' -e 's/vigialocal\.updates/vigialocal.teste.updates/' \
  -e 's/android:label="Vigia Local"/android:label="Vigia Teste"/' -e "$cleartext" -e 's/android:name="\./android:name="br.com.artho.vigialocal./' "$main/AndroidManifest.xml" > "$out/work/AndroidManifest.xml"
"$BUILD_TOOLS/aapt2" compile --dir "$main/res" -o "$out/work/res.zip"
"$BUILD_TOOLS/aapt2" link -o "$out/work/base.apk" -I "$PLATFORM/android.jar" --manifest "$out/work/AndroidManifest.xml" --java "$out/work/gen" \
  --min-sdk-version 26 --target-sdk-version 35 --version-code 1 --version-name "$version" "${voice[@]}" "$out/work/res.zip" --auto-add-overlay --rename-manifest-package br.com.artho.vigialocal.teste --rename-resources-package br.com.artho.vigialocal.teste
"$JDK/bin/javac" -Xlint:all,-options,-serial,-deprecation -encoding UTF-8 --release 17 -cp "$PLATFORM/android.jar" -d "$out/work/classes" \
  $(find "$sources" "$out/work/gen" -name '*.java')
"$JDK/bin/java" -cp "$BUILD_TOOLS/lib/d8.jar" com.android.tools.r8.D8 --min-api 26 --lib "$PLATFORM/android.jar" --output "$out/work/dex" $(find "$out/work/classes" -name '*.class')
echo "Android $version compilado: $(du -k "$out/work/dex/classes.dex" | cut -f1) KB de código."

# A disposable key: this copy can never replace or update the real app.
key="$out/teste.p12"
[ -f "$key" ] || "$JDK/bin/keytool" -genkeypair -keystore "$key" -storetype PKCS12 -storepass vigia-teste -alias teste -keyalg RSA -keysize 2048 -validity 365 -dname CN=VigiaTeste 2>/dev/null
"$JDK/bin/jar" uf "$out/work/base.apk" -C "$out/work/dex" classes.dex
"$BUILD_TOOLS/zipalign" -f 4 "$out/work/base.apk" "$out/work/aligned.apk"
"$JDK/bin/java" -jar "$BUILD_TOOLS/lib/apksigner.jar" sign --ks "$key" --ks-pass pass:vigia-teste --out "$out/Vigia-Teste-$version.apk" "$out/work/aligned.apk"
"$JDK/bin/java" -jar "$BUILD_TOOLS/lib/apksigner.jar" verify --min-sdk-version 26 "$out/Vigia-Teste-$version.apk"
echo "$out/Vigia-Teste-$version.apk"
