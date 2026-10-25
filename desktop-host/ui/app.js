// Second Monitor Desktop — painel de controle
// Task 1: comportamento estático (abas). Task 4 conecta os comandos IPC.

(function () {
  "use strict";

  // ---------- Abas Local / Remoto ----------
  var tabButtons = document.querySelectorAll(".tab");
  var tabLocal = document.getElementById("tabBodyLocal");
  var tabRemote = document.getElementById("tabBodyRemote");

  function activateTab(name) {
    tabButtons.forEach(function (btn) {
      btn.classList.toggle("active", btn.dataset.tab === name);
    });
    tabLocal.classList.toggle("hidden", name !== "local");
    tabRemote.classList.toggle("hidden", name !== "remote");
  }

  tabButtons.forEach(function (btn) {
    btn.addEventListener("click", function () {
      activateTab(btn.dataset.tab);
    });
  });

  // ---------- Painel de logs ----------
  var logsBtn = document.getElementById("logsBtn");
  var logsPanel = document.getElementById("logsPanel");
  var closeLogsBtn = document.getElementById("closeLogsBtn");

  logsBtn.addEventListener("click", function () {
    logsPanel.classList.remove("hidden");
  });
  closeLogsBtn.addEventListener("click", function () {
    logsPanel.classList.add("hidden");
  });

  // ---------- Toast ----------
  var toastEl = document.getElementById("toast");
  var toastTimer = null;
  function showToast(message, ms) {
    toastEl.textContent = message;
    toastEl.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () {
      toastEl.classList.add("hidden");
    }, ms || 2600);
  }

  window.SecondMonitorUI = { showToast: showToast, activateTab: activateTab };
})();
