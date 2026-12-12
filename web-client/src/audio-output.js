/// Som do PC no cliente: preferência ligado/desligado e os ajustes de SDP que
/// o áudio precisa.

export const AUDIO_STORAGE_KEY = 'sm.som';

/// Ligado por padrão; só 'off' guardado desliga.
export function readAudioPreference(storage) {
  try {
    return storage?.getItem(AUDIO_STORAGE_KEY) !== 'off';
  } catch {
    return true;
  }
}

export function writeAudioPreference(storage, enabled) {
  try {
    storage?.setItem(AUDIO_STORAGE_KEY, enabled ? 'on' : 'off');
  } catch {
    // Armazenamento bloqueado: vale só nesta página.
  }
}

function splitSections(sdp) {
  const nl = sdp.includes('\r\n') ? '\r\n' : '\n';
  const lines = sdp.split(nl);
  if (lines.length && lines[lines.length - 1] === '') lines.pop();
  const sections = [[]];
  for (const line of lines) {
    if (line.startsWith('m=')) sections.push([]);
    sections[sections.length - 1].push(line);
  }
  return { nl, sections };
}

function joinSections({ nl, sections }) {
  return sections.flat().join(nl) + nl;
}

/// Põe o áudio e o vídeo em MediaStreams separados (a=msid por faixa).
///
/// O agente (SIPSorcery) não escreve a=msid, e o Chrome junta as faixas sem
/// msid no mesmo grupo de sincronia: para alinhar com o som, que espera uns
/// 40-80 ms no buffer de áudio, o Chrome atrasaria o vídeo junto. Separados,
/// o vídeo continua no atraso mínimo e o som chega um pouco depois da
/// imagem — bem abaixo do que se percebe como fora de sincronia.
export function tagMediaStreams(sdp) {
  if (typeof sdp !== 'string' || !sdp) return sdp;
  const parsed = splitSections(sdp);
  for (let i = 1; i < parsed.sections.length; i++) {
    const section = parsed.sections[i];
    const kind = /^m=(audio|video)\s/.exec(section[0])?.[1];
    if (!kind || section.some((l) => l.startsWith('a=msid:'))) continue;
    const midAt = section.findIndex((l) => l.startsWith('a=mid:'));
    section.splice(midAt >= 0 ? midAt + 1 : 1, 0, `a=msid:sm-${kind} sm-${kind}-track`);
  }
  return joinSections(parsed);
}

/// Pede o Opus em estéreo na resposta do navegador (stereo=1 no a=fmtp).
///
/// O Chrome decodifica Opus em mono a menos que a própria descrição dele diga
/// stereo=1, e a resposta que ele gera nunca diz.
export function enableOpusStereo(sdp) {
  if (typeof sdp !== 'string' || !sdp) return sdp;
  const parsed = splitSections(sdp);
  for (let i = 1; i < parsed.sections.length; i++) {
    const section = parsed.sections[i];
    if (!section[0].startsWith('m=audio')) continue;
    for (let j = 0; j < section.length; j++) {
      const rtpmap = /^a=rtpmap:(\d+) opus\/48000\/2$/i.exec(section[j]);
      if (!rtpmap) continue;
      const pt = rtpmap[1];
      const prefix = `a=fmtp:${pt} `;
      const fmtpAt = section.findIndex((l) => l.startsWith(prefix));
      if (fmtpAt < 0) {
        section.splice(j + 1, 0, `${prefix}stereo=1`);
        continue;
      }
      const params = section[fmtpAt]
        .slice(prefix.length)
        .split(';')
        .map((p) => p.trim())
        .filter((p) => p && !/^stereo=/i.test(p));
      params.push('stereo=1');
      section[fmtpAt] = prefix + params.join(';');
    }
  }
  return joinSections(parsed);
}
