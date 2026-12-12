/// Quadros que o <video> realmente PINTOU na tela (requestVideoFrameCallback).
///
/// O `framesPerSecond` do getStats conta quadros DECODIFICADOS: nos logs de
/// produção o Chromebook decodificava 60 fps o tempo todo, inclusive nas
/// sessões em que a imagem ficou parada — nenhuma métrica acusava. Este
/// monitor mede a outra ponta (o que chega ao compositor), e o app usa isso
/// para reanexar o stream quando o decoder anda e a tela não.
export class VideoPresentationMonitor {
  #video;
  #handle = null;
  #running = false;
  #presented = 0;
  #lastPresentedAt = 0;
  #lastSample = null;
  #now;

  constructor(video, now = () => performance.now()) {
    this.#video = video;
    this.#now = now;
  }

  get supported() {
    return typeof this.#video?.requestVideoFrameCallback === 'function';
  }

  get running() {
    return this.#running;
  }

  start() {
    if (!this.supported || this.#running) return;
    this.#running = true;
    this.#lastPresentedAt = this.#now();
    this.#lastSample = null;
    const onFrame = (now, metadata) => {
      if (!this.#running) return;
      this.#presented = typeof metadata?.presentedFrames === 'number'
        ? metadata.presentedFrames
        : this.#presented + 1;
      this.#lastPresentedAt = typeof now === 'number' ? now : this.#now();
      this.#handle = this.#video.requestVideoFrameCallback(onFrame);
    };
    this.#handle = this.#video.requestVideoFrameCallback(onFrame);
  }

  stop() {
    this.#running = false;
    if (this.#handle !== null) {
      try {
        this.#video.cancelVideoFrameCallback(this.#handle);
      } catch {
        // Elemento já sem fonte
      }
      this.#handle = null;
    }
    this.#lastSample = null;
  }

  restart() {
    this.stop();
    this.start();
  }

  /// Quadros pintados por segundo desde a amostra anterior (null na primeira).
  sample(nowMs = this.#now()) {
    if (!this.#running) return null;
    const previous = this.#lastSample;
    this.#lastSample = { at: nowMs, presented: this.#presented };
    if (!previous) return null;
    const seconds = (nowMs - previous.at) / 1000;
    if (seconds <= 0) return null;
    const fps = Math.max(0, this.#presented - previous.presented) / seconds;
    return Math.round(fps * 10) / 10;
  }

  msSinceLastPresented(nowMs = this.#now()) {
    return this.#running ? Math.max(0, nowMs - this.#lastPresentedAt) : 0;
  }
}

/// O vídeo travou NA TELA: o decoder segue entregando quadros, a página está
/// visível, o <video> está à mostra e nada é pintado há 1,5 s. O agente manda
/// quadros a 60 fps mesmo com a tela do PC parada, então 1,5 s sem pintar
/// nunca é "imagem estática" — é o elemento parado.
export function shouldRecoverPresentation({
  decodedDelta,
  msSinceLastPresented,
  pageVisible,
  videoShown,
  msSinceLastRecovery
}) {
  return Boolean(pageVisible)
    && Boolean(videoShown)
    && decodedDelta > 0
    && msSinceLastPresented >= 1500
    && msSinceLastRecovery >= 3000;
}
