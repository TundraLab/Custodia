# Acesso pelo Celular (E2EE), App Android e Ponte Relay

> 🌐 **Idioma / Language:** **🇧🇷 Português (atual)** | [🇺🇸 English](en/MOBILE_RELAY.md)

O Custódia permite monitorar e controlar a sincronização do seu computador Linux pelo celular ou tablet Android com **criptografia de ponta a ponta (E2EE)**, sem enviar arquivos, pastas ou credenciais OAuth2 para servidores intermediários.

---

## 1. Como funciona a arquitetura Zero-Knowledge

```text
  Custódia Desktop (Linux) ──[WSS + AES-256-GCM]──▶ custodia-relay (relay.tundralab.com.br)
                                                            │
  Custódia Mobile (Android) ◀──[WSS + AES-256-GCM]──────────┘
```

- **Sem acesso aos arquivos:** o servidor Relay (`server/custodia-relay`) apenas encaminha envelopes criptografados entre o PC e os celulares pareados.
- **Identidade e chaves locais:**
  - Cada sessão de pareamento gera um segredo raiz aleatório de 32 bytes e um código de confirmação de **8 dígitos**, com validade de **5 minutos** (`PairingTtl = 5 min`).
  - Após a confirmação, PC e celular derivam uma chave dedicada por dispositivo usando criptografia autenticada **AES-256-GCM** (nonce de 12 bytes e tag de autenticação de 16 bytes) com janela anti-replay (`ReplayWindow = 10 min`).
  - Os comandos permitidos são estritamente de controle e status: status da conta, lista de pastas, fila de transferências, sincronizar agora, pausar/retomar pasta, alternar conta Google ativa e sincronizar preferência de idioma/tema/cor.

---

## 2. Como parear seu celular ou tablet no Desktop

1. No **Custódia Desktop**, acesse **Configurações > Acesso pelo celular**.
2. Leia o aviso de privacidade e aceite o termo de uso da ponte criptografada.
3. Clique em gerar código de pareamento:
   - O aplicativo exibe um **QR Code exclusivo** (com botão **Ampliar QR** para telas pequenas ou distância maior) válido por **5 minutos**.
   - Se vencer ou quiser invalidar o código atual, clique em gerar/rotacionar novo QR Code.
4. No **Custódia Mobile (Android)**:
   - Na primeira execução, escolha o idioma (**Português (Brasil)** ou **English**) e aceite os **Termos de Uso e Privacidade**.
   - Aponte a câmera para o QR Code circular exibido no PC (ou cole o código manualmente).
   - Assim que o computador reconhecer a leitura, o Desktop exibirá um **código numérico de 8 dígitos** com animação de verificação: digite os 8 dígitos no celular para concluir o pareamento.
5. Após pareado, a nova aba **Telefone** aparece automaticamente na barra lateral do Desktop mostrando:
   - Status em tempo real da conexão com o Relay (`relay.tundralab.com.br`).
   - Lista de aparelhos pareados (identificando automaticamente celular ou tablet) com opção de revogar individualmente.
   - Resumo sincronizado de pastas e transferências.

---

## 3. Recursos do App Android (`Custodia Mobile`)

- **Compatibilidade:** Android 8.0+ (`minSdk 26`, `targetSdk 36`).
- **Múltiplos PCs pareados:** alterne facilmente entre vários computadores conectados pelo seletor no topo do painel ou escaneie um novo QR Code sem perder o pareamento anterior.
- **Modo PC desconectado:** quando o computador estiver desligado ou em suspensão, o app exibe uma tela dedicada com botão de reconexão manual, troca de PC e retomada automática em segundo plano quando o computador voltar.
- **Sincronização bidirecional de aparência:** alternar idioma (PT/EN), tema (**Escuro**, **Claro** ou **Sistema**) ou cor de destaque (6 paletas) nas configurações sincroniza automaticamente com o Desktop.
- **Controle de notificações e bateria:**
  - Escolha entre **Ativas com som**, **Silenciar só o som** (barra silenciosa) ou **Silenciar geral**.
  - Nas configurações (ícone da engrenagem), há atalho para liberar o app da otimização de bateria do Android (`REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`) mantendo o monitoramento ativo em segundo plano (`CustodiaMonitorService`).
- **Pop-up Sobre:** dentro do menu da engrenagem, **Sobre o Custódia** abre em pop-up com a versão instalada, informações da TundraLab e links para GitHub, site oficial, Política de Privacidade, Termos de Uso e Google API User Data Policy.

### Widgets nativos na tela inicial (3 tamanhos)

O app instala **3 widgets interativos** compatíveis com temas Claro e Escuro do sistema:

| Widget | Foco | Ações rápidas |
| :--- | :--- | :--- |
| **Custódia · Compacto** | Barra minimalista | Status online/sync, próxima conta (`>`) e sincronizar em 1 toque |
| **Custódia · Painel** | Painel completo | Status do PC, conta ativa, barra de cota, troca de conta, atualizar e sincronizar |
| **Custódia · Nuvem** | Armazenamento | Percentual usado e espaço livre no Google Drive, troca de conta e sync rápido |

---

## 4. Rodando seu próprio Relay (`server/custodia-relay`)

Por padrão, quando o campo de servidor fica em branco nas Configurações, o Custódia utiliza a ponte oficial `https://relay.tundralab.com.br`. Caso prefira hospedar seu próprio Relay em uma VPS ou rede interna:

1. Use o projeto em `server/custodia-relay` (`Custodia.Relay.csproj`, .NET 10) com o `docker-compose.yml` fornecido:
   - Roda em container `read_only`, `cap_drop: ALL`, `no-new-privileges: true`, limite padrão `192m` RAM e `0.5` CPU.
   - Expõe em loopback `127.0.0.1:8787` para ficar atrás de um proxy reverso TLS (Nginx / Caddy).
2. Variáveis de ambiente suportadas:
   - `PORT` (padrão `8787`)
   - `MAX_HOSTS` (padrão `500` PCs simultâneos)
   - `MAX_CLIENTS` (padrão `2000` conexões móveis simultâneas)
3. Rotas expostas pelo Relay:
   - `GET /`: página de status e verificação.
   - `GET /health`: healthcheck JSON (`{"ok": true, "service": "custodia", "utc": ...}`).
   - `WS /ws/host`: WebSocket para conexão dos PCs Desktop (autenticação por assinatura HMAC + timestamp).
   - `WS /ws/client`: WebSocket para conexão dos dispositivos móveis Android.
4. Informe a URL `https://seu-relay.exemplo.com` em **Configurações > Acesso pelo celular** no Desktop antes de gerar o QR Code.
