/**
 * Computes normalized [0.0, 1.0] coordinates relative to the actual rendered video frame
 * inside a <video> element with CSS object-fit: contain (accounting for letterbox/pillarbox).
 */
export function computeNormalizedVideoCoordinates(clientX, clientY, rect, videoWidth, videoHeight, { fill = false } = {}) {
  if (!rect || rect.width <= 0 || rect.height <= 0) {
    return { normX: 0.5, normY: 0.5, insideContent: false };
  }

  if (fill) {
    // object-fit: fill (ver computeVideoLayout): o quadro ocupa a caixa toda.
    const fx = (clientX - rect.left) / rect.width;
    const fy = (clientY - rect.top) / rect.height;
    return {
      normX: Number(Math.min(1, Math.max(0, fx)).toFixed(4)),
      normY: Number(Math.min(1, Math.max(0, fy)).toFixed(4)),
      insideContent: fx >= 0 && fx <= 1 && fy >= 0 && fy <= 1
    };
  }

  const intrinsicWidth = videoWidth > 0 ? videoWidth : rect.width;
  const intrinsicHeight = videoHeight > 0 ? videoHeight : rect.height;

  const containerRatio = rect.width / rect.height;
  const videoRatio = intrinsicWidth / intrinsicHeight;

  let contentWidth = rect.width;
  let contentHeight = rect.height;
  let offsetX = 0;
  let offsetY = 0;

  if (containerRatio > videoRatio) {
    // Pillarbox (vertical black bars on left and right)
    contentHeight = rect.height;
    contentWidth = contentHeight * videoRatio;
    offsetX = (rect.width - contentWidth) / 2;
  } else if (containerRatio < videoRatio) {
    // Letterbox (horizontal black bars on top and bottom)
    contentWidth = rect.width;
    contentHeight = contentWidth / videoRatio;
    offsetY = (rect.height - contentHeight) / 2;
  }

  const rawX = (clientX - (rect.left + offsetX)) / contentWidth;
  const rawY = (clientY - (rect.top + offsetY)) / contentHeight;

  const insideContent = rawX >= 0 && rawX <= 1 && rawY >= 0 && rawY <= 1;
  const normX = Number(Math.min(1, Math.max(0, rawX)).toFixed(4));
  const normY = Number(Math.min(1, Math.max(0, rawY)).toFixed(4));

  return { normX, normY, insideContent };
}

// Diferença de proporção abaixo disto: a tela do PC ocupa a tela toda (esticar
// 0,5% não se vê; faixas pretas de 2-3 px nas bordas se veem).
export const FILL_ASPECT_TOLERANCE = 0.01;

/**
 * Caixa (em px, relativa ao palco) para o <video> com object-fit: fill.
 *
 * O quadro recebido pode ter uma sobra à direita/embaixo (largura codificada
 * múltipla de 16: 1366 de tela em 1376). A parte útil (content*) é encaixada
 * no palco como "contain" — ou preenche o palco inteiro quando a proporção é
 * praticamente a mesma — e a caixa do vídeo é aumentada na proporção da sobra,
 * que fica além da borda do palco (overflow: hidden).
 */
export function computeVideoLayout(stageWidth, stageHeight, videoWidth, videoHeight, contentWidth, contentHeight) {
  if (!(stageWidth > 0) || !(stageHeight > 0) || !(videoWidth > 0) || !(videoHeight > 0)) {
    return null;
  }
  const cw = contentWidth > 0 ? Math.min(contentWidth, videoWidth) : videoWidth;
  const ch = contentHeight > 0 ? Math.min(contentHeight, videoHeight) : videoHeight;

  const contentAspect = cw / ch;
  const stageAspect = stageWidth / stageHeight;
  let width;
  let height;
  if (Math.abs(contentAspect / stageAspect - 1) < FILL_ASPECT_TOLERANCE) {
    width = stageWidth;
    height = stageHeight;
  } else if (contentAspect > stageAspect) {
    width = stageWidth;
    height = stageWidth / contentAspect;
  } else {
    height = stageHeight;
    width = stageHeight * contentAspect;
  }
  const left = (stageWidth - width) / 2;
  const top = (stageHeight - height) / 2;

  return {
    left,
    top,
    width: width * (videoWidth / cw),
    height: height * (videoHeight / ch)
  };
}
