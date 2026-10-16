/**
 * Constrói o envelope de mensagem 'start_session' para o Agente Windows.
 * Trata alternância entre Monitor Virtual Estendido e monitores físicos existentes.
 */
export function buildStartSessionPayload({
  sessionToken,
  selectedDisplay = '0',
  resolution = '1280x720',
  fps = 30,
  placement = 'Right',
  fallbackDisplayIndex = 0
}) {
  const [width, height] = (resolution || '1280x720').split('x').map(Number);
  const parsedFps = Number(fps) || 30;
  const isVirtual = String(selectedDisplay).toLowerCase() === 'virtual';

  if (isVirtual) {
    return {
      type: 'start_session',
      sessionToken,
      useVirtualDisplay: true,
      virtualDisplayPlacement: placement === 'Left' ? 'Left' : 'Right',
      displayIndex: Number(fallbackDisplayIndex) || 0,
      width: width || 1280,
      height: height || 720,
      fps: parsedFps
    };
  }

  return {
    type: 'start_session',
    sessionToken,
    useVirtualDisplay: false,
    displayIndex: Number(selectedDisplay) || 0,
    width: width || 1280,
    height: height || 720,
    fps: parsedFps
  };
}
