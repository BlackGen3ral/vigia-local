const minute = 60_000;
const limits = [{ name: "phone", most: 8, time: 15 * minute }, { name: "all", most: 60, time: 60 * minute }];

/**
 * Keeps the password of each store, only as a keyed hash, and slows down guessing.
 * A single instance answers for every store, so wrong attempts are counted in one place.
 */
export class StoreAccess {
  constructor(state) { this.storage = state.storage; }

  async fetch(request) {
    const { store, password, from } = await request.json();
    return Response.json(store ? await this.set(store, password) : await this.open(password, from));
  }

  async set(store, password) {
    const owner = await this.storage.get("password:" + password);
    if (owner && owner !== store) return { taken: true };
    const old = await this.storage.get("store:" + store);
    if (old && old !== password) await this.storage.delete("password:" + old);
    await this.storage.put({ ["password:" + password]: store, ["store:" + store]: password });
    return { ok: true };
  }

  async open(password, from) {
    const now = Date.now();
    const counters = await Promise.all(limits.map(async limit => {
      const key = "wrong:" + limit.name + (limit.name === "phone" ? ":" + from : "");
      const saved = await this.storage.get(key);
      return { key, limit, value: saved && saved.until > now ? saved : { count: 0, until: now + limit.time } };
    }));
    if (counters.some(({ value, limit }) => value.count >= limit.most)) return { blocked: true };
    const store = await this.storage.get("password:" + password);
    if (store) return { store };
    await this.storage.put(Object.fromEntries(counters.map(({ key, value }) => [key, { ...value, count: value.count + 1 }])));
    if (await this.storage.getAlarm() === null) await this.storage.setAlarm(now + 60 * minute);
    return {};
  }

  async alarm() {
    const now = Date.now(), counters = await this.storage.list({ prefix: "wrong:" });
    const old = [...counters].filter(([, value]) => value.until <= now).map(([key]) => key);
    for (let i = 0; i < old.length; i += 128) await this.storage.delete(old.slice(i, i + 128));
    if (old.length < counters.size) await this.storage.setAlarm(now + 60 * minute);
  }
}
