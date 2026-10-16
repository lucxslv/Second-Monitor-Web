# Documento de Escopo e Planejamento Técnico — Versão 1.0

## 1. Visão Geral
O objetivo deste projeto é desenvolver uma solução que permita utilizar um Chromebook como segundo monitor de um computador com Windows 11, acessando a tela pelo navegador sem instalar aplicativos ou extensões nativas no Chromebook.

O objetivo final é criar uma extensão real da área de trabalho do Windows na qual o usuário possa arrastar janelas entre as telas, mover o cursor de maneira natural e interagir com programas exibidos no Chromebook.

## 2. Objetivos Principais
- Permitir que o Windows reconheça uma tela adicional virtual.
- Exibir essa tela no navegador do Chromebook.
- Permitir que janelas sejam arrastadas do monitor principal para a tela virtual.
- Transmitir imagem com equilíbrio entre qualidade visual e latência (`1280 × 720` @ ~`30 FPS` como meta inicial).
- Receber comandos de mouse e teclado a partir do Chromebook (M2).
- Suportar dispositivos conectados à mesma rede (LAN) e dispositivos em redes diferentes (via STUN/TURN e túneis seguros).
- Implementar autenticação forte (PIN de uso único + token de sessão CSPRNG + rate-limiting por IP e global), criptografia (DTLS-SRTP / WSS) e revogação imediata de acesso.
- Permitir inicialização automática opcional do Agente Windows após configuração autorizada.

## 3. Etapas de Desenvolvimento
1. **Etapa 1 (M1) — Prova de conceito de transmissão:** Captura de tela do Windows, sinalização autenticada, WebRTC, reprodução no navegador do Chromebook, coleta de métricas separadas por estágio e investigação do monitor virtual.
2. **Etapa 2 (M2) — Interação remota:** Canal de controle autenticado para mouse e teclado, mapeamento de coordenadas e proteção contra teclas presas em desconexões.
3. **Etapa 3 (M3) — Investigação e implementação do monitor virtual:** Seleção e integração da solução Indirect Display Driver (IDD).
4. **Etapa 4 (M4) — Integração da tela virtual:** Captura dedicada do monitor virtual com arraste de janelas e interação completa.
5. **Etapa 5 (M5) — Otimização e robustez:** Ajustes dinâmicos de bitrate/resolução, reconexão avançada e testes prolongados.
6. **Etapa 6 (M6) — Distribuição e experiência de uso:** Configuração inicial simplificada, inicialização automática opcional e encerramento seguro.

## 4. Fora de Escopo da Versão 1.0
- Transmissão de áudio do computador.
- Múltiplos monitores virtuais simultâneos.
- Aplicativo nativo para Android ou ChromeOS.
- Transferência de arquivos ou controle de múltiplas máquinas.
- Suporte avançado a HDR ou sincronização de cores.
- Distribuição automatizada de drivers sem confirmação e permissões adequadas.
