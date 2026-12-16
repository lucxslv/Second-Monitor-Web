/**
 * Acesso por teclado à barra da transmissão: Shift+F4.
 *
 * Transmitindo, toda tecla vai para o PC (o Tab inclusive), e a barra recolhida
 * não recebe foco. O atalho abre a barra, leva o foco para ela e segura as
 * teclas neste aparelho até o foco sair; Esc ou Shift+F4 de novo devolve tudo.
 */
export class BarKeyboardAccess {
  #isAvailable;
  #onEnter;
  #onLeave;
  #onEscape;
  #active = false;
  #heldCodes = new Set(); // apertadas aqui: a soltura também não vai para o PC

  /**
   * - isAvailable(): há transmissão.
   * - onEnter(): soltar as teclas no PC, abrir a barra e focar.
   * - onLeave(): tirar o foco e deixar a barra recolher.
   * - onEscape(): fechar o que estiver aberto por cima; true = já tratou a tecla.
   */
  constructor({ isAvailable, onEnter, onLeave, onEscape = () => false }) {
    this.#isAvailable = isAvailable;
    this.#onEnter = onEnter;
    this.#onLeave = onLeave;
    this.#onEscape = onEscape;
  }

  get isActive() { return this.#active; }

  /** Registrar na captura: precisa vir antes de quem manda as teclas ao PC. */
  handleKeyDown(ev) {
    const atalho = ev.code === 'F4' && ev.shiftKey && !ev.ctrlKey && !ev.altKey && !ev.metaKey;
    if (!this.#isAvailable() || (!this.#active && !atalho)) {
      this.#heldCodes.delete(ev.code);
      return;
    }

    this.#heldCodes.add(ev.code);
    ev.stopImmediatePropagation();
    if (atalho) {
      ev.preventDefault();
      if (ev.repeat) return;
      if (this.#active) {
        this.leave();
      } else {
        this.#active = true;
        this.#onEnter();
      }
    } else if (ev.code === 'Escape') {
      ev.preventDefault();
      if (!ev.repeat && !this.#onEscape()) this.leave();
    }
  }

  handleKeyUp(ev) {
    if (this.#heldCodes.delete(ev.code)) ev.stopImmediatePropagation();
  }

  /** Foco fora da barra, toque no vídeo ou fim da transmissão. */
  leave() {
    if (!this.#active) return;
    this.#active = false;
    this.#onLeave();
  }
}
