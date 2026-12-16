/**
 * Caixa do <video> para cada pixel transmitido ocupar um pixel da tela.
 *
 * Com object-fit: contain o vídeo é esticado para a área toda. Quando os dois
 * tamanhos quase coincidem (1365 px de tela para 1366 de vídeo, comum com zoom
 * no ChromeOS), esse esticão de menos de 1% não aproveita espaço nenhum e
 * borra o texto inteiro. Aí vale mostrar 1:1, centralizado.
 *
 * Medidas da área em px CSS e retorno { left, top, width, height } em px CSS,
 * ou null quando o navegador deve redimensionar normalmente.
 */
const FOLGA_MAXIMA = 0.01; // faixa preta aceita, em fração do vídeo
const CORTE_MAXIMO_PX = 2; // pixels do vídeo que podem ficar fora da tela

export function pixelExactBox(areaWidth, areaHeight, videoWidth, videoHeight, devicePixelRatio = 1) {
  const dpr = Number(devicePixelRatio) > 0 ? Number(devicePixelRatio) : 1;
  const telaW = Math.round(areaWidth * dpr);
  const telaH = Math.round(areaHeight * dpr);
  if (!(telaW > 0 && telaH > 0 && videoWidth > 0 && videoHeight > 0)) return null;

  const cabe = (tela, video) => tela - video >= -CORTE_MAXIMO_PX && tela - video <= video * FOLGA_MAXIMA;
  if (!cabe(telaW, videoWidth) || !cabe(telaH, videoHeight)) return null;

  // Posição em pixel inteiro da tela: meio pixel já faria o navegador interpolar.
  return {
    left: Math.floor((telaW - videoWidth) / 2) / dpr,
    top: Math.floor((telaH - videoHeight) / 2) / dpr,
    width: videoWidth / dpr,
    height: videoHeight / dpr
  };
}

/** Mantém o <video> na caixa certa quando a área, o vídeo ou o zoom mudam. */
export function keepVideoPixelExact(video, area, view = window) {
  const ajustar = () => {
    const caixa = pixelExactBox(area.clientWidth, area.clientHeight, video.videoWidth, video.videoHeight, view.devicePixelRatio);
    for (const lado of ['left', 'top', 'width', 'height']) {
      video.style[lado] = caixa ? `${caixa[lado]}px` : '';
    }
  };
  video.addEventListener('resize', ajustar);
  video.addEventListener('loadedmetadata', ajustar);
  view.addEventListener('resize', ajustar);
  if (view.ResizeObserver) new view.ResizeObserver(ajustar).observe(area);
  ajustar();
  return ajustar;
}
