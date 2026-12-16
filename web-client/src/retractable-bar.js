/**
 * Barra da transmissão: aba presa ao topo que se recolhe sozinha.
 *
 * Aqui ficam só as regras (quando abre, quando recolhe); quem usa desenha.
 */
export const COLLAPSE_MS = 3000;
export const TRIGGER_HEIGHT_PX = 12;
// Fora do centro só a borda da tela abre: 12 px ali cobririam abas e botões de
// janela do PC, que ficam justamente no topo.
export const EDGE_HEIGHT_PX = 3;
// O mouse precisa parar um instante no topo; de passagem a barra não abre.
export const DWELL_MS = 150;
// Ao abrir, os controles ignoram cliques até a barra terminar de descer: o toque
// que abre a aba viraria um clique no botão que aparece debaixo do dedo.
export const OPEN_LOCK_MS = 300;
const RETRY_MS = 500;

/** O ponteiro está na área invisível que abre a barra? */
export function inTriggerZone(x, y, viewportWidth, barWidth) {
  if (y < 0) return false;
  if (y <= EDGE_HEIGHT_PX) return true;
  return y <= TRIGGER_HEIGHT_PX && Math.abs(x - viewportWidth / 2) <= barWidth / 2;
}

/**
 * - setVisible(bool): mostra ou recolhe.
 * - setInteractive(bool): libera ou trava os cliques nos controles.
 * - isActive(): há transmissão (fora dela a barra não é recolhível).
 * - mustStayOpen(): algo precisa dela à vista agora (ajustes, conexão instável).
 */
export class RetractableBar {
  #setVisible;
  #setInteractive;
  #isActive;
  #mustStayOpen;
  #visible = false;
  #canInteract = false;
  #gestureAllowed = false;
  #unlockTimer = null;
  #pinned;
  #hovered = false;
  #collapseTimer = null;
  #dwellTimer = null;

  constructor({ setVisible, setInteractive = () => {}, isActive, mustStayOpen = () => false, pinned = false }) {
    this.#setVisible = setVisible;
    this.#setInteractive = setInteractive;
    this.#isActive = isActive;
    this.#mustStayOpen = mustStayOpen;
    this.#pinned = Boolean(pinned);
  }

  get isVisible() { return this.#visible; }
  get isPinned() { return this.#pinned; }
  get canInteract() { return this.#canInteract; }

  /** Um toque ou clique começou na barra. */
  gestureStarted() {
    this.#gestureAllowed = this.#canInteract;
  }

  /**
   * O clique que chegou vale? Só se o gesto também começou com a barra liberada:
   * segurar o dedo na aba por mais de 300 ms não pode acionar um botão ao soltar.
   */
  acceptsClick() {
    const aceito = this.#canInteract && this.#gestureAllowed;
    this.#gestureAllowed = false;
    return aceito;
  }

  /** Abre e recolhe depois de `ms` sem o mouse em cima. */
  show(ms = COLLAPSE_MS) {
    this.#cancelDwell();
    this.#apply(true);
    this.#collapseAfter(ms);
  }

  /** Fim da transmissão: recolhe já, fixada ou não. */
  hide() {
    this.#cancelDwell();
    clearTimeout(this.#collapseTimer);
    this.#hovered = false;
    this.#apply(false);
  }

  /** Movimento do mouse na página. Botão pressionado = arrasto no PC: não abre. */
  pointerMoved({ x, y, buttons = 0, viewportWidth, barWidth }) {
    if (this.#visible) return;
    if (!this.#isActive() || buttons !== 0 || !inTriggerZone(x, y, viewportWidth, barWidth)) {
      this.#cancelDwell();
      return;
    }
    this.#dwellTimer ??= setTimeout(() => {
      this.#dwellTimer = null;
      if (this.#isActive()) this.show();
    }, DWELL_MS);
  }

  /** Saiu da página (ex.: subiu para as abas do navegador): só estava de passagem. */
  pointerLeftPage() {
    this.#cancelDwell();
  }

  pointerEntered() {
    this.#hovered = true;
  }

  pointerLeft() {
    this.#hovered = false;
    if (this.#visible) this.#collapseAfter(COLLAPSE_MS);
  }

  setPinned(pinned) {
    this.#pinned = Boolean(pinned);
    if (this.#isActive()) this.show();
  }

  #collapseAfter(ms) {
    clearTimeout(this.#collapseTimer);
    this.#collapseTimer = setTimeout(() => {
      if (!this.#isActive() || this.#pinned || this.#hovered) return; // soltar ou sair recomeça a conta
      if (this.#mustStayOpen()) this.#collapseAfter(RETRY_MS);
      else this.#apply(false);
    }, ms);
  }

  #lock(locked) {
    this.#canInteract = !locked;
    this.#gestureAllowed = false;
    this.#setInteractive(!locked);
  }

  #cancelDwell() {
    clearTimeout(this.#dwellTimer);
    this.#dwellTimer = null;
  }

  #apply(visible) {
    if (visible !== this.#visible) {
      clearTimeout(this.#unlockTimer);
      this.#lock(true);
      if (visible) this.#unlockTimer = setTimeout(() => this.#lock(false), OPEN_LOCK_MS);
    }
    this.#visible = visible;
    this.#setVisible(visible);
  }
}
