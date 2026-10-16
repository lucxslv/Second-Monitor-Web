export const SessionStates = Object.freeze({
  Disconnected: 'Disconnected',
  Authenticating: 'Authenticating',
  Authorized: 'Authorized',
  Negotiating: 'Negotiating',
  Connected: 'Connected',
  Recovering: 'Recovering',
  Revoked: 'Revoked',
  Expired: 'Expired',
  Failed: 'Failed'
});

const ValidStates = new Set(Object.values(SessionStates));

export class ClientStateMachine {
  #state = SessionStates.Disconnected;
  #listeners = new Set();

  get state() {
    return this.#state;
  }

  onChange(callback) {
    this.#listeners.add(callback);
    return () => this.#listeners.delete(callback);
  }

  transitionTo(nextState, reason = '') {
    if (!ValidStates.has(nextState)) {
      throw new Error(`Invalid session state: ${nextState}`);
    }

    const previous = this.#state;
    this.#state = nextState;

    if (previous !== nextState) {
      for (const listener of this.#listeners) {
        listener(nextState, previous, reason);
      }
    }
  }

  reset(reason = 'reset') {
    this.transitionTo(SessionStates.Disconnected, reason);
  }
}
