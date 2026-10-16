export class PendingIceQueue {
  #maxCapacity;
  #pending = [];
  #isRemoteDescriptionSet = false;

  constructor(maxCapacity = 64) {
    if (maxCapacity <= 0) {
      throw new RangeError('maxCapacity must be positive');
    }
    this.#maxCapacity = maxCapacity;
  }

  get isRemoteDescriptionSet() {
    return this.#isRemoteDescriptionSet;
  }

  get count() {
    return this.#pending.length;
  }

  enqueueOrReady(candidate) {
    if (!candidate) {
      return { ready: false, candidate: null };
    }

    if (this.#isRemoteDescriptionSet) {
      return { ready: true, candidate };
    }

    if (this.#pending.length < this.#maxCapacity) {
      this.#pending.push(candidate);
    }

    return { ready: false, candidate: null };
  }

  markRemoteDescriptionSetAndDrain() {
    this.#isRemoteDescriptionSet = true;
    const drained = this.#pending.slice();
    this.#pending.length = 0;
    return drained;
  }

  reset() {
    this.#isRemoteDescriptionSet = false;
    this.#pending.length = 0;
  }
}
