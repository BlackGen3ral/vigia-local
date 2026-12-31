self.addEventListener("install", event => event.waitUntil(self.skipWaiting()));
self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));
self.addEventListener("push", event => {
  const alert = event.data?.json();
  if (!alert) return;
  const test = alert.kind === "test";
  const place = { gate: ["Portão da garagem aberto", "O portão da garagem está aberto."],
    pool: ["Pessoa na piscina", "Tem uma pessoa na piscina."],
    outside: ["Pessoa na área externa", "Tem uma pessoa na área externa."],
    offline: ["O Vigia parou", "O computador desligou, ficou sem internet ou o Vigia foi fechado."],
    online: ["O Vigia voltou", "O computador está vigiando de novo."],
    camera: ["Câmera da entrada parou", "O Vigia está sem imagem da entrada."],
    camera2: ["Câmera da garagem parou", "O Vigia está sem imagem da garagem."],
    camera3: ["Câmera da piscina parou", "O Vigia está sem imagem da piscina."],
    camera4: ["Câmera da área externa parou", "O Vigia está sem imagem da área externa."] }[alert.kind];
  const danger = ["gate", "pool", "outside"].includes(alert.kind);
  const people = alert.people ?? 1;
  const thumbnail = typeof alert.thumbnail === "string" && /^[a-f0-9]{32}$/.test(alert.thumbnail)
    ? alert.thumbnail : null;
  event.waitUntil(self.registration.showNotification(place ? place[0] : test ? "Teste do Vigia Local" : "Entrada registrada", {
    body: place ? place[1] : test ? "Os avisos chegaram a este aparelho." : people === 1 ? "Uma pessoa chegou." : `${people} pessoas chegaram.`,
    icon: "/icon-192.png", tag: place ? "vigia-" + alert.kind : test ? "vigia-test" : "vigia-arrival", renotify: true,
    silent: false, vibrate: danger ? [500, 150, 500, 150, 500] : [180, 90, 180],
    ...(thumbnail ? { image: "/api/thumbnail/" + thumbnail } : {}),
    data: { url: thumbnail ? "/?app#photo=" + thumbnail : "/?app" }
  }));
});
self.addEventListener("notificationclick", event => {
  event.notification.close();
  event.waitUntil(self.clients.openWindow(event.notification.data.url));
});
