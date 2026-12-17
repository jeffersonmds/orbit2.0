# CLAUDE.md

## O que é

Orbit 2.0: uma "ilha" estilo Dynamic Island (inspirada no Hitodama) no topo central da tela do
Windows. WPF .NET 10. Em repouso é uma pílula vazia; expande para um painel com abas. Spec:
`docs/superpowers/specs/2026-10-15-orbit2-design.md`. Sucessor do Orbit 1.0 (`C:\repos\orbit1.0`).

Código, comentários e commits são em **português**.

## Comandos

```bash
dotnet build                              # app + testes (Orbit.slnx)
dotnet run --project Orbit                # roda a ilha
dotnet run --project Orbit.Tests          # roda TODOS os testes; exit != 0 se falhar
# CI (.github/workflows/ci.yml): build + testes em windows-latest a cada push/PR; o release.yml também roda os testes antes de publicar
installer\build.ps1                       # publish self-contained + Inno Setup → installer\Orbit2Setup.exe
```

`Orbit.Tests` é um exe com harness próprio (`Check(nome, bool)`), sem xUnit. Só testa métodos
puros/estáticos: extraia a lógica para `static` sem I/O nem UI e registre um `Check`.

Smart App Control está ligado nesta máquina: se um build local der `FileLoadException 0x800711C7`,
rebuild (novo hash) e tente de novo. Evite pacotes NuGet com DLL nativa de terceiro.

## Arquitetura

- **Uma janela fixa** (`Island/IslandWindow`, 760×400, transparente, topmost). Só a `Border`
  "Pill" anima; pixels alpha 0 deixam o clique passar.
  Render por **software** (`App.OnStartup`): no modo hardware o D3D + driver retinha ~165 MB
  nativos (medido 260 → 95 MB após usar as abas). Não volte pro hardware sem medir.
  Processo **PerMonitorV2** (`app.manifest`): `IslandWindow.Recenter` posiciona em pixels físicos no
  monitor de Ajustes (`IslandMonitor`; desconectado → principal; reposiciona no DisplaySettingsChanged).
- **`IslandMachine`** (puro) decide o estado: Repouso, Atividade, Alerta, Expandida, Oculta.
  `IslandViewModel` orquestra a máquina e as abas; a janela reage a `Mode` (layout/animação)
  e a `Peek` (reinicia o timer do alerta).
  `IslandViewModel` é `partial` por área: núcleo (construtor, abas, `Refresh`), `.Pilula` (cor, barrinhas,
  câmera/mic, jogo), `.Alertas` (`Notify`, recentes, vigias de fundo), `.Dispositivos` (ponte, envio PC → aparelho)
  e `.Atualizacao`. O construtor só cria e registra; a ligação de eventos fica nos `Wire*`/`StartWatchers` da área.
- **Abas** herdam `Tabs/TabViewModel` e ficam em `Tabs/<Nome>/` (`XViewModel` + `XView.xaml`, com
  `DataTemplate` por tipo em `IslandWindow.xaml`). São registradas no construtor de
  `IslandViewModel` (`Register(...)`, acima da linha-âncora) e ordenadas por
  `IslandViewModel.TabOrder`; o usuário esconde abas em Ajustes (`HiddenTabs`). O painel mostra as abas num trilho
  de ícones à esquerda (`TabRail`; glifo em `TabViewModel.IconFor`, que também dá o ícone dos alertas). **Contrato de
  leveza:** só a aba visível do painel expandido recebe `SetActive(true)`; timers e fetches só
  rodam ativos. Abas com rede usam `Freshness.IsStale` pra não buscar de novo a cada abertura.
  Leitura pesada (contadores, processos) vai em `Task.Run`, nunca na UI thread.
  `SafeSetActive` isola exceções. Ao recolher, `IslandWindow` faz um GC agressivo único.
- **Serviços de fundo** (rodam com a ilha recolhida, por evento) alimentam a pílula via
  `IslandViewModel.SetActivity`: `NowPlayingViewModel` (SMTC), `PomodoroViewModel` (timer só
  rodando) e `ClaudeHookServer` (pipe `Orbit2ClaudeHooks`, distinto do 1.0; o Claude Code chama
  `Orbit.exe --claude-hook`). Prioridade na pílula (`ActivityKind`, maior vence): tela remota de um aparelho >
  câmera/microfone em uso > atualização > Claude aguardando > reunião em até 10 min (Agenda) > Pomodoro > mídia.
  `CameraMicWatcher`: microfone pelas sessões de captura do serviço de áudio (qualquer app); câmera pelo
  registro ConsentStore (nesta máquina só anota apps assinados). A pílula de câmera/mic nunca mostra o app: mostra a reunião da agenda
  em andamento (`Agenda.Ongoing`, 5 min antes até o fim) ou "Microfone em uso". Pílula de atividade: 320×20. Mídia tocando mostra barrinhas (`AudioMeter`,
  timer só com elas visíveis).
- **Clipboard** (`Tabs/Clips/`, namespace `Orbit.Tabs.Clips` — nunca `...Clipboard`, que esconderia
  `System.Windows.Clipboard`): `ClipboardWatcher` (WM_CLIPBOARDUPDATE) chama
  `ClipsViewModel.CaptureAsync`; histórico em `clipboard.json` + `clipboard-img\` (chave de texto =
  hash). Conteúdo marcado como privado (gerenciadores de senha) é ignorado; arquivo de imagem
  copiado no Explorer vira imagem. Imagem do clipboard é copiada pra `WriteableBitmap` antes do
  encode em `Task.Run` (BitmapFrame congelado ainda prende o decoder da UI thread).
  Colar = clipboard + recolher + `Input.SendCtrlV` no `_prevFg`.
- **`_prevFg`** (app em foco antes da ilha) vem de `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` —
  `WM_ACTIVATE` não serve (lParam nulo pra app de outro processo).
- **Apps** (`Tabs/Apps/`): `shell:AppsFolder` via COM numa thread STA (`Sta.Run`); ícones por
  `IShellItemImageFactory` (alfa direto → `Bgra32`) com cache em `app-icons\`; abre por shell
  execute de `shell:AppsFolder\<id>`.
- **Ponte** (`Bridge/`): Kestrel in-process (`BridgeServer`, `CreateSlimBuilder`) só em
  `127.0.0.1:BridgePort` (padrão 5191), **desligada por padrão** (aba Dispositivos liga). Não conhece
  WPF: chama `BridgeHandlers` (delegates que o `IslandViewModel` implementa com Dispatcher).
  `/api/*` exige `Authorization: Bearer` (tokens só como SHA-256 em `tokens.json`), rate limit e
  auditoria em `audit.jsonl`; `/health` e o PWA (`Bridge/wwwroot`, HTML/JS puro, copiado pra
  `<saída>\wwwroot`) são abertos. Testada de ponta a ponta no harness com `HttpClient` em porta
  efêmera. Exposição aos aparelhos é pelo `tailscale serve` (docs/tailscale-setup.md), nunca funnel.
  **Multi-dispositivo:** cada token é um aparelho; permissão (Câmera, Arquivos, Tela, Controle, Microfone, Teclado) é
  por dispositivo, checada também no uso do tíquete (desligar derruba a sessão). Sessões de tela/câmera/mic têm dono
  (`SessionOwner`): quem perde a vez é avisado. Aba renomeada `iphone` → `dispositivos` (`SettingsStore.MigrateTabIds`).
  Capabilities à parte, desligadas por padrão (403): Câmera e Arquivos do PC (`PcFiles`: só leitura,
  só pastas do usuário, caminho sempre raiz + relativo validado; download por tíquete de 10 min).
  Avisos nos aparelhos por **Web Push** (`WebPush`: RFC 8291/8292 com cripto nativa, testado contra o
  vetor do RFC; endpoint só de serviço de push conhecido — anti-SSRF; inscrição ligada ao token).
  `Notify` empurra os alertas da ilha com a ponte ligada, exceto os causados pelo próprio aparelho.
  **Tela remota** (`Bridge/RemoteScreen`, `Services/ScreenCapture` + `RemoteInput`; spec
  `2026-10-17-tela-remota-design.md`): permissões Tela e Controle; vídeo MJPEG e WebSocket de entrada
  por tíquete; `RemoteInput.Parse` recusa o que não conhece; sessão ativa = atividade `TelaRemota`
  (prioridade máxima) na pílula + "Encerrar" na aba Dispositivos. Testes nunca executam `SendInput`.
  **Câmera e microfone** (`Bridge/RtcStream`, `Services/WebRtcCapture`; `docs/webrtc.md`): só WebRTC, sem plano B. O PC
  captura num WebView2 oculto (`getUserMedia`); sinalização por tíquete de uso único. Permissões Câmera e Microfone
  independentes. `Services/Camera` só lista câmeras e tira foto; `MicCapture` só lista microfones. Queda = o PWA reconecta
  com `resume`. Na 1ª vez o Windows pede consentimento NA TELA DO PC.
  **PC → aparelho** (`Bridge/Outbox`): caixa de saída de 24 h **por destinatário** (cópias em `outbox\`), alimentada por Explorer
  → Enviar para (`Orbit.exe --send-device`, pipe `CurrentUserOnly`; atalho existe só com a ponte ligada),
  arrastar pra pílula e o botão da aba Clipboard; o destino sai de `IslandViewModel.ChooseDevice` (1 aparelho: direto;
  vários: a ilha pergunta); push abre "Recebidos do PC". Foto do aparelho →
  clipboard do PC (`/api/clipboard/image`, `PhotoDecoder` gira pelo EXIF).
  **Teclado remoto** (`/api/keyboard/*`): permissão própria; mesmo canal da tela com filtro
  `RemoteScreen.KeyboardOnly` (só texto/teclas); o PWA compõe e manda (ditado do iOS reescreve palavras).
- **Alertas** passam sempre por `IslandViewModel.Notify(peek, sound)`: peek na pílula, ou toast
  em tela cheia se `AlertsAsToastInFullscreen`. Exceção: eventos do sistema (`SystemSignals`: volume, saída de
  som, carregador, Caps Lock, internet) e a oferta de print (`ScreenshotWatcher`) vão direto por `RaisePeek`
  — não podem virar push nos aparelhos nem toast em tela cheia. `Peek.Key` igual substitui o alerta da vez
  (girar o volume não enfileira); `Duration`, `Level` (barra) e `Actions` (botões no alerta) são opcionais.
  Fone Bluetooth (`BluetoothBattery`, dentro de `SystemSignals`): conectar/desconectar por DeviceWatcher dos pareados;
  bateria = propriedade PnP `{104EA319…} 2` do container, lida a cada 5 min só com aparelho conectado (aviso a 20% e 10%).
  Agenda (`Services/Agenda` + `Tabs/Hoje/AgendaViewModel`): links iCal de Ajustes (Google "endereço secreto",
  Outlook/Teams "publicar"), Ical.Net resolve recorrência e fuso; busca a cada 15 min só com link; aviso 5 min antes
  por `Notify`, com "Entrar" se houver link Teams/Meet/Zoom. A semana da aba marca dias com evento; clicar num dia mostra a agenda dele; cor por link (com 2+); contagem na pílula de 10 min antes a 5 min depois; clicar nela entra na reunião (`JoinMeetingIfShowing`). A URL é segredo: nunca logar inteira.
  Tarefas da aba Hoje: horário opcional no fim do texto vira lembrete (`TodoItem.ParseDue`: "15:30", "às 9h",
  "amanhã 9h", "em 30 min"); avisa uma vez por `Notify` com Feito/+10 min; timer de 30 s só com lembrete pendente.
  Tarefa aberta com horário também entra na agenda do dia (`AgendaViewModel.Tasks`/`Merge`); vencida e aberta fica
  laranja e sobe pro topo (`HojeViewModel.Ordered`).
  Aba **Foco** (`Tabs/Foco/`): só exibe Pomodoro e timers (serviços de fundo criados no `IslandViewModel`). Timers rápidos
  são vários (`TimersViewModel`: "forno 40"), a pílula mostra o que acaba primeiro (+N); cronômetro só na aba. Focos do
  dia ficam em `FocusToday`/`FocusDay` dos settings (gravados a cada foco que fecha). Clique na pílula com Pomodoro/timer
  na vez abre a aba Foco (`OpenFocusIfShowing`).
  PC no limite (`PcLimit`, dentro de `SystemSignals`, leitura a cada 30 s): RAM ≥ 90% ou CPU ≥ 90% por 1 min, com
  histerese; alerta laranja (`Peek.Warning`). Alerta com `Actions` fica mais alto, com botões largos embaixo.
  Chuva (`RainAlert`, Open-Meteo minutely_15 a cada 20 min) vai por `Notify`: um aviso por chuva.
- **Pílula colorida** (`IslandViewModel.TintFor`, `Peek.Tint`), cor por significado e rara de propósito: Claude esperando
  (terracota), pausa do Pomodoro (verde), reunião no aviso de 5 min e no último minuto da contagem (azul), timer acabou
  (âmbar), cota do Claude e bateria fraca do fone (`SystemSignal.Low`) em laranja; painel aberto/jogo/repouso sempre pretos. A cor anima num pincel
  próprio da janela, dividido com as orelhas do notch.
- **`--notify`** (`Services/NotifyCommand`): `Orbit.exe --notify "título" ["detalhe"] [--silent]` → pipe `Orbit2Notify`
  (`UserPipe`, só do usuário; o mesmo do `--send-device`) → `Notify` sem aba. O Orbit aberto re-sanitiza (tamanho).
- **Claude "visto"**: o hook acrescenta `orbit_host_pid` (1º processo pai com janela: terminal/VS Code); focar
  essa janela tira a sessão da pílula (continua na aba); aviso novo volta. Já olhando = nem alerta.
- **Permissão do Claude na ilha**: hook `PermissionRequest`; o `--claude-hook` fica no pipe (InOut, várias instâncias,
  uma linha por mensagem) esperando `ClaudePermission.Response`. Alerta com Permitir/Sempre/Negar e os mesmos botões no
  cartão da sessão. Olhando o terminal (ou focando depois) = sem decisão, o diálogo normal aparece lá.
- **Cota do Claude** (`Services/ClaudeUsage`, `ClaudeUsageClient`): pedido `get_usage` (experimental) ao `claude` do
  PATH, sem prompt e sem hooks, igual ao painel do VS Code; nunca ler token nem chamar a API direto. Status line não
  serve: o painel do VS Code não a executa. Cada consulta abre um processo: só no `Stop` do hook e ao abrir a aba, no
  máximo a cada 5 min. Aviso a 97% e 100% via `Notify`, um por cruzamento. Contexto = tokens da última resposta no fim
  do `transcript_path` (sem %: a janela varia por modelo).
- **Settings** é uma instância única (`IslandViewModel` repassa às abas): nunca faça
  `SettingsStore.Load()` dentro de aba — o próximo `Save` de outra aba sobrescreveria.
- **Tela cheia:** `FullscreenWatcher` (appbar + `ABN_FULLSCREENAPP`) esconde a ilha. Se o app da frente é jogo
  (`GameDetector`: lista do Game Bar em `GameConfigStore` ou pasta de loja; navegador/player/frame host nunca), vira
  o modo `Jogo`: faixa fina com CPU/GPU/RAM (timer só nesse modo) e janela `WS_EX_TRANSPARENT` (clique atravessa).
  Na dúvida, esconde: filme/série nunca ganha faixa. Sem FPS ainda (exigiria ETW + grupo Performance Log Users).
- **Acento:** `Services/Accent` usa a cor de destaque do Windows (`UISettings`) ou o override
  de Ajustes; recursos `AccentBrush`/`AccentSoftBrush` — sempre `DynamicResource`.
- **Settings:** `%AppData%\Orbit2\settings.json`; `Load()` nunca lança, `Save()` engole I/O.
  Logs Serilog em `%AppData%\Orbit2\logs\`.
- **Tela congelada** (`Island/FrozenScreen`): foto de todos os monitores numa janela por cima de tudo, base do
  conta-gotas (Ctrl+Alt+C) e do desenho (Ctrl+Alt+D). Regras que custaram um travamento: a janela some e fecha
  ANTES de entregar imagem (clipboard pode demorar); copiar/enviar só o monitor do desenho; o mesmo atalho fecha.
- **Mudo global** (`MicMute`): mudo no endpoint de todos os microfones ativos (vale pra todo app); Ctrl+Alt+M e o
  cartão Microfone em Controles passam por `IslandViewModel.ToggleMicMute` (alerta curto + ícone cortado na pílula).
- **Formato notch** (Ajustes, `NotchShape`): duas `Path` côncavas ao lado da `Pill`, do tamanho do raio (até 10).
- `clipboard.json` é cifrado com DPAPI (`ClipboardStore.Encode/Decode`; JSON puro antigo ainda abre). PNGs não.
- Hotkeys globais: Ctrl+Alt+I manda o clipboard pro aparelho (arquivos do Explorer vão como os originais;
  conteúdo privado nunca sai). Ctrl+Alt+O — a mesma do 1.0 (o 2.0 o substitui; com o 1.0 aberto o registro
  falha e vai pro log). Ignorada com a ilha Oculta (tela cheia) ou escondida pela bandeja.
- Ligar "Iniciar com o Windows" apaga a entrada `Run\Orbit` do 1.0.
- Itens "Debug: …" da bandeja (alerta/atividade de teste) só existem em build Debug.
- Instância única: mutex `Orbit2_SingleInstance`.
- **Autoatualização** (`Services/SelfUpdate`): só o GitHub. O build grava o commit (`git describe --dirty` →
  InformationalVersion); o instalado compara com a última release `build-<commit>` (`.github/workflows/release.yml`),
  baixa o zip e um script troca a pasta (backup + volta atrás se o novo não abrir; preserva `unins*`). Nunca olha o
  código local (o repo é usado em várias máquinas). Rodando de dentro do repo (Debug) fica desligada. Remoto: github.com/jeffersonmds/orbit2.0 (privado).

## Convenções

- Opção liga/desliga é `CheckRow` (caixinha numa linha; `Tag="radio"` = escolha única), não `Chip` (parecia não clicável). Ajustes usa menu lateral (`SideTabs`).
- Botões com conteúdo próprio usam `PlainButton`/`RowButton` (o `Button` padrão herda texto preto).
- Instalar os hooks do Claude remove hooks `Orbit.exe --claude-hook` de outro caminho (ex.: o do 1.0).
- Glifos da Segoe Fluent: `\uXXXX` em C#, `&#xXXXX;` em XAML — nunca o caractere literal.

- `ImplicitUsings` desligado; `Nullable` ligado; `[ObservableProperty]` no estilo campo.
- `// ponytail:` marca simplificação deliberada com teto conhecido — respeite.
- Para encerrar o app em testes, mate pelo PID — nunca `taskkill /IM Orbit.exe`: o Orbit 1.0
  tem o mesmo nome de processo.
