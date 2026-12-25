//! Config persistida do host (painel) em `%APPDATA%\DualWebHost\config.json`.
//!
//! Hoje guarda as credenciais do Cloudflare Realtime TURN — sem TURN, a midia
//! WebRTC (UDP ponto-a-ponto) nao atravessa NATs cruzados e o acesso pela
//! internet fica com a tela preta (a sinalizacao WS pelo tunel funciona, o
//! video nunca chega). O painel salva KeyId + ApiToken aqui e o supervisor
//! repassa ao agente via variaveis de ambiente, que o config do .NET
//! (`Agent__CloudflareTurn__*`) vincula automaticamente a secao
//! `Agent:CloudflareTurn`.

use serde::{Deserialize, Serialize};
use std::path::PathBuf;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostConfig {
    /// TURN Key ID do dashboard Cloudflare (Realtime > TURN). Vazio = desligado.
    #[serde(default)]
    pub cf_turn_key_id: String,
    /// API token (Bearer) gerado junto ao TURN key.
    #[serde(default)]
    pub cf_turn_api_token: String,
}

fn appdata() -> Result<PathBuf, String> {
    std::env::var_os("APPDATA")
        .map(PathBuf::from)
        .ok_or_else(|| "APPDATA nao disponivel".to_string())
}

/// Config de quando o app se chamava SecondMonitor (ate a 1.0.11). So leitura:
/// vale enquanto o usuario nao salvar nada com o nome novo.
fn legacy_config_path() -> Result<PathBuf, String> {
    Ok(appdata()?.join("SecondMonitorHost").join("config.json"))
}

fn config_path() -> Result<PathBuf, String> {
    let dir = appdata()?.join("DualWebHost");
    std::fs::create_dir_all(&dir).map_err(|e| format!("falha ao criar {dir:?}: {e}"))?;
    Ok(dir.join("config.json"))
}

/// Le a config do disco; ausencia ou JSON invalido = config default (sem TURN).
pub fn load() -> HostConfig {
    let ler = |path: Result<PathBuf, String>| std::fs::read_to_string(path.ok()?).ok();
    ler(config_path())
        .or_else(|| ler(legacy_config_path()))
        .and_then(|text| serde_json::from_str(&text).ok())
        .unwrap_or_default()
}

pub fn save(config: &HostConfig) -> Result<(), String> {
    let path = config_path()?;
    let json = serde_json::to_string_pretty(config).map_err(|e| e.to_string())?;
    std::fs::write(&path, json).map_err(|e| format!("falha ao salvar {path:?}: {e}"))
}

/// Variaveis de ambiente a repassar ao processo do agente (padrao do .NET:
/// secao `Agent:CloudflareTurn:KeyId` -> `Agent__CloudflareTurn__KeyId`).
pub fn agent_env(config: &HostConfig) -> Vec<(String, String)> {
    let mut envs = Vec::new();
    let key_id = config.cf_turn_key_id.trim();
    let api_token = config.cf_turn_api_token.trim();
    if !key_id.is_empty() {
        envs.push(("Agent__CloudflareTurn__KeyId".to_string(), key_id.to_string()));
    }
    if !api_token.is_empty() {
        envs.push((
            "Agent__CloudflareTurn__ApiToken".to_string(),
            api_token.to_string(),
        ));
    }
    envs
}
