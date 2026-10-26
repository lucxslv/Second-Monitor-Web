// Second Monitor Desktop — painel de controle
// Conecta aos comandos IPC do backend Rust (Task 4) com polling de status.

(function () {
  "use strict";

  var invoke = window.__TAURI__.core.invoke;

  // ---------- Elementos ----------
  var els = {
    statusDot: document.getElementById("statusDot"),
    statusText: document.getElementById("statusText"),
    pinValue: document.getElementById("pinValue"),
    pinHint: document.getElementById("pinHint"),
    copyPinBtn: document.getElementById("copyPinBtn"),
    localUrls: document.getElementById("localUrls"),
    tunnelToggle: document.getElementById("tunnelToggle"),
    cfTurnKeyId: document.getElementById("cfTurnKeyId"),
    cfTurnApiToken: document.getElementById("cfTurnApiToken"),
    saveTurnBtn: document.getElementById("saveTurnBtn"),
    turnState: document.getElementById("turnState"),
    tunnelState: document.getElementById("tunnelState"),
    tunnelUrl: document.getElementById("tunnelUrl"),
    copyTunnelBtn: document.getElementById("copyTunnelBtn"),
    qrBox: document.getElementById("qrBox"),
    qrHint: document.getElementById("qrHint"),
    driverStatus: document.getElementById("driverStatus"),
    installDriverBtn: document.getElementById("installDriverBtn"),
    autostartToggle: document.getElementById("autostartToggle"),
    restartBtn: document.getElementById("restartBtn"),
    toggleServerBtn: document.getElementById("toggleServerBtn"),
    logsBtn: document.getElementById("logsBtn"),
    logsPanel: document.getElementById("logsPanel"),
    closeLogsBtn: document.getElementById("closeLogsBtn"),
    logsContent: document.getElementById("logsContent"),
    toast: document.getElementById("toast"),
    versionLabel: document.getElementById("versionLabel"),
  };

  var tabButtons = document.querySelectorAll(".tab");
  var tabLocal = document.getElementById("tabBodyLocal");
  var tabRemote = document.getElementById("tabBodyRemote");

  var aba = "local";
  var ultimoStatus = null;
  var erroTunel = null;

  // ---------- Utilidades ----------
  var toastTimer = null;
  function showToast(message, ms) {
    els.toast.textContent = message;
    els.toast.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () {
      els.toast.classList.add("hidden");
    }, ms || 2600);
  }

  // ---------- Abas Local / Remoto ----------
  function activateTab(name) {
    aba = name;
    tabButtons.forEach(function (btn) {
      btn.classList.toggle("active", btn.dataset.tab === name);
    });
    tabLocal.classList.toggle("hidden", name !== "local");
    tabRemote.classList.toggle("hidden", name !== "remote");
    renderQrByTab();
  }
  tabButtons.forEach(function (btn) {
    btn.addEventListener("click", function () {
      activateTab(btn.dataset.tab);
    });
  });

  // ---------- QR Code ----------
  var qrInstancia = null;
  var qrTextoAtual = null;

  function renderQr(texto) {
    var box = els.qrBox;
    if (!texto) {
      if (qrInstancia) {
        box.innerHTML = "";
        qrInstancia = null;
        qrTextoAtual = null;
      }
      els.qrHint.textContent = "Nenhuma URL disponível ainda";
      return;
    }
    if (typeof QRCode === "undefined") {
      els.qrHint.textContent = "Biblioteca de QR Code não carregada";
      return;
    }
    if (texto === qrTextoAtual && qrInstancia) {
      return; // mesma URL: nada a refazer no polling
    }
    if (!qrInstancia) {
      box.innerHTML = "";
      qrInstancia = new QRCode(box, {
        text: texto,
        width: 200,
        height: 200,
        correctLevel: QRCode.CorrectLevel.M,
      });
    } else {
      qrInstancia.makeCode(texto);
    }
    qrTextoAtual = texto;
    els.qrHint.textContent = "Aponte a câmera do Chromebook para conectar";
  }

  function renderQrByTab() {
    if (!ultimoStatus) return;
    if (aba === "local") {
      renderQr(ultimoStatus.local_urls[0] || null);
    } else {
      renderQr(ultimoStatus.tunnel.active ? ultimoStatus.tunnel.url : null);
    }
  }

  // ---------- Renderização de status ----------
  function renderStatus(s) {
    els.statusDot.className = "dot";
    if (!s.agent_running) {
      els.statusDot.classList.add("err");
      els.statusText.textContent = s.port_conflict ? "Conflito de porta" : "Parado";
    } else if (s.session_state === "Connected") {
      els.statusDot.classList.add("warn");
      els.statusText.textContent = "Conectado (cliente ativo)";
    } else {
      els.statusDot.classList.add("ok");
      els.statusText.textContent = "Online";
    }
  }

  function renderPin(s) {
    els.pinValue.textContent = s.pin || "——————";
    if (s.pin && s.pin_expires_at_utc) {
      var seg = Math.floor((new Date(s.pin_expires_at_utc).getTime() - Date.now()) / 1000);
      els.pinHint.textContent =
        seg > 0
          ? "PIN de uso único — expira em " + Math.ceil(seg / 60) + " min"
          : "PIN expirado — um novo será gerado";
    } else {
      els.pinHint.textContent = "PIN de uso único gerado pelo servidor";
    }
  }

  function renderLocal(s) {
    var box = els.localUrls;
    box.innerHTML = "";
    if (!s.local_urls.length) {
      box.innerHTML = '<div class="hint">Nenhum endereço IPv4 local detectado.</div>';
      return;
    }
    s.local_urls.forEach(function (url, idx) {
      var item = document.createElement("div");
      item.className = "url-item";
      var link = document.createElement("div");
      link.className = "url";
      link.textContent = url;
      item.appendChild(link);
      if (idx === 0) {
        var tag = document.createElement("span");
        tag.className = "tag-principal";
        tag.textContent = "principal";
        item.appendChild(tag);
      }
      var btn = document.createElement("button");
      btn.className = "copy-mini";
      btn.type = "button";
      btn.textContent = "copiar";
      btn.addEventListener("click", function () {
        invoke("copy_text", { text: url })
          .then(function () { showToast("Link copiado: " + url); })
          .catch(function (e) { showToast("Erro ao copiar: " + e, 4000); });
      });
      item.appendChild(link);
      item.appendChild(btn);
      box.appendChild(item);
    });
  }

  function renderTunnel(t) {
    var st = els.tunnelState;
    st.classList.remove("active", "error");
    if (t.active) {
      st.textContent = "Ativo";
      st.classList.add("active");
      els.tunnelUrl.textContent = t.url || "";
      els.tunnelUrl.classList.remove("hidden");
      els.copyTunnelBtn.classList.remove("hidden");
    } else if (t.starting) {
      st.textContent = "Conectando ao Cloudflare…";
      els.tunnelUrl.classList.add("hidden");
      els.copyTunnelBtn.classList.add("hidden");
    } else if (erroTunel) {
      // Review Focus 3: erro de conexão claro, com nova tentativa pelo interruptor.
      st.textContent = "Erro de conexão — tente novamente";
      st.classList.add("error");
      els.tunnelUrl.classList.add("hidden");
      els.copyTunnelBtn.classList.add("hidden");
    } else {
      st.textContent = "Desativado";
      els.tunnelUrl.classList.add("hidden");
      els.copyTunnelBtn.classList.add("hidden");
    }
    if (!els.tunnelToggle.disabled) {
      els.tunnelToggle.checked = t.active || t.starting;
    }
  }

  function renderTools(s) {
    var badge = els.driverStatus;
    if (s.driver_installed === true) {
      badge.textContent = s.driver_name ? "Instalado (" + s.driver_name + ")" : "Instalado";
      badge.className = "badge ok";
    } else if (s.driver_installed === false) {
      badge.textContent = "Não instalado";
      badge.className = "badge warn";
    } else {
      badge.textContent = "—";
      badge.className = "badge";
    }
    els.autostartToggle.checked = s.autostart_enabled;
    els.toggleServerBtn.textContent = s.agent_running ? "Parar" : "Iniciar";
    els.versionLabel.textContent = "v" + s.version;
  }

  function refresh() {
    invoke("get_status")
      .then(function (s) {
        ultimoStatus = s;
        renderStatus(s);
        renderPin(s);
        renderLocal(s);
        renderTunnel(s.tunnel);
        renderTools(s);
        renderQrByTab();
      })
      .catch(function (e) {
        console.error("get_status falhou:", e);
      });
  }

  // ---------- Ações ----------
  els.copyPinBtn.addEventListener("click", function () {
    invoke("copy_pin")
      .then(function (pin) { showToast("PIN " + pin + " copiado"); })
      .catch(function (e) { showToast(String(e), 4000); });
  });

  els.tunnelToggle.addEventListener("change", function () {
    var enable = els.tunnelToggle.checked;
    els.tunnelToggle.disabled = true;
    els.tunnelState.textContent = enable ? "Conectando ao Cloudflare…" : "Desativando…";
    invoke("toggle_tunnel", { enable: enable })
      .then(function (t) {
        erroTunel = null;
        if (enable) showToast("Túnel ativo: " + (t.url || ""), 4200);
        else showToast("Túnel desativado");
      })
      .catch(function (e) {
        erroTunel = String(e);
        showToast("Falha no túnel: " + e, 5000);
      })
      .then(function () {
        els.tunnelToggle.disabled = false;
      });
  });

  els.copyTunnelBtn.addEventListener("click", function () {
    var url = ultimoStatus && ultimoStatus.tunnel ? ultimoStatus.tunnel.url : null;
    if (!url) return;
    invoke("copy_text", { text: url })
      .then(function () { showToast("Link remoto copiado"); })
      .catch(function (e) { showToast("Erro ao copiar: " + e, 4000); });
  });

  // --- TURN Cloudflare (vídeo pela internet) ---
  function atualizarTurnUi(cfg) {
    var ativo = !!(cfg && cfg.cfTurnKeyId);
    els.turnState.textContent = ativo
      ? "TURN ativo — vídeo atravessa NATs via Cloudflare (grátis até 1.000 GB/mês)"
      : "TURN desativado — fora de casa conecta, mas a tela fica preta";
    els.turnState.style.color = ativo ? "#86efac" : "";
  }

  invoke("get_turn_config")
    .then(function (cfg) {
      els.cfTurnKeyId.value = cfg.cfTurnKeyId || "";
      els.cfTurnApiToken.value = cfg.cfTurnApiToken || "";
      atualizarTurnUi(cfg);
    })
    .catch(function (e) { console.warn("get_turn_config falhou:", e); });

  els.saveTurnBtn.addEventListener("click", function () {
    var keyId = els.cfTurnKeyId.value.trim();
    var apiToken = els.cfTurnApiToken.value.trim();
    if (!keyId && !apiToken) {
      showToast("Preencha Key ID e API token, ou deixe ambos vazios para desativar", 4000);
      return;
    }
    if (!keyId || !apiToken) {
      showToast("Key ID e API token andam juntos — preencha os dois", 4000);
      return;
    }
    els.saveTurnBtn.disabled = true;
    els.turnState.textContent = "Salvando e reiniciando o agente…";
    invoke("set_turn_config", { keyId: keyId, apiToken: apiToken })
      .then(function (msg) {
        showToast(msg, 5000);
        atualizarTurnUi({ cfTurnKeyId: keyId, cfTurnApiToken: apiToken });
      })
      .catch(function (e) {
        showToast("Falha ao salvar TURN: " + e, 5000);
        els.turnState.textContent = "TURN desativado";
      })
      .then(function () { els.saveTurnBtn.disabled = false; });
  });

  els.installDriverBtn.addEventListener("click", function () {
    invoke("install_driver")
      .then(function (msg) { showToast(msg, 5000); })
      .catch(function (e) { showToast(String(e), 4000); });
  });

  els.autostartToggle.addEventListener("change", function () {
    var enable = els.autostartToggle.checked;
    invoke("toggle_autostart", { enable: enable })
      .then(function (enabled) {
        showToast(enabled ? "Início automático ativado" : "Início automático desativado");
      })
      .catch(function (e) { showToast(String(e), 4000); });
  });

  els.restartBtn.addEventListener("click", function () {
    els.restartBtn.disabled = true;
    invoke("restart_server")
      .then(function (running) {
        showToast(running ? "Servidor reiniciado" : "Servidor parado");
      })
      .catch(function (e) { showToast(String(e), 4000); })
      .then(function () { els.restartBtn.disabled = false; });
  });

  els.toggleServerBtn.addEventListener("click", function () {
    var start = !(ultimoStatus && ultimoStatus.agent_running);
    els.toggleServerBtn.disabled = true;
    invoke("toggle_server", { start: start })
      .then(function (running) {
        showToast(running ? "Servidor iniciado" : "Servidor parado");
      })
      .catch(function (e) { showToast(String(e), 4500); })
      .then(function () { els.toggleServerBtn.disabled = false; });
  });

  // ---------- Painel de logs (polling enquanto aberto) ----------
  var logsTimer = null;
  function carregarLogs() {
    invoke("get_agent_logs").then(function (logs) {
      els.logsContent.textContent = logs.length ? logs.join("\n") : "(sem logs ainda)";
      els.logsContent.scrollTop = els.logsContent.scrollHeight;
    });
  }
  els.logsBtn.addEventListener("click", function () {
    els.logsPanel.classList.remove("hidden");
    carregarLogs();
    clearInterval(logsTimer);
    logsTimer = setInterval(carregarLogs, 2000);
  });
  els.closeLogsBtn.addEventListener("click", function () {
    els.logsPanel.classList.add("hidden");
    clearInterval(logsTimer);
    logsTimer = null;
  });

  // ---------- Polling principal ----------
  setInterval(refresh, 2000);
  refresh();
})();
