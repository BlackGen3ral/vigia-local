// One room per store. The shop computer keeps an outgoing connection here and sends pictures
// only while a phone is watching. Pictures pass through memory and are never stored.
const MAX_VIEWERS = 6;
const MAX_PHONES = 24;       // phones waiting for notices
const MAX_FRAME = 256 * 1024;
const WINDOW = 3;            // pictures on their way to a phone before new ones are skipped
const STALLED_MS = 12000;

export class LiveRoom {
  constructor(ctx) {
    this.ctx = ctx;
    this.flow = new Map();
  }

  host(except) { return this.ctx.getWebSockets("host").find(ws => ws !== except && ws.readyState === 1); }
  viewers(except) { return this.ctx.getWebSockets("viewer").filter(ws => ws !== except && ws.readyState === 1); }

  async fetch(request) {
    const url = new URL(request.url);
    if (url.pathname === "/notice") {
      for (const phone of this.ctx.getWebSockets("phone")) send(phone, "novo");
      return new Response(null, { status: 204 });
    }
    if (url.pathname === "/notices") {
      if (this.ctx.getWebSockets("phone").filter(ws => ws.readyState === 1).length >= MAX_PHONES)
        return Response.json({ error: "Muitos celulares conectados." }, { status: 429 });
      const { 0: phone, 1: waiting } = new WebSocketPair();
      this.ctx.acceptWebSocket(waiting, ["phone"]);
      return new Response(null, { status: 101, webSocket: phone });
    }
    const role = url.pathname === "/host" ? "host" : "viewer";
    if (role === "viewer" && this.viewers().length >= MAX_VIEWERS)
      return Response.json({ error: "Muitos celulares assistindo agora." }, { status: 429 });
    const { 0: client, 1: server } = new WebSocketPair();
    if (role === "host") {
      for (const old of this.ctx.getWebSockets("host")) close(old, 4000, "substituido");
      server.serializeAttachment({ cameras: [] });
    } else {
      server.serializeAttachment({ camera: Number(url.searchParams.get("camera")) || 0 });
    }
    this.ctx.acceptWebSocket(server, [role]);
    if (role === "viewer") {
      this.settle(server);
      this.sendState(server);
    }
    this.sendWatch();
    return new Response(null, { status: 101, webSocket: client });
  }

  webSocketMessage(ws, message) {
    if (this.ctx.getTags(ws).includes("phone")) return;
    if (this.ctx.getTags(ws).includes("host")) return this.fromHost(ws, message);
    if (message === "ok") {
      const flow = this.flowOf(ws);
      flow.pending = Math.max(0, flow.pending - 1);
      flow.seen = Date.now();
      return;
    }
    const data = parse(message);
    if (!Number.isInteger(data?.camera)) return;
    ws.serializeAttachment({ camera: data.camera });
    this.settle(ws);
    this.sendState(ws);
    this.sendWatch();
  }

  fromHost(ws, message) {
    if (typeof message === "string") {
      const cameras = parse(message)?.cameras;
      if (!Array.isArray(cameras)) return;
      ws.serializeAttachment({ cameras: cameras.slice(0, 8)
        .filter(item => Number.isInteger(item?.id) && item.id > 0 && item.id < 65 && typeof item.name === "string")
        .map(item => ({ id: item.id, name: item.name.slice(0, 40) })) });
      for (const viewer of this.viewers()) {
        this.settle(viewer);
        this.sendState(viewer);
      }
      this.sendWatch();
      return;
    }
    if (message.byteLength < 2 || message.byteLength > MAX_FRAME) return;
    send(ws, "ok");
    const camera = new Uint8Array(message, 0, 1)[0];
    const now = Date.now();
    for (const viewer of this.viewers()) {
      if (viewer.deserializeAttachment()?.camera !== camera) continue;
      const flow = this.flowOf(viewer);
      if (flow.pending >= WINDOW) {
        if (now - flow.seen > STALLED_MS) {
          close(viewer, 4008, "sem resposta");
          this.sendWatch(viewer);
        }
        continue;
      }
      if (flow.pending === 0) flow.seen = now;
      flow.pending++;
      send(viewer, message);
    }
  }

  webSocketClose(ws) { this.left(ws); }
  webSocketError(ws) { this.left(ws); }

  left(ws) {
    this.flow.delete(ws);
    close(ws, 1000, "");
    if (this.ctx.getTags(ws).includes("phone")) return;
    if (this.ctx.getTags(ws).includes("host")) {
      if (!this.host(ws)) for (const viewer of this.viewers()) this.sendState(viewer, ws);
    } else this.sendWatch(ws);
  }

  flowOf(ws) {
    if (!this.flow.has(ws)) this.flow.set(ws, { pending: 0, seen: Date.now() });
    return this.flow.get(ws);
  }

  // A phone can only watch what the shop computer shares.
  settle(viewer) {
    const cameras = this.host()?.deserializeAttachment()?.cameras ?? [];
    const { camera } = viewer.deserializeAttachment();
    if (cameras.length && !cameras.some(item => item.id === camera)) viewer.serializeAttachment({ camera: cameras[0].id });
  }

  sendState(viewer, leaving) {
    const host = this.host(leaving);
    send(viewer, JSON.stringify({ online: Boolean(host), cameras: host?.deserializeAttachment()?.cameras ?? [],
      camera: viewer.deserializeAttachment().camera }));
  }

  sendWatch(leaving) {
    const host = this.host();
    if (!host) return;
    const shared = new Set((host.deserializeAttachment()?.cameras ?? []).map(item => item.id));
    const viewers = this.viewers(leaving);
    const watch = [...new Set(viewers.map(ws => ws.deserializeAttachment()?.camera))].filter(id => shared.has(id)).sort((a, b) => a - b);
    send(host, JSON.stringify({ watch, viewers: viewers.length }));
  }
}

function parse(text) {
  if (typeof text !== "string" || text.length > 4096) return null;
  try { return JSON.parse(text); } catch { return null; }
}
function send(ws, data) { try { ws.send(data); } catch { /* the close event cleans up */ } }
function close(ws, code, reason) { try { ws.close(code, reason); } catch { /* already closed */ } }
