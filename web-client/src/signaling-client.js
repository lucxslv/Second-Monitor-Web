export class SignalingClient {
  #ws = null;
  #handlers = new Map();
  #waiters = new Set();
  #lastMessageAt = 0;

  on(type, callback) {
    this.#handlers.set(type, callback);
  }

  get isOpen() {
    return Boolean(this.#ws) && this.#ws.readyState === WebSocket.OPEN;
  }

  /// Tempo desde a última mensagem do PC. Uma conexão morta (Wi-Fi trocou, PC
  /// congelado) continua "aberta" para o navegador por minutos: só isto mostra.
  get msSinceLastMessage() {
    return performance.now() - this.#lastMessageAt;
  }

  connect(wsUrl, timeoutMs = 8000) {
    this.close();
    return new Promise((resolve, reject) => {
      const socket = new WebSocket(wsUrl);
      this.#ws = socket;
      let opened = false;

      const fail = (reason) => {
        clearTimeout(timer);
        if (this.#ws === socket) this.close();
        else closeQuietly(socket);
        reject(new Error(reason));
      };
      // PC desligado ou fora da rede: sem isto o navegador espera ~20 s ou mais.
      const timer = setTimeout(() => fail('timeout'), timeoutMs);

      socket.addEventListener('open', () => {
        opened = true;
        clearTimeout(timer);
        this.#lastMessageAt = performance.now();
        resolve();
      }, { once: true });

      socket.addEventListener('error', () => {
        if (!opened) fail('error');
      }, { once: true });

      socket.addEventListener('message', (event) => {
        if (this.#ws !== socket) return;
        this.#lastMessageAt = performance.now();
        let msg;
        try {
          msg = JSON.parse(event.data);
        } catch {
          return; // Ignore malformed message
        }
        for (const waiter of this.#waiters) {
          if (waiter.accept(msg)) {
            waiter.resolve(msg);
            return;
          }
        }
        this.#handlers.get(msg?.type)?.(msg);
      });

      socket.addEventListener('close', (ev) => {
        if (!opened) {
          fail('closed');
          return;
        }
        // Fechamento de uma conexão já trocada ou encerrada por nós: chega
        // depois e derrubava a conexão nova.
        if (this.#ws !== socket) return;
        this.#ws = null;
        this.#rejectWaiters('closed');
        this.#handlers.get('close')?.(ev);
      });
    });
  }

  send(payload) {
    if (this.isOpen) {
      this.#ws.send(JSON.stringify(payload));
    }
  }

  /// Envia e espera a primeira mensagem que `accept` reconhecer (ela não passa
  /// pelos handlers de `on`). Falha se a conexão cair ou o prazo acabar.
  request(payload, accept, timeoutMs = 8000) {
    return new Promise((resolve, reject) => {
      if (!this.isOpen) {
        reject(new Error('closed'));
        return;
      }
      const settle = (action, value) => {
        clearTimeout(timer);
        this.#waiters.delete(waiter);
        action(value);
      };
      const waiter = {
        accept,
        resolve: (msg) => settle(resolve, msg),
        reject: (reason) => settle(reject, new Error(reason))
      };
      const timer = setTimeout(() => waiter.reject('timeout'), timeoutMs);
      this.#waiters.add(waiter);
      this.send(payload);
    });
  }

  close() {
    const socket = this.#ws;
    this.#ws = null;
    this.#rejectWaiters('closed');
    if (socket) closeQuietly(socket);
  }

  #rejectWaiters(reason) {
    for (const waiter of [...this.#waiters]) waiter.reject(reason);
  }
}

function closeQuietly(socket) {
  try {
    socket.close();
  } catch {
    // Ignore close error
  }
}
