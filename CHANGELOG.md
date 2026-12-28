# Novidades do ShotMark

<!--
  Este arquivo é a fonte das notas de versão:
  - vai embutido no app (botão "Novidades" no editor e aviso depois de atualizar);
  - o workflow de release usa a seção da versão como texto da release no GitHub,
    que também aparece na janela de atualização automática.
  Formato: "## x.y.z — data", seguido de seções "### …" e itens "- …".
-->

## 1.4.0 — 28/12/2026

### Novidades
- **Win+Shift+S abre o ShotMark:** no Windows, o atalho da Ferramenta de Captura agora abre a seleção do ShotMark. Para devolvê-lo ao Windows, desligue **Usar Win+Shift+S** em Configurações › Captura. Com um programa aberto como administrador na frente, o atalho continua sendo do Windows.

## 1.3.0 — 28/12/2026

### Novidades
- **Tarja (O):** cobre dados sensíveis com um retângulo sólido, que não pode ser desfeito na imagem copiada ou exportada.
- **Copiar texto da tela:** botão **Texto** (tecla T) depois de selecionar a área. Também no menu da bandeja, com um atalho à sua escolha em Configurações › Atalhos, ou com `ShotMark --ocr`.
- **Cartão depois da captura:** ao copiar sem abrir o editor, uma miniatura aparece no canto com **Editar**, **Salvar**, **Fixar** e **Texto**. Arraste a miniatura para outro programa para entregar a imagem como arquivo.
- **Seleção pelo teclado:** setas movem a área 1 px (Ctrl = 10 px) e Shift+setas redimensionam. Ao arrastar, Espaço move a área e Shift faz um quadrado. Os botões da barra também têm teclas.
- **Biblioteca inteira:** o editor mostra e pesquisa todas as capturas, e não só as 300 mais recentes.
- **Recorte com alças:** ajuste a área antes de aplicar com Enter; Esc cancela.
- **Zoom no ponto do cursor**, e Espaço ou botão do meio para mover a imagem. 100% agora é um pixel da imagem para cada pixel da tela, sem borrar em monitores com escala.
- **Abrir com o ShotMark:** arquivos `.smk` e imagens abrem direto no editor.

### Privacidade
- **Pixelizar não é mais reversível:** o mosaico não usa nada do que está embaixo dele. O Desfocar continua sendo só um efeito visual; para esconder dados, use Tarja ou Pixelizar.
- **A área de transferência acompanha a edição na hora:** colar logo depois de esconder um dado podia entregar a imagem original.
- **A busca não guarda texto escondido** por tarja, pixelização ou desfoque.
- **Nada escapa pelas bordas:** a lupa e o redimensionamento da imagem não mostram mais nem uma linha do que está por baixo de uma tarja ou pixelização.
- O texto de partes recortadas também sai da busca, inclusive nas capturas feitas em versões anteriores.
- Os projetos `.smk` guardam a imagem original para continuarem editáveis: para compartilhar, use Copiar ou Exportar. Um projeto com tarja só abre na versão 1.3.0 ou mais nova.

### Correções na captura
- **Captura com rolagem:** não repete linhas em tabelas e listas, não para em trechos em branco e, se algo falhar no meio, entrega o que já foi capturado.
- **Gravação:** uma falha passageira (bloqueio de tela, pedido de administrador) não encerra mais o vídeo em silêncio, e erros aparecem na hora. Áreas muito grandes são reduzidas para caber no formato do vídeo, e se o MP4 não estiver disponível o ShotMark oferece gravar em GIF.
- **GIF** com o tempo certo entre os quadros e arquivos menores.
- **Salvar e Fixar** na barra de ações também guardam a captura na biblioteca.
- **Capturar pelo editor** esconde o editor e o traz de volta depois.
- **Contagem regressiva** pode ser cancelada com Esc, um clique ou o atalho.
- As alças da seleção seguem o mouse com exatidão e chegam até a borda da tela.
- A imagem fixada abre exatamente sobre a área capturada.

### Correções no editor
- **Falha ao salvar não perde mais o trabalho:** o ShotMark tenta de novo sozinho, avisa e oferece salvar em outro lugar.
- Cor, tamanho, fonte, negrito e itálico valem para o texto que está sendo digitado, e clicar fora só termina o texto.
- Copiar com camadas selecionadas leva a imagem para os outros programas.
- O que você copiou em outro programa não é mais substituído pela imagem em edição.
- Delete, setas e Ctrl+A na biblioteca agem nas capturas, e não no desenho.
- Com as Configurações abertas, as teclas não mexem mais no desenho.
- As dicas dos botões não abrem mais em cima do mouse perto da borda da tela, onde impediam o clique.
- Redimensionar a imagem não desloca mais textos e balões, e fotos de celular abrem na posição certa.
- A barra de ferramentas cabe em telas pequenas, com as Configurações sempre visíveis.
- O histórico de desfazer usa muito menos memória.

### Windows
- **Print Screen com um programa de administrador na frente** agora funciona, se a Ferramenta de Captura do Windows não estiver usando a tecla.
- **Atualização mais segura:** nada é instalado sem conferir o arquivo, um download parado é interrompido e, se a troca falhar, a versão anterior é mantida e aberta de novo. Fechar a janela durante o preparo cancela a atualização.
- **A atualização respeita suas escolhas:** não recria o ícone da área de trabalho nem religa "Iniciar com o Windows".
- Gravar um atalho em Configurações não dispara mais capturas, e atalhos repetidos são avisados.
- O texto copiado continua disponível depois de fechar o ShotMark, e o OCR lê capturas longas sem reduzir o texto.
- Instalações novas usam só Print Screen e Ctrl+Shift+X; quem já usa o ShotMark mantém os atalhos atuais.

### Linux e macOS
- **Wayland:** a captura recusada mostra um aviso em vez de uma imagem preta, e as Configurações trazem os comandos prontos para criar os atalhos no sistema.
- Imagens de qualquer tamanho podem ser copiadas no X11.
- Encerrar a sessão salva as edições e termina a gravação em andamento.
- **Linux:** arrastar a imagem do editor para outro programa funciona, e Extrair texto responde mesmo enquanto capturas antigas são indexadas.
- Os arquivos temporários ficam em uma pasta só sua, e não na pasta pública do sistema.

## 1.2.1 — 26/12/2026

### Correções
- **Atalho que parava de funcionar:** com a janela **Salvar** aberta (ou escondida atrás de outra), nenhum atalho de captura respondia. Agora os atalhos continuam funcionando, e essa janela abre na frente das outras.
- **Seleção esquecida aberta:** se a tela de seleção ficou aberta fora da vista, o atalho abre uma seleção nova em vez de não fazer nada.
- **Print Screen no Windows:** o Windows pode desligar em silêncio a captura da tecla depois de muito tempo de uso, suspensão ou lentidão. O ShotMark agora a religa sozinho a cada 10 segundos.
- **Atalho ocupado por outro programa:** o ShotMark tenta de novo a cada 20 segundos e assume o atalho quando ele for liberado, sem precisar reabrir.
- **Print Screen segurado** não dispara mais várias capturas.
- **Programa travado em primeiro plano** (Windows) não trava mais o ShotMark junto.
- As configurações e o índice de busca são gravados de forma segura: uma queda de energia não apaga mais os atalhos personalizados.

### Desempenho
- **Seleção mais rápida:** os atalhos não esperam mais uma pausa fixa antes de capturar a tela.
- **Sem travadas ao capturar e editar:** compactar a imagem, copiar, salvar, exportar e reconhecer texto agora acontecem em segundo plano.
- **Copiar ficou mais rápido:** a imagem é compactada uma vez só, e de forma mais leve. Os arquivos da biblioteca podem ficar um pouco maiores.
- **Menos memória:** o ShotMark devolve memória ao sistema pouco depois da última captura, e a gravação de vídeo tem um limite para a fila de quadros.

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
