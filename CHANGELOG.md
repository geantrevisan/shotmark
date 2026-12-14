# Novidades do ShotMark

<!--
  Este arquivo é a fonte das notas de versão:
  - vai embutido no app (botão "Novidades" no editor e aviso depois de atualizar);
  - o workflow de release usa a seção da versão como texto da release no GitHub,
    que também aparece na janela de atualização automática.
  Formato: "## x.y.z — data", seguido de seções "### …" e itens "- …".
-->

## 1.2.0 — 14/12/2026

### Novidades
- **ShotMark no Linux e no macOS:** o app agora roda em Windows, Linux e macOS com a mesma interface. A captura, os atalhos globais, o OCR e a gravação usam os recursos nativos de cada sistema.
- **Linux:** captura de região, janela, elemento e tela inteira no X11, com atalhos globais (incluindo Print Screen) e detecção de botões e campos (AT-SPI). No Wayland a captura funciona pelo portal do sistema; como o Wayland não permite atalhos globais, crie um atalho para `ShotMark --capture`. O OCR usa o `tesseract` e a gravação em MP4 usa o `ffmpeg`, se estiverem instalados.
- **macOS:** captura com CoreGraphics, detecção de elementos pela Acessibilidade, OCR do próprio macOS (Vision) e atalhos globais. A tecla **F13** faz o papel do Print Screen. Na primeira vez, o macOS pede as permissões de **Gravação de Tela** e **Acessibilidade**.
- **Downloads novos:** pacotes `.tar.gz` para Linux (x64 e arm64, com `install.sh`) e `.zip` com o `ShotMark.app` para macOS (Apple Silicon e Intel). A atualização automática também funciona nesses pacotes.
- **Linha de comando:** `ShotMark --capture`, `--window` e `--fullscreen` pedem uma captura para o ShotMark que já estiver aberto, útil para criar atalhos no sistema.

### Mudanças
- A interface foi migrada para o Avalonia. A aparência continua a mesma, mas no Windows vale conferir atalhos, gravação e captura em monitores com escalas diferentes; se algo estiver estranho, o log fica em `%LocalAppData%\ShotMark\logs`.

## 1.1.0 — 19/10/2026

### Novidades
- **Atualização automática:** o ShotMark verifica uma vez por dia se há versão nova e avisa pela bandeja. As notas da versão aparecem antes de instalar, e nada é instalado sem você confirmar. Também dá para verificar na hora pelo menu da bandeja ou em **Configurações › Sobre**.
- **Novidades da versão:** botão **Novidades** no editor (e em Configurações › Sobre) mostra o que mudou. Depois de cada atualização, o ShotMark avisa que há novidades.
- **Telas de qualquer tamanho:** o editor abre do tamanho certo para o seu monitor e para a escala do Windows (125 %, 150 %…), e lembra a posição e o tamanho que você deixar.
- **Barra de ações sempre visível:** depois de selecionar uma área, a barra (Editar, Copiar, Salvar…) fica dentro do monitor, mesmo com seleção em tela cheia ou com monitores de tamanhos diferentes. Em telas pequenas, os botões aparecem só com ícone.

### Correções
- A tecla **Print Screen** não para mais de funcionar depois de editar capturas grandes.
- **Sair durante uma gravação** agora termina o vídeo direito (antes o MP4 podia ficar corrompido).
- **Capturar janela ativa** pelo menu da bandeja captura o programa, e não a barra de tarefas.
- A captura de **tela inteira** não deixa mais o editor escondido.
- Mudar o **tamanho da fonte** com texto e outras camadas selecionadas não fecha mais o editor com erro.
- A opção **Iniciar com o Windows** escolhida no instalador não é mais desligada na primeira execução.
- Abrir o ShotMark de novo (menu Iniciar, atalho) traz a janela que já está aberta para a frente.

## 1.0.0 — 18/10/2026

- Primeira versão: captura de região, janela, elemento, tela inteira e com rolagem; gravação em MP4 e GIF; editor com setas, textos, balões, passos, carimbos, lupa, pixelização, desfoque e holofote; camadas editáveis; OCR; biblioteca com busca; fixar na tela.
