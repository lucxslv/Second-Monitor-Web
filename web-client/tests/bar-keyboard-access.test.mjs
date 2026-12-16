import test from 'node:test';
import assert from 'node:assert/strict';
import { BarKeyboardAccess } from '../src/bar-keyboard-access.js';

function montar({ disponivel = true, onEscape } = {}) {
  const chamadas = [];
  const acesso = new BarKeyboardAccess({
    isAvailable: () => disponivel,
    onEnter: () => chamadas.push('entrou'),
    onLeave: () => chamadas.push('saiu'),
    onEscape
  });
  // Devolve true quando a tecla seguiria para o PC.
  const tecla = (metodo, code, extra = {}) => {
    let paraOPc = true;
    acesso[metodo]({ code, preventDefault() {}, stopImmediatePropagation() { paraOPc = false; }, ...extra });
    return paraOPc;
  };
  return {
    acesso,
    chamadas,
    apertar: (code, extra) => tecla('handleKeyDown', code, extra),
    soltar: (code) => tecla('handleKeyUp', code)
  };
}

test('Shift+F4 abre a barra e segura as teclas até sair', () => {
  const { acesso, chamadas, apertar, soltar } = montar();
  assert.equal(apertar('Tab'), true);
  assert.equal(apertar('ShiftLeft'), true);
  assert.equal(apertar('F4', { shiftKey: true }), false);
  assert.equal(soltar('F4'), false);
  assert.equal(acesso.isActive, true);

  assert.equal(apertar('Tab'), false);
  assert.equal(soltar('Tab'), false);
  assert.equal(apertar('Escape'), false);
  assert.equal(soltar('Escape'), false); // nem a soltura do Esc chega ao PC
  assert.deepEqual(chamadas, ['entrou', 'saiu']);
  assert.equal(apertar('Tab'), true);
  assert.equal(soltar('Tab'), true);
});

test('F4 sozinho, outras combinações e fora da transmissão seguem como antes', () => {
  const { acesso, apertar } = montar();
  assert.equal(apertar('F4'), true);
  assert.equal(apertar('F4', { altKey: true }), true);
  assert.equal(apertar('F4', { shiftKey: true, altKey: true }), true);
  assert.equal(acesso.isActive, false);

  const parado = montar({ disponivel: false });
  assert.equal(parado.apertar('F4', { shiftKey: true }), true);
  assert.deepEqual(parado.chamadas, []);
});

test('segurar Shift+F4 não abre e fecha em sequência; apertar de novo fecha', () => {
  const { chamadas, apertar, soltar } = montar();
  apertar('F4', { shiftKey: true });
  apertar('F4', { shiftKey: true, repeat: true });
  assert.deepEqual(chamadas, ['entrou']);
  soltar('F4');
  apertar('F4', { shiftKey: true });
  assert.deepEqual(chamadas, ['entrou', 'saiu']);
});

test('Esc fecha primeiro a janela aberta por cima', () => {
  let aberta = true;
  const { acesso, apertar, soltar } = montar({
    onEscape: () => { const havia = aberta; aberta = false; return havia; }
  });
  apertar('F4', { shiftKey: true });
  apertar('Escape');
  soltar('Escape');
  assert.equal(acesso.isActive, true);
  apertar('Escape');
  assert.equal(acesso.isActive, false);
});
