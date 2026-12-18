type Listener = (...args: unknown[]) => void;

/** A tiny typed event emitter. `on` returns the function that unsubscribes. */
export class Emitter<Events extends { [K in keyof Events]: unknown[] }> {
  private listeners = new Map<keyof Events, Set<Listener>>();

  on<K extends keyof Events>(name: K, listener: (...args: Events[K]) => void): () => void {
    let set = this.listeners.get(name);
    if (!set) this.listeners.set(name, (set = new Set()));
    set.add(listener as unknown as Listener);
    return () => set.delete(listener as unknown as Listener);
  }

  emit<K extends keyof Events>(name: K, ...args: Events[K]): void {
    const set = this.listeners.get(name);
    if (!set) return;
    for (const listener of [...set]) {
      try {
        listener(...(args as unknown[]));
      } catch (err) {
        // One broken handler must not stop the others, or the roster.
        console.error(`CouchGames SDK: a "${String(name)}" handler threw`, err);
      }
    }
  }

  clear(): void {
    this.listeners.clear();
  }
}
