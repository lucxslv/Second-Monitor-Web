; O app se chamava SecondMonitor ate a 1.0.11. Para o Windows, DualWeb e outro
; programa: sem isto os dois ficariam instalados lado a lado, disputando a porta
; 5000 e o inicio com o Windows. Os dados do usuario (%APPDATA%) nao sao tocados;
; o agente e o painel os copiam na primeira execucao.

!define ANTIGO_NOME "SecondMonitor"
!define ANTIGO_EXE "second-monitor-desktop-host.exe"
!define ANTIGO_UNINST "Software\Microsoft\Windows\CurrentVersion\Uninstall"
!define ANTIGO_RUN "Software\Microsoft\Windows\CurrentVersion\Run"

Var AntigoDir
Var AntigoRun

!macro NSIS_HOOK_PREINSTALL
  ; O desinstalador antigo apaga este valor: guarda antes para religar depois.
  ReadRegStr $AntigoRun HKCU "${ANTIGO_RUN}" "${ANTIGO_NOME}"

  ; 1. Instalado pelo .exe
  ReadRegStr $AntigoDir HKLM "Software\secondmonitor\${ANTIGO_NOME}" ""
  ${If} $AntigoDir != ""
  ${AndIf} ${FileExists} "$AntigoDir\uninstall.exe"
    ; Aberto? Pede para fechar (Cancelar interrompe a instalacao).
    !insertmacro CheckIfAppIsRunning "$AntigoDir\${ANTIGO_EXE}" "Second Monitor"
    DetailPrint "Removendo o Second Monitor, nome antigo do DualWeb..."
    ; _?= faz o desinstalador rodar no lugar, para o ExecWait esperar de verdade;
    ; em troca, ele nao consegue apagar a si mesmo nem a pasta.
    ClearErrors
    ExecWait '"$AntigoDir\uninstall.exe" /S _?=$AntigoDir' $0
    ${IfNot} ${Errors}
    ${AndIf} $0 = 0
      Delete "$AntigoDir\uninstall.exe"
      RMDir "$AntigoDir"
    ${EndIf}
  ${EndIf}

  ; 2. Instalado pelo .msi (pode coexistir com o .exe, na mesma pasta)
  StrCpy $1 0
  antigo_proximo:
    EnumRegKey $2 HKLM "${ANTIGO_UNINST}" $1
    StrCmp $2 "" antigo_fim
    IntOp $1 $1 + 1
    ReadRegStr $3 HKLM "${ANTIGO_UNINST}\$2" "DisplayName"
    StrCmp $3 "${ANTIGO_NOME}" 0 antigo_proximo
    StrCpy $4 $2 1
    StrCmp $4 "{" 0 antigo_proximo
    DetailPrint "Removendo o Second Monitor instalado pelo .msi..."
    ExecWait 'msiexec.exe /x $2 /qn /norestart' $0
    ; Removida, a chave some e as seguintes andam uma posicao para tras.
    ${If} $0 = 0
    ${OrIf} $0 = 3010
      IntOp $1 $1 - 1
    ${EndIf}
    Goto antigo_proximo
  antigo_fim:
!macroend

!macro NSIS_HOOK_POSTINSTALL
  ${If} $AntigoRun != ""
    WriteRegStr HKCU "${ANTIGO_RUN}" "${PRODUCTNAME}" "$INSTDIR\${MAINBINARYNAME}.exe"
    DeleteRegValue HKCU "${ANTIGO_RUN}" "${ANTIGO_NOME}"
  ${EndIf}
!macroend
