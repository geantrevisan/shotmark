# ShotMark

[![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)](https://dotnet.microsoft.com/) ![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D6) ![Linux](https://img.shields.io/badge/Linux-X11%20%7C%20Wayland-FCC624) ![macOS](https://img.shields.io/badge/macOS-12%2B-000000) [![Release](https://img.shields.io/github/v/release/geantrevisan/shotmark)](https://github.com/geantrevisan/shotmark/releases/latest)


ShotMark é uma ferramenta de captura e anotação de tela para **Windows, Linux e macOS**, escrita em C# / .NET 8 com [Avalonia](https://avaloniaui.net/). A interface é uma só nos três sistemas; a captura, os atalhos globais, o OCR e a gravação usam os recursos nativos de cada um. O código foi escrito do zero, sem usar código ou recursos de nenhum produto comercial.

<p align="center">
  <img src="docs/demo.gif" alt="Demonstração do ShotMark: passos numerados, seta, balão, desfoque, carimbo e lupa" width="900">
</p>

<p align="center"><a href="docs/demo.mp4">▶ Ver o vídeo em MP4</a></p>

## Capturas de tela

| Seleção com barra de ações | Editor com camadas |
|---|---|
| ![Barra de ações após selecionar a área](docs/action-bar.png) | ![Editor com anotações e painel de camadas](docs/editor.png) |

<p align="center">
  <img src="docs/settings.png" alt="Configurações do ShotMark" width="640">
</p>

## Download

Baixe a versão mais recente em **[Releases](https://github.com/geantrevisan/shotmark/releases/latest)**:

| Arquivo | Sistema | Para quem |
|---|---|---|
| `ShotMark-Setup-<versão>.exe` | Windows | Instalador (recomendado): atalho no Menu Iniciar, opção de iniciar com o Windows e desinstalador. Não precisa de administrador. |
| `ShotMark-<versão>-win-x64-portable.zip` | Windows | Versão portátil: descompacte e execute `ShotMark.exe`. |
| `ShotMark-<versão>-linux-x64.tar.gz` / `-linux-arm64.tar.gz` | Linux | Descompacte e rode `./install.sh` (instala em `~/.local/share/ShotMark` e cria o atalho no menu; `./install.sh --remove` desinstala). Também dá para rodar `./ShotMark` direto. |
| `ShotMark-<versão>-macos-arm64.zip` / `-macos-x64.zip` | macOS | Descompacte e arraste o `ShotMark.app` para Aplicativos (arm64 = Apple Silicon, x64 = Intel). |

Não é preciso instalar o .NET: o executável já inclui tudo.

### Windows

Requer Windows 10 (1809+) ou Windows 11, 64 bits.

> Na primeira execução o Windows SmartScreen pode avisar "editor desconhecido", porque o executável não tem assinatura digital. Clique em **Mais informações → Executar assim mesmo**.

### Linux

Funciona em X11 (completo) e em Wayland (com limitações, veja abaixo). Pacotes opcionais:

| Pacote | Para quê |
|---|---|
| `ffmpeg` | Gravação de tela em MP4 (sem ele, só GIF) |
| `tesseract-ocr` + `tesseract-ocr-por` | Extrair texto (OCR) e busca por texto na biblioteca |
| `xdg-desktop-portal` (+ backend GNOME/KDE) ou `grim` | Captura no Wayland |
| `wl-clipboard` | Área de transferência no Wayland |
| `at-spi2-core` | Detecção de botões e campos (captura inteligente) |

```bash
sudo apt install ffmpeg tesseract-ocr tesseract-ocr-por wl-clipboard
```

- **Print Screen no GNOME/KDE:** o ambiente costuma reservar a tecla para a própria captura. Remova o atalho do sistema (GNOME: *Configurações › Teclado › Atalhos › Capturas de tela*; KDE: *Atalhos › Spectacle*) ou use **Ctrl+Shift+X**.
- **Wayland:** o Wayland não permite atalhos globais nem enxergar as janelas de outros programas. A captura usa o portal do sistema (pode pedir permissão) e a detecção de janelas/elementos fica desligada. Crie um atalho de teclado nas configurações do seu ambiente com o comando `~/.local/share/ShotMark/ShotMark --capture` (também aceita `--window` e `--fullscreen`); em *Configurações › Atalhos* o ShotMark mostra o comando com o caminho completo, pronto para copiar. Se o app já estiver aberto, o comando só pede a captura para ele. A gravação de tela só funciona no Wayland com o `grim` (até 10 quadros por segundo) e a captura com rolagem não funciona; para as duas, use uma sessão X11.
- A bandeja precisa de um ambiente com suporte a ícones de status (no GNOME, a extensão *AppIndicator*).

### macOS

Requer macOS 12 ou mais novo.

- O app não tem assinatura da Apple. Na primeira vez, clique com o botão direito no `ShotMark.app` › **Abrir** (ou rode `xattr -dr com.apple.quarantine /Applications/ShotMark.app`).
- Dê as permissões em *Ajustes do Sistema › Privacidade e Segurança*: **Gravação de Tela** (obrigatória para capturar) e **Acessibilidade** (detecção de elementos, captura com rolagem). Depois de conceder, abra o ShotMark de novo.
- Depois de uma atualização, o macOS pode ignorar as permissões antigas mesmo mostrando o ShotMark ativado. Nesse caso, selecione-o na lista, remova com o botão **–** e adicione o aplicativo de novo.
- Não existe tecla Print Screen no Mac: o ShotMark usa **F13** no lugar dela, além de **Ctrl+Shift+X**.
- O OCR usa o Vision do próprio macOS. Para gravar MP4 instale o `ffmpeg` (`brew install ffmpeg`); sem ele, só GIF.

## Compilar e executar

Precisa do [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) em qualquer um dos três sistemas.

```bash
dotnet build -c Release
dotnet run --project src/ShotMark
```

O projeto escolhe o alvo sozinho: no Windows compila `net8.0-windows10.0.19041.0` (com o backend Windows); no Linux e no macOS, `net8.0` (com os backends Linux e macOS). Para compilar a versão Windows a partir de outro sistema, use `-r win-x64 -p:EnableWindowsTargeting=true`.

Para gerar um executável único:

```bash
dotnet publish src/ShotMark -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
dotnet publish src/ShotMark -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish
dotnet publish src/ShotMark -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -o publish
```

`ShotMark arquivo.smk` (ou uma imagem) abre o arquivo no editor; é o que o *Abrir com* do sistema usa. Outras opções de linha de comando: `--tray` (abre só na bandeja), `--capture`, `--window`, `--fullscreen`, `--ocr` (copia o texto de uma área) e `--platform-test` (mostra o que o backend do sistema conseguiu detectar: monitores, janelas, OCR, gravação, atalhos).

## Configurações (engrenagem no editor, Ctrl+, ou menu da bandeja)

- **Geral**: iniciar com o sistema, iniciar na bandeja, abrir o editor ou só copiar e avisar após capturar, notificações.
- **Captura**: tecla Print Screen, Win+Shift+S (Windows), atraso padrão, incluir cursor, lupa, detecção inteligente.
- **Atalhos**: região, janela ativa, tela inteira, repetir última região, captura com atraso, copiar texto da tela — todos configuráveis.
- **Saída**: pasta da biblioteca, padrão de nome ({data} {hora} {ano} {mes} {dia}), salvar imagem automaticamente, formato PNG/JPG/BMP, qualidade JPG.
- **Editor**: cor, espessura e fonte iniciais.

## Recursos avançados

- Captura com atraso (3/5/10 s, com contagem regressiva) e **repetir última região** (menu da seta ao lado de *Tela inteira*, ou um atalho escolhido em Configurações › Atalhos).
- **Conta-gotas**: na seleção, a lupa mostra o #HEX do pixel; tecla **C** copia a cor.
- **Fixar na tela** (Ctrl+T): a imagem flutua por cima de tudo; arraste, roda = zoom, duplo clique/Esc fecha.
- **Alças de redimensionar** em setas, linhas, retângulos, elipses, pixelização, desfoque e holofote.
- Ferramentas **Desfoque** (U) e **Holofote** (G); **preenchimento** de retângulo/elipse e **opacidade** por camada.
- Menu **Imagem**: girar, espelhar, redimensionar, borda e sombra (as anotações acompanham).
- **Imprimir** (Ctrl+P).

## Novidades

- **Painel de Camadas** (à direita, como no Photoshop): cada anotação vira uma camada que pode ser mostrada/ocultada (olho), travada (cadeado), renomeada (F2 ou duplo clique), duplicada (Ctrl+D), reordenada (Ctrl+] / Ctrl+[) e excluída (Delete). Camadas ocultas não aparecem na exportação.
- **Print Screen em qualquer programa**: o ShotMark assume a tecla mesmo que a Ferramenta de Captura do Windows ou outro app tenha registrado. Pode ser desligado no menu da bandeja ("Usar a tecla Print Screen").
  - No Windows, **Win+Shift+S** também abre a seleção do ShotMark no lugar da Ferramenta de Captura (Configurações › Captura › *Usar Win+Shift+S*).
  - Print Screen: região/elemento · Alt+Print Screen: janela ativa · Shift+Print Screen: tela inteira
- **Captura inteligente**: ao passar o mouse, o ShotMark detecta botões, painéis, campos e listas (UI Automation no Windows, AT-SPI no Linux, Acessibilidade no macOS). A **roda do mouse** (ou ↑/↓) alterna entre elemento menor → maior → janela → monitor.
- Interface redesenhada: ícones vetoriais, tema escuro consistente, barras de rolagem e controles próprios.

## Versão 2 — edição, captura e organização

**Captura**
- **Barra de ações** depois de selecionar: alças para ajustar a área e botões Editar (E) · Copiar (C) · Salvar (S) · Fixar (F) · Texto (T) · Vídeo (V) · GIF (G) · Rolagem (R). Enter = editar, Ctrl+C = copiar, Ctrl+S = salvar, Esc = cancelar. Pode ser desligada em Configurações → Captura.
- **Copiar texto da tela**: o botão Texto reconhece o que está na área e copia (também no menu da bandeja, por atalho próprio ou com `--ocr`).
- **Cartão depois da captura**: miniatura no canto da tela com Editar, Salvar, Fixar e Texto, que pode ser arrastada para outros programas.
- **Gravação de tela em MP4** (H.264 do próprio Windows; `ffmpeg` no Linux e no macOS) **ou GIF animado**: contagem de 3 s, moldura vermelha na área, barra com tempo, Pausar, Parar e Cancelar. A moldura e a barra não aparecem no vídeo. Print Screen durante a gravação também para. Arquivos em `Biblioteca\Gravações`.
- **Captura com rolagem**: selecione a área que rola; o ShotMark rola com a roda do mouse e junta tudo numa imagem longa.

**Edição**
- Texto editado direto na imagem (duplo clique), com fonte, negrito e itálico.
- **Balão com ponteiro** (arraste a ponta), **lupa** (M), **carimbos** (S: ✓ ✗ ⚠ ℹ ? ★).
- Setas **curvas** (alça do meio), **duas pontas** e **tracejadas**.
- **Seleção múltipla** com retângulo, Shift/Ctrl+clique e Ctrl+A; copiar/colar camadas (Ctrl+C / Ctrl+V); reiniciar numeração dos passos.

**Organização**
- Busca na biblioteca por nome, data **e texto dentro das imagens** (OCR automático).
- Seleção múltipla e exclusão em lote na biblioteca.
- Exportar **PDF**, **copiar como arquivo** e **arrastar a imagem** (botão de alça) para outros apps.

**Confiabilidade**
- Log de erros em `%LocalAppData%\ShotMark\logs\shotmark.log` (Windows), `~/.local/share/ShotMark/logs/shotmark.log` (Linux) ou `~/Library/Application Support/ShotMark/logs/shotmark.log` (macOS).
- Correção da seleção em monitores com escalas diferentes.

## Como usar

O ShotMark fica na bandeja do sistema (ícone azul).

| Ação | Atalho |
|---|---|
| Capturar região / elemento / janela | **Print Screen**, **Win+Shift+S** (só no Windows) ou **Ctrl+Shift+X** (ou clique no ícone da bandeja) |
| Capturar janela ativa | **Alt+Print Screen** |
| Capturar todas as telas | **Shift+Print Screen** |

Em **Configurações › Atalhos** dá para trocar o **Ctrl+Shift+X** e criar atalhos próprios para janela ativa, tela inteira, repetir última região, captura com atraso e copiar texto da tela. Numa instalação nova eles vêm vazios, para não tomar teclas de outros programas (o Ctrl+Shift+F, por exemplo, é a busca global do VS Code).

**Na sobreposição de captura**
- Arraste para selecionar uma região.
- Clique sem arrastar para capturar a janela ou o monitor sob o cursor.
- Com a área selecionada, as **setas** movem 1 px (**Ctrl** = 10 px) e **Shift+setas** redimensionam. Ao arrastar, **Espaço** move a área e **Shift** faz um quadrado.
- **Enter** captura o monitor inteiro, **Ctrl+A** captura todas as telas e **Esc** (ou o botão direito) cancela.
- Uma lupa mostra os pixels e as coordenadas sob o cursor.

> No Windows 11 a tecla Print Screen costuma estar reservada para a Ferramenta de Captura. Para liberá-la, desative *Configurações → Acessibilidade → Teclado → "Usar a tecla Print Screen para abrir a captura de tela"*, ou use **Ctrl+Shift+X**. Desativá-la também é preciso para capturar com Print Screen enquanto o programa em primeiro plano roda como administrador (Gerenciador de Tarefas, instaladores…): o Windows não deixa o ShotMark ver as teclas dele. Pelo mesmo motivo, o Win+Shift+S abre a Ferramenta de Captura nessa situação.

**No editor**

| Ferramenta | Tecla |
|---|---|
| Selecionar / mover | V |
| Seta (Shift = 45°) | A |
| Linha | L |
| Retângulo (Shift = quadrado) | R |
| Elipse (Shift = círculo) | E |
| Caneta | P |
| Marca-texto | H |
| Texto | T |
| Balão de texto | C |
| Passos numerados | N |
| Tarja (a forma mais segura de ocultar dados) | O |
| Pixelizar (mosaico que não usa os dados escondidos) | B |
| Desfocar (só efeito visual, não protege dados) | U |
| Recortar (Enter aplica, Esc cancela) | X |

Outros atalhos:
- **Ctrl+Z / Ctrl+Y**: desfazer / refazer
- **Ctrl+C**: copiar a imagem com as anotações
- **Ctrl+V**: colar uma imagem como nova captura
- **Ctrl+S**: salvar
- **Ctrl+E**: exportar
- **Ctrl+O**: abrir
- **Delete**: excluir a anotação selecionada
- **Setas**: mover a seleção (Shift = 10 px)
- **Ctrl+roda do mouse**: zoom no ponto do cursor; **Ctrl+0** ajusta à janela e **Ctrl+1** volta a 100%
- **Espaço + arrastar** ou **botão do meio**: mover a imagem ampliada
- **Ctrl+Page Up / Ctrl+Page Down** (ou Ctrl+] / Ctrl+[): trazer a camada para a frente / enviar para trás
- Duplo clique em um texto (com a ferramenta Selecionar) para editá-lo
- Arraste imagens ou arquivos `.smk` para a janela para abri-los

O botão **Extrair texto (OCR)** usa o OCR do sistema: `Windows.Media.Ocr` no Windows, Vision no macOS e o `tesseract` no Linux. O texto reconhecido é copiado para a área de transferência. O que estiver coberto por pixelização, desfoque ou uma forma preenchida não é lido, nem aqui nem na busca da biblioteca.

## Onde ficam as capturas

Toda captura é salva automaticamente em `Imagens\ShotMark` (`~/Pictures/ShotMark` no Linux e no macOS) como projeto `.smk`, e as anotações continuam editáveis. O `.smk` é um ZIP com:

- `image.png`: a imagem original
- `document.json`: as anotações (formato JSON versionado)
- `preview.png`: uma miniatura com as anotações aplicadas

> O `.smk` guarda a imagem original, inclusive o que está sob uma tarja ou pixelização, para continuar editável. Para compartilhar, use **Copiar** ou **Exportar**: nessas imagens o conteúdo coberto não existe mais.

Para gerar um PNG/JPG final, use **Exportar** ou **Copiar**.

> Se outro programa de captura (Snagit, Ferramenta de Captura, ShareX…) estiver aberto, ele pode já ter registrado esses atalhos. Nesse caso o ShotMark avisa pela bandeja quais teclas não conseguiu registrar.

## Gerar o instalador

- **Windows (local):** `build-installer.cmd 1.4.0` gera em `dist\` o ZIP portátil, o `SHA256SUMS.txt` e, se o [Inno Setup 6](https://jrsoftware.org/isinfo.php) estiver instalado (`winget install JRSoftware.InnoSetup`), o `ShotMark-Setup-1.4.0.exe`.
- **Linux / macOS (local):** `./build-unix.sh 1.4.0 linux-x64` gera `dist/ShotMark-1.4.0-linux-x64.tar.gz`; `./build-unix.sh 1.4.0 osx-arm64` (rodando num Mac) gera `dist/ShotMark-1.4.0-macos-arm64.zip` com o `ShotMark.app`. Com `CODESIGN_IDENTITY="nome do certificado"`, o app é assinado com ele em vez da assinatura ad-hoc, e as permissões do macOS sobrevivem às atualizações.
- **GitHub (automático):** ao enviar uma tag de versão, o GitHub Actions compila nos três sistemas, gera o instalador do Windows, os pacotes de Linux (x64 e arm64) e macOS (Apple Silicon e Intel) e os checksums, e publica a release:

```
git tag v1.4.0
git push origin v1.4.0
```

Antes de criar a tag, escreva a seção da versão no [`CHANGELOG.md`](CHANGELOG.md): ela vira o texto da release no GitHub, aparece na janela de atualização e no botão **Novidades** do app.

O script do instalador fica em `installer/ShotMark.iss` e os workflows em `.github/workflows/`. O empacotamento de Linux/macOS fica em `build-unix.sh`, `installer/linux` e `installer/macos`. A atualização automática depende dos nomes dos arquivos na release (`ShotMark-Setup-x.y.z.exe`, `ShotMark-x.y.z-win-x64-portable.zip`, `ShotMark-x.y.z-linux-<arq>.tar.gz`, `ShotMark-x.y.z-macos-<arq>.zip`, `SHA256SUMS.txt`).

## Atualizações automáticas

Uma vez por dia (e em **Configurações › Sobre › Verificar agora** ou no menu da bandeja), o ShotMark consulta a última release de `github.com/geantrevisan/shotmark`. Se a tag for mais nova que a versão em uso, ele avisa pela bandeja e mostra as notas da release.

- **Instalado pelo Setup:** baixa o `ShotMark-Setup-x.y.z.exe`, roda o instalador em modo silencioso (mesma pasta e mesmo modo de instalação); ele fecha o ShotMark, troca os arquivos e o abre de novo. O ícone da área de trabalho e a inicialização com o Windows ficam como você deixou.
- **Versão portátil (ZIP) e Linux:** baixa o pacote, confere se a nova versão abre neste computador e troca os arquivos depois que o ShotMark fecha, reabrindo em seguida. Se algo falhar no meio (disco cheio, arquivo em uso), a versão anterior é mantida e o ShotMark avisa.
- **macOS:** baixa o pacote da sua arquitetura e troca o `ShotMark.app` depois que o ShotMark fecha, reabrindo em seguida.
- O download é conferido com o `SHA256SUMS.txt` da release; sem ele (ou se não bater), nada é instalado. Rascunhos e pré-releases são ignorados.
- Nada é instalado sem confirmação. "Pular esta versão" deixa de avisar sobre ela, e a verificação automática pode ser desligada em Configurações › Sobre.

## Compilar com um clique

No Windows, `build.cmd` fecha o ShotMark que estiver aberto, compila em Release, grava a saída em `build.log` e abre o app se a compilação passar.

## Diagnóstico

Em qualquer sistema, `ShotMark --platform-test` mostra um relatório do que o backend detectou. No Windows, para registrar quais janelas a captura detecta, crie um arquivo vazio `debug.flag` ao lado do `ShotMark.exe`. A cada captura ele grava `regions-debug.txt` na mesma pasta. Apague o `debug.flag` para desligar.

## Estrutura do código

```
src/ShotMark/
  Program.cs, App.axaml(.cs)  Inicialização, bandeja, atalhos globais, fluxo de captura, instância única
  Platform/
    IPlatform.cs            Contrato com o sistema (captura, janelas, elementos, atalhos, OCR, vídeo, área de transferência)
    PlatformFactory.cs      Escolhe o backend do sistema atual
    Windows/                Win32/GDI, UI Automation, Windows.Media.Ocr, Media Foundation
    Linux/                  X11 (XShm, EWMH, XGrabKey), Wayland (portal/grim), AT-SPI, tesseract, ffmpeg
    Mac/                    CoreGraphics, Acessibilidade (AX), Carbon, Vision, ffmpeg
  Capture/
    ScreenCapturer.cs       Captura + regiões de janelas/monitores (sobre o IPlatform)
    CaptureOverlay.cs       Sobreposição de seleção com lupa e barra de ações
    ScreenRecorder.cs       Gravação MP4/GIF
    ScrollCapture.cs        Captura com rolagem
  Core/
    Annotations.cs          Modelos de anotação (render + hit-test + JSON polimórfico)
    CaptureDocument.cs      Documento e formato .smk
    ImageUtil.cs            Normalização, recorte, achatamento, exportação
    EditHistory.cs          Desfazer/refazer por snapshots
    Library.cs              Biblioteca em Imagens/ShotMark
  Editor/
    EditorWindow.axaml(.cs) Janela do editor
    EditorCanvas.cs         Superfície de desenho e gestos do mouse
    SettingsWindow.axaml    Configurações
  Services/                 Log, atualização automática, impressão, área de transferência de texto
  UI/                       Ícones, avisos, janela fixada, moldura de gravação, diálogos
```

## Próximos passos sugeridos

- Áudio (microfone/sistema) nas gravações
- Editor de vídeo (cortar início/fim)
- Compartilhamento (e-mail, nuvem, link)
- Assinatura de código (Windows e Apple) e notarização no macOS
- Atalhos globais no Wayland pelo portal `GlobalShortcuts`

## Autor

**Gean Fioramonte Trevisan**

- LinkedIn: [br.linkedin.com/in/geanfioramonte](https://br.linkedin.com/in/geanfioramonte)
- GitHub: [github.com/geantrevisan](https://github.com/geantrevisan)
