# Drive Virtual (FUSE) e Integração com Nautilus / Dolphin

> 🌐 **Idioma / Language:** **🇧🇷 Português (atual)** | [🇺🇸 English](en/VIRTUAL_DRIVE_SHELL.md)

Além da sincronização tradicional por pasta, o Custódia integra seu Google Drive diretamente ao gerenciador de arquivos do Linux por meio de **Drive Virtual sob demanda (`~/Custódia`)**, **emblemas visuais**, **atalhos na barra lateral** e **menus de contexto nativos** no Nautilus (GNOME Arquivos) e no Dolphin (KDE Plasma).

---

## 1. Drive Virtual FUSE (`~/Custódia`)

O `GoogleDriveVirtualFileSystem` monta uma árvore virtual em espaço de usuário via **FUSE (`fusermount3`)**, permitindo abrir pastas e arquivos na nuvem sem baixar o Drive inteiro antecipadamente para o disco.

### Estrutura montada por padrão (`AppPaths.DefaultVirtualDrivePath`)

Ao conectar uma conta e habilitar **Drive Virtual** em **Configurações**, o Custódia monta `~/Custódia` contendo até 3 diretórios principais:

| Pasta na raiz | Conteúdo | Leitura / Escrita |
| :--- | :--- | :--- |
| **`Meu Drive`** (`My Drive`) | Árvore completa do seu Google Drive pessoal | Leitura e escrita completas |
| **`Compartilhados comigo`** (`Shared with me`) | Itens compartilhados por terceiros com sua conta | Leitura (somente leitura na raiz compartilhada) |
| **`Drives compartilhados`** (`Shared drives`) | Todos os Shared Drives da conta (Google Workspace) | Raiz protegida (não cria novos Drives), escrita ativa dentro de cada Drive |

### Como funciona sob demanda (Cache e Staging)

- Listagens de pastas e metadados são buscados sob demanda na Google Drive API v3 sem consumir espaço em disco antecipado.
- Arquivos abertos têm cache temporário em `~/.cache/custodia/vfs-cache` e uploads de edição passam por área temporária segura em `~/.cache/custodia/vfs-staging` antes de enviar ao Google Drive.
- Requisitos do sistema: dispositivo `/dev/fuse` disponível e utilitário `fusermount3` (ou `fusermount`) instalado (`fuse3` no Fedora / Ubuntu / Debian / Arch).

---

## 2. Integração Nativa com Nautilus e KDE Dolphin

O `LinuxFileManagerIntegrationService` registra automaticamente recursos no gerenciador de arquivos do usuário (podendo ser ativados ou desativados individualmente em **Configurações**):

### Emblemas de status e Bookmarks

- **Emblemas instalados:** instalados em `~/.local/share/icons/hicolor/scalable/emblems/` (e em `/usr/share/icons/hicolor/scalable/emblems/` via `.deb`/`.rpm`):
  - `emblem-custodia-synced`: arquivo ou pasta sincronizada
  - `emblem-custodia-syncing`: transferência/sincronização em andamento
  - `emblem-custodia-paused`: pasta pausada
  - `emblem-custodia-error`: erro que requer atenção
- **Atalhos (Bookmarks):** adiciona entradas no painel lateral do gerenciador de arquivos (`~/.config/gtk-3.0/bookmarks` para GNOME Files/GTK e favoritos XDG para KDE/Dolphin) apontando para o Drive Virtual (`~/Custódia`) e pastas sincronizadas.

### Menu de contexto e IPC em tempo real

- **GNOME Arquivos (Nautilus):** extensão Python `custodia_nautilus.py` instalada em `/usr/share/nautilus-python/extensions/` (ou `~/.local/share/nautilus-python/extensions/`) usando `nautilus-python`.
- **KDE Dolphin:** `ServiceMenus` instalados em `/usr/share/kio/servicemenus/custodia.desktop` e `kservices5` (`~/.local/share/kio/servicemenus/`).
- **Ações disponíveis no clique direito:**
  - **Sincronizar agora** (`--shell-action sync %F`)
  - **Abrir no Google Drive** (`--shell-action open_drive %f`)
  - **Copiar link de compartilhamento** (`--shell-action copy_link %f`)
  - **Pausar / Retomar sincronização** (`--shell-action toggle_pause %F`)
  - **Mostrar no Custódia** (`--shell-action show_in_app %f`)

Para consultas instantâneas de status feitas pela extensão do Nautilus, o Custódia mantém um servidor IPC local de baixa latência (`FileManagerIpcServer`), evitando abrir novos processos a cada diretório aberto; via CLI também existe `--shell-status <caminho>` para diagnóstico direto.

---

## 3. Flags de linha de comando suportadas

| Flag | Finalidade |
| :--- | :--- |
| `--minimized` | Inicia o Custódia recolhido na bandeja do sistema (usado no autostart) |
| `--installer` / `--install` | Abre a janela gráfica de instalação/atualização integrada (`InstallerWindow`) |
| `--shell-action <acao> <caminhos...>` | Dispara ação de menu de contexto (`sync`, `open_drive`, `copy_link`, `toggle_pause`, `show_in_app`) na instância em execução |
| `--shell-status <caminho>` | Consulta o status de sincronização de um arquivo ou pasta sincronizada/virtual |
