export class SignalingClient {
  #ws = null;
  #handlers = new Map();

  on(type, callback) {
    this.#handlers.set(type, callback);
  }

  connect(wsUrl) {
    this.close();
    return new Promise((resolve, reject) => {
      const socket = new WebSocket(wsUrl);
      this.#ws = socket;

      socket.addEventListener('open', () => resolve(), { once: true });
      socket.addEventListener('error', (err) => reject(err), { once: true });

      socket.addEventListener('message', (event) => {
        try {
          const msg = JSON.parse(event.data);
          const handler = this.#handlers.get(msg.type);
          if (handler) {
            handler(msg);
          }
        } catch {
          // Ignore malformed message
        }
      });

      socket.addEventListener('close', (ev) => {
        const closeHandler = this.#handlers.get('close');
        if (closeHandler) {
          closeHandler(ev);
        }
      });
    });
  }

  send(payload) {
    if (this.#ws && this.#ws.readyState === WebSocket.OPEN) {
      this.#ws.send(JSON.stringify(payload));
    }
  }

  close() {
    if (this.#ws) {
      try {
        this.#ws.close();
      } catch {
        // Ignore close error
      }
      this.#ws = null;
    }
  }
}
