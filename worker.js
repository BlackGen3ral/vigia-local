import { buildPushPayload } from "@block65/webcrypto-web-push";
export { LiveRoom } from "./live.js";
export { StoreAccess } from "./access.js";

const encoder = new TextEncoder();
const tokenPattern = /^[a-f0-9]{64}$/;
// Notices about the building. They never count as people entering.
const alertKinds = ["gate", "pool", "outside"];
// The shop computer reports a camera without picture; "offline" and "online" come from this service.
const cameraKinds = ["camera", "camera2", "camera3", "camera4"];
const OFFLINE_MS = 180_000;
const json = (data, status = 200) => Response.json(data, { status, headers: { "Cache-Control": "no-store" } });
const error = (message, status) => json({ error: message }, status);

async function androidUpdate(request, env) {
  const url = new URL(request.url);
  const apk = url.pathname.match(/^\/api\/android\/apk\/(latest|v[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3})$/);
  if (request.method !== "GET" || (!apk && url.pathname !== "/api/android/update")) return null;
  const manifest = await env.ASSETS.fetch(new Request(new URL("/android-update.json", url)));
  if (!manifest.ok) throw new Error("Update manifest unavailable");
  const release = await body(manifest, 4096);
  if (!/^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}$/.test(release.version ?? "") ||
      !/^[a-f0-9]{64}$/.test(release.sha256 ?? "") || !Number.isSafeInteger(release.size) ||
      release.size <= 0 || release.size > 24*1024*1024) throw new Error("Invalid APK manifest");
  if (!apk) return json({ ...release, url: url.origin + "/api/android/apk/v" + release.version });
  if (apk[1] !== "latest" && apk[1] !== "v" + release.version) return error("Versão substituída. Verifique a atualização novamente.", 409);
  const download = await env.ASSETS.fetch(new Request(new URL("/android-update/VigiaLocal-Android.apk", url)));
  if (!download.ok || !download.body) throw new Error("APK unavailable");
  return new Response(download.body, { headers: {
    "Content-Type": "application/vnd.android.package-archive",
    "Content-Disposition": `attachment; filename="VigiaLocal-Android-${release.version}.apk"`,
    "Content-Length": String(release.size), "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff"
  } });
}

async function hash(value) {
  return Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", encoder.encode(value))),
    byte => byte.toString(16).padStart(2, "0")).join("");
}

async function sign(text, env) {
  const key = await crypto.subtle.importKey("raw", encoder.encode(env.ENROLL_KEY),
    { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const signature = await crypto.subtle.sign("HMAC", key, encoder.encode(text));
  return Array.from(new Uint8Array(signature), byte => byte.toString(16).padStart(2, "0")).join("");
}

const viewerSignature = (store, env) => sign("vigia-viewer-v1:" + store, env);

// Phones often capitalize the first letter, so capitals make no difference.
async function readPassword(request, env) {
  let data;
  try { data = await body(request); } catch { return null; }
  const password = typeof data?.password === "string" ? data.password.trim().normalize("NFC").toLowerCase() : "";
  return password.length >= 6 && password.length <= 64 ? sign("vigia-password-v1:" + password, env) : null;
}

async function access(env, data) {
  const gate = env.ACCESS.get(env.ACCESS.idFromName("stores"));
  return (await gate.fetch("https://access/", { method: "POST", body: JSON.stringify(data) })).json();
}

async function login(request, env) {
  const password = await readPassword(request, env);
  if (!password) return error("Digite a senha da loja, com 6 letras ou números ou mais.", 400);
  const from = await sign("vigia-address-v1:" + (request.headers.get("CF-Connecting-IP") ?? ""), env);
  const { store, blocked } = await access(env, { password, from });
  if (blocked) return error("Muitas tentativas. Aguarde alguns minutos e tente de novo.", 429);
  if (!store) return error("Senha incorreta.", 401);
  return json({ token: "v1." + store + "." + await viewerSignature(store, env) });
}

async function setPassword(request, store, env) {
  const password = await readPassword(request, env);
  if (!password) return error("Use de 6 a 64 letras ou números.", 400);
  return (await access(env, { store, password })).taken ? error("Escolha outra senha.", 409) : json({ ok: true });
}

function sameSecret(a, b) {
  if (!tokenPattern.test(a ?? "") || !tokenPattern.test(b ?? "")) return false;
  let difference = 0;
  for (let i = 0; i < 64; i++) difference |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return difference === 0;
}

async function body(request, maxBytes = 4096) {
  if (!request.headers.get("Content-Type")?.startsWith("application/json")) throw new Error("JSON esperado.");
  const reader = request.body.getReader();
  const decoder = new TextDecoder();
  let length = 0;
  let contents = "";
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) return JSON.parse(contents + decoder.decode());
      length += value.length;
      if (length > maxBytes) throw new Error("Dados muito grandes.");
      contents += decoder.decode(value, { stream: true });
    }
  } finally {
    await reader.cancel().catch(() => {});
  }
}

function validEndpoint(endpoint) {
  try {
    const url = new URL(endpoint);
    return url.protocol === "https:" && !url.port && !url.username && !url.password &&
      /^(fcm\.googleapis\.com|android\.googleapis\.com|updates\.push\.services\.mozilla\.com|web\.push\.apple\.com|[a-z0-9.-]+\.notify\.windows\.com)$/.test(url.hostname);
  } catch {
    return false;
  }
}

function validSubscription(value) {
  return value && typeof value.endpoint === "string" && value.endpoint.length <= 1000 && validEndpoint(value.endpoint) &&
    /^[A-Za-z0-9_-]{87}$/.test(value.keys?.p256dh ?? "") && /^[A-Za-z0-9_-]{22}$/.test(value.keys?.auth ?? "");
}

async function notify(env, store, event, jpeg) {
  const { results } = await env.DB.prepare("SELECT payload FROM subscriptions WHERE store = ? LIMIT 24").bind(store).all();
  if (jpeg) {
    try { event.thumbnail = await saveThumbnail(env, jpeg, store, event.id, Date.now()); }
    catch { console.warn(JSON.stringify({ event: "thumbnail_unavailable" })); }
  }
  // Phones keep a quiet connection and look for the notice as soon as they are told.
  try { await env.LIVE.get(env.LIVE.idFromName(store)).fetch("https://live/notice"); }
  catch { console.warn(JSON.stringify({ event: "notice_unavailable" })); }
  const deliveries = await Promise.allSettled(results.map(async ({ payload }) => {
    const subscription = JSON.parse(payload);
    const options = await buildPushPayload({ data: JSON.stringify(event), options: { ttl: 120 } }, subscription,
      { subject: "https://github.com/BlackGen3ral/vigia-local", publicKey: env.VAPID_PUBLIC, privateKey: env.VAPID_PRIVATE });
    const response = await fetch(subscription.endpoint, { ...options, redirect: "error", signal: AbortSignal.timeout(8000) });
    if (response.status === 404 || response.status === 410)
      await env.DB.prepare("DELETE FROM subscriptions WHERE store = ? AND endpoint = ?").bind(store, subscription.endpoint).run();
    return response.status;
  }));
  const accepted = deliveries.filter(item => item.status === "fulfilled" && item.value >= 200 && item.value < 300).length;
  const rejected = deliveries.length - accepted;
  if (rejected) console.warn(JSON.stringify({ event: "push_rejected", rejected, accepted }));
  return { subscribed: results.length, accepted };
}

async function saveThumbnail(env, jpeg, store, eventId, now) {
  // Base64 of a JPEG, up to 24 KiB decoded.
  if (typeof jpeg !== "string" || jpeg.length > 32768 || jpeg.length % 4 !== 0 ||
      !/^\/9j\/[A-Za-z0-9+/]*={0,2}$/.test(jpeg)) return null;
  const token = crypto.randomUUID().replaceAll("-", "");
  await env.DB.prepare("INSERT INTO event_thumbnails(token,jpeg,expires_at,store,event_id) VALUES(?,?,?,?,?)")
    .bind(token, jpeg, now + 600000, store, eventId).run();
  return token;
}

// Inserts a notice about the shop computer itself when the condition still holds, so repeated runs send it once.
async function reportState(env, store, kind, condition, ...values) {
  const id = crypto.randomUUID();
  const { results } = await env.DB.prepare(
    `INSERT INTO events(id,store,time,kind,people,notified) SELECT ?,s.id,?,?,1,1 FROM stores s WHERE s.id=? AND ${condition} RETURNING id`
  ).bind(id, Date.now(), kind, store, ...values).all();
  if (results.length) await notify(env, store, { id, kind, people: 1 });
}

// One notice per stop. A camera notice already explains the silence, and a store unused for an hour is left alone.
const stopped = `s.last_seen BETWEEN ? AND ? AND NOT EXISTS(
  SELECT 1 FROM events e WHERE e.store=s.id AND e.time>s.last_seen AND e.kind IN ('offline','camera'))`;
async function findStopped(env) {
  const now = Date.now(), limits = [now - 3_600_000, now - OFFLINE_MS];
  const { results } = await env.DB.prepare(`SELECT s.id FROM stores s WHERE ${stopped} LIMIT 100`).bind(...limits).all();
  await Promise.allSettled(results.map(({ id }) => reportState(env, id, "offline", stopped, ...limits)));
}

async function api(request, env, ctx) {
  const path = new URL(request.url).pathname;
  const method = request.method;
  const update = await androidUpdate(request, env);
  if (update) return update;
  if (path === "/api/push-key" && method === "GET") return json({ key: env.VAPID_PUBLIC });
  const preview = method === "GET" && path.match(/^\/api\/thumbnail\/([a-f0-9]{32})$/);
  if (preview) {
    const image = await env.DB.prepare("SELECT jpeg FROM event_thumbnails WHERE token=? AND expires_at>?")
      .bind(preview[1], Date.now()).first();
    if (!image) return error("Imagem indisponível.", 404);
    return new Response(Uint8Array.from(atob(image.jpeg), character => character.charCodeAt(0)), {
      headers: { "Content-Type": "image/jpeg", "Cache-Control": "private, no-store", "X-Content-Type-Options": "nosniff" }
    });
  }
  if (path === "/api/login" && method === "POST") return login(request, env);
  if (path === "/api/invite/redeem" || path === "/api/invite") return error("O convite foi trocado pela senha da loja. Atualize o Vigia.", 410);
  const token = request.headers.get("Authorization")?.match(/^Bearer ([a-z0-9.]{64,132})$/)?.[1];
  if (!token) return error("Código de acesso necessário.", 401);
  const writer = method === "POST" && ["/api/activate", "/api/events", "/api/heartbeat", "/api/password"].includes(path) ||
    method === "GET" && path === "/api/live/host";
  let store;
  if (tokenPattern.test(token)) {
    const reader = writer ? await hash("read:" + token) : token;
    store = await hash("store:" + reader);
  } else {
    const viewer = !writer && token.match(/^v1\.([a-f0-9]{64})\.([a-f0-9]{64})$/);
    if (!viewer || !sameSecret(viewer[2], await viewerSignature(viewer[1], env)))
      return error("Código de acesso inválido.", 401);
    store = viewer[1];
  }
  if (writer && path === "/api/activate") {
    if (!sameSecret(request.headers.get("X-Vigia-Enrollment"), env.ENROLL_KEY)) return error("Chave de instalação inválida.", 403);
    await env.DB.prepare("INSERT OR IGNORE INTO stores(id) VALUES(?)").bind(store).run();
    return json({ ok: true });
  }
  const record = await env.DB.prepare("SELECT last_seen,total_entries,counting_since FROM stores WHERE id = ?").bind(store).first();
  if (!record) return error("Esta loja ainda não foi vinculada.", 404);
  const now = Date.now();
  if (writer && path === "/api/password") return setPassword(request, store, env);
  if (method === "GET" && ["/api/live/host", "/api/live/watch", "/api/live/notices"].includes(path)) {
    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") return error("Conexão ao vivo esperada.", 426);
    const camera = Number(new URL(request.url).searchParams.get("camera")) || 0;
    const room = env.LIVE.get(env.LIVE.idFromName(store));
    return room.fetch(new Request(`https://live${writer ? "/host" : path.endsWith("/notices") ? "/notices" : "/watch?camera=" + camera}`, request));
  }
  if (writer && path === "/api/heartbeat") {
    if (now - record.last_seen >= 15_000)
      await env.DB.prepare("UPDATE stores SET last_seen = ? WHERE id = ?").bind(now, store).run();
    if (now - record.last_seen >= 60_000)
      ctx.waitUntil(reportState(env, store, "online", "(SELECT kind FROM events WHERE store=s.id AND kind IN ('offline','camera','online') ORDER BY time DESC LIMIT 1) IN ('offline','camera')"));
    return json({ ok: true });
  }
  if (writer && path === "/api/events") {
    let event;
    try { event = await body(request, 35 * 1024); } catch { return error("Evento inválido.", 400); }
    if (!event || !/^[a-f0-9-]{36}$/.test(event.id ?? "") || !["arrival", "test", ...alertKinds, ...cameraKinds].includes(event.kind))
      return error("Evento inválido.", 400);
    const people = event.kind === "arrival" ? (event.people ?? 1) : 1;
    if (!Number.isSafeInteger(people) || people < 1 || people > 1000) return error("Contagem inválida.", 400);
    // The INSERT and its trigger atomically reserve the notice slot and count the entry.
    // UUID deduplication prevents retries from counting or notifying twice.
    const inserted = await env.DB.prepare(
      `INSERT OR IGNORE INTO events(id,store,time,kind,people,notified)
       SELECT ?,?,?,?,?, CASE WHEN ?='arrival'
         THEN CASE WHEN last_arrival_notice <= ? THEN 1 ELSE 0 END
         ELSE 1 END FROM stores WHERE id=?
       AND (?<>'test' OR NOT EXISTS(SELECT 1 FROM events WHERE store=? AND kind='test' AND time>?))
       RETURNING notified`
    ).bind(event.id, store, now, event.kind, people, event.kind, now - 20000, store,
      event.kind, store, now - 3500).all();
    const accepted = inserted.results.length > 0;
    const shouldNotify = accepted && Boolean(inserted.results[0].notified);
    let push;
    if (accepted) {
      const alert = { id: event.id, kind: event.kind, people };
      if (event.kind === "test") push = await notify(env, store, alert);
      else if (shouldNotify) ctx.waitUntil(notify(env, store, alert, event.jpeg));
      else if (event.jpeg) ctx.waitUntil(saveThumbnail(env, event.jpeg, store, event.id, now));
      ctx.waitUntil(env.DB.prepare("DELETE FROM events WHERE store=? AND (time < ? OR id IN (SELECT id FROM events WHERE store=? ORDER BY time DESC LIMIT -1 OFFSET 200))")
        .bind(store, now - 14 * 86400000, store).run());
    }
    return json({ ok: true, accepted, notified: shouldNotify, push });
  }
  if (method === "GET" && path === "/api/events") {
    const query = new URL(request.url).searchParams;
    const cursor = Number(query.get("after"));
    // Older apps would show any unknown notice as someone entering, so they do not receive these.
    const known = query.get("alerts") === "2" ? null : ["arrival", "test", ...(query.get("alerts") === "1" ? alertKinds : [])];
    const kinds = known ? ` AND e.kind IN (${known.map(kind => `'${kind}'`)})` : "";
    const after = Number.isSafeInteger(cursor) && cursor > 0 ? cursor : 0;
    const { results } = await env.DB.prepare(
      `SELECT e.id,e.time,e.kind,e.people,e.notified,t.token IS NOT NULL AS hasThumbnail FROM events e LEFT JOIN event_thumbnails t ON e.store=t.store AND e.id=t.event_id AND t.expires_at>? WHERE e.store=? AND e.time>?${kinds} ORDER BY e.time DESC LIMIT 60`
    ).bind(now, store, Math.max(after, now - 14 * 86400000)).all();
    const events = results.map(event => ({ ...event, hasThumbnail: Boolean(event.hasThumbnail), notified: Boolean(event.notified) }));
    return json({ events, totalEntries: record.total_entries, countingSince: record.counting_since, noticeIntervalSeconds: 20, lastSeen: record.last_seen, online: now - record.last_seen < 95000 });
  }
  const mobilePhoto = method === "GET" && path.match(/^\/api\/event-thumbnail\/([a-f0-9-]{36})$/);
  if (mobilePhoto) {
    const photo = await env.DB.prepare("SELECT jpeg FROM event_thumbnails WHERE store=? AND event_id=? AND expires_at>?")
      .bind(store, mobilePhoto[1], now).first();
    if (!photo) return error("Imagem indisponível.", 404);
    return new Response(Uint8Array.from(atob(photo.jpeg), character => character.charCodeAt(0)), {
      headers: { "Content-Type": "image/jpeg", "Cache-Control": "private, no-store", "X-Content-Type-Options": "nosniff" }
    });
  }
  if (path === "/api/subscription" && ["POST", "DELETE"].includes(method)) {
    let data;
    try { data = await body(request); } catch { return error("Notificações inválidas.", 400); }
    if (method === "DELETE") {
      await env.DB.prepare("DELETE FROM subscriptions WHERE store=? AND endpoint=?").bind(store, String(data?.endpoint ?? "")).run();
      return json({ ok: true });
    }
    if (!validSubscription(data)) return error("Navegador de notificações incompatível.", 400);
    const saved = await env.DB.prepare(
      "INSERT INTO subscriptions(store,endpoint,payload) SELECT ?,?,? WHERE EXISTS(SELECT 1 FROM subscriptions WHERE store=? AND endpoint=?) OR (SELECT COUNT(*) FROM subscriptions WHERE store=?) < 24 ON CONFLICT(store,endpoint) DO UPDATE SET payload=excluded.payload"
    ).bind(store, data.endpoint, JSON.stringify(data), store, data.endpoint, store).run();
    return saved.meta.changes ? json({ ok: true }) : error("Limite de aparelhos da loja atingido.", 409);
  }
  return error("Recurso indisponível.", 404);
}

export default {
  async scheduled(_event, env) {
    await findStopped(env);
    await env.DB.prepare("DELETE FROM event_thumbnails WHERE expires_at <= ?").bind(Date.now()).run();
  },
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    if (!url.pathname.startsWith("/api/")) {
      if (url.hostname === "vigia-local.arthurgabrielfera.workers.dev" &&
          url.pathname === "/" && !url.searchParams.has("app") && request.method === "GET") {
        return Response.redirect("https://vigia-local.pages.dev/" + url.search, 302);
      }
      return env.ASSETS.fetch(request);
    }
    try { return await api(request, env, ctx); }
    catch {
      console.error(JSON.stringify({ event: "api_error" }));
      return error("Serviço temporariamente indisponível.", 503);
    }
  }
};
