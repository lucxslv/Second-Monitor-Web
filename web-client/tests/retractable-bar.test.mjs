import test from 'node:test';
import assert from 'node:assert/strict';
import { COLLAPSE_MS, DWELL_MS, OPEN_LOCK_MS, RetractableBar, inTriggerZone } from '../src/retractable-bar.js';

const TELA = { viewportWidth: 1366, barWidth: 600 };

function montar(t, opcoes = {}) {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const estado = { ativa: true, presa: false };
  const barra = new RetractableBar({
    setVisible: () => {},
    isActive: () => estado.ativa,
    mustStayOpen: () => estado.presa,
    ...opcoes
  });
  return { barra, estado, passar: (ms) => t.mock.timers.tick(ms) };
}

test('a área de 12 px vale só no centro; fora dele, só a borda da tela', () => {
  assert.equal(inTriggerZone(683, 12, 1366, 600), true);
  assert.equal(inTriggerZone(683, 13, 1366, 600), false);
  assert.equal(inTriggerZone(1340, 8, 1366, 600), false); // botão fechar de uma janela do PC
  assert.equal(inTriggerZone(1340, 1, 1366, 600), true);
});

test('recolhe 3 s depois que o mouse sai, e não enquanto está em cima', (t) => {
  const { barra, passar } = montar(t);
  barra.show();
  barra.pointerEntered();
  passar(60_000);
  assert.equal(barra.isVisible, true);

  barra.pointerLeft();
  passar(COLLAPSE_MS - 1);
  assert.equal(barra.isVisible, true);
  passar(1);
  assert.equal(barra.isVisible, false);
});

test('abre com o mouse parado no topo, não de passagem nem arrastando', (t) => {
  const { barra, passar } = montar(t);
  barra.pointerMoved({ x: 683, y: 6, ...TELA });
  passar(DWELL_MS - 1);
  barra.pointerMoved({ x: 683, y: 60, ...TELA }); // só passou
  passar(1000);
  assert.equal(barra.isVisible, false);

  barra.pointerMoved({ x: 683, y: 2, ...TELA }); // subiu para as abas do navegador
  barra.pointerLeftPage();
  passar(1000);
  assert.equal(barra.isVisible, false);

  barra.pointerMoved({ x: 683, y: 2, buttons: 1, ...TELA }); // janela do PC levada ao topo
  passar(1000);
  assert.equal(barra.isVisible, false);

  barra.pointerMoved({ x: 683, y: 6, ...TELA });
  barra.pointerMoved({ x: 685, y: 7, ...TELA });
  passar(DWELL_MS);
  assert.equal(barra.isVisible, true);
});

test('fixada não recolhe; ao soltar, a conta de 3 s recomeça', (t) => {
  const { barra, passar } = montar(t, { pinned: true });
  barra.show();
  passar(60_000);
  assert.equal(barra.isVisible, true);

  barra.setPinned(false);
  passar(COLLAPSE_MS - 1);
  assert.equal(barra.isVisible, true);
  passar(1);
  assert.equal(barra.isVisible, false);
});

test('fica aberta com a conexão instável e recolhe quando estabiliza', (t) => {
  const { barra, estado, passar } = montar(t);
  estado.presa = true;
  barra.show();
  passar(30_000);
  assert.equal(barra.isVisible, true);
  estado.presa = false;
  passar(1000);
  assert.equal(barra.isVisible, false);
});

test('fim da transmissão recolhe até fixada, e o topo não a abre mais', (t) => {
  const { barra, estado, passar } = montar(t, { pinned: true });
  barra.show();
  estado.ativa = false;
  barra.hide();
  assert.equal(barra.isVisible, false);
  barra.pointerMoved({ x: 683, y: 1, ...TELA });
  passar(1000);
  assert.equal(barra.isVisible, false);
});

test('controles travados com a barra recolhida e nos primeiros 300 ms', (t) => {
  const liberacoes = [];
  const { barra, passar } = montar(t, { setInteractive: (v) => liberacoes.push(v) });
  assert.equal(barra.canInteract, false);
  barra.show();
  passar(OPEN_LOCK_MS - 1);
  assert.equal(barra.canInteract, false);
  barra.show(); // renovar o tempo não trava de novo nem adia a liberação
  passar(1);
  assert.equal(barra.canInteract, true);
  barra.show();
  assert.equal(barra.canInteract, true);

  passar(COLLAPSE_MS);
  assert.equal(barra.isVisible, false);
  assert.equal(barra.canInteract, false);
  assert.deepEqual(liberacoes, [false, true, false]);
});

test('o gesto que abriu a barra nunca vira clique em um controle', (t) => {
  const { barra, passar } = montar(t);
  barra.show(); // toque na aba; o dedo continua na tela
  barra.gestureStarted();
  passar(800);
  assert.equal(barra.canInteract, true);
  assert.equal(barra.acceptsClick(), false);

  barra.gestureStarted(); // toque novo, com a barra aberta
  assert.equal(barra.acceptsClick(), true);
  assert.equal(barra.acceptsClick(), false); // um clique por gesto
});
