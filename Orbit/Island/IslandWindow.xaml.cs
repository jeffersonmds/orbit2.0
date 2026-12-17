using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Orbit.Services;
using Serilog;

namespace Orbit.Island;

public partial class IslandWindow : Window
{
    private readonly IslandViewModel _vm;
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _hover = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private Point? _hoverFrom;
    private readonly DispatcherTimer _leave = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _peek = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _trim = new() { Interval = TimeSpan.FromSeconds(2) };
    private GlobalHotKey? _hotKey, _sendHotKey, _colorHotKey, _drawHotKey, _micHotKey;
    private Window? _overlay; // conta-gotas ou desenho aberto (um por vez)

    // Barrinhas da música: 20 quadros/s, e só enquanto aparecem (contrato de leveza).
    private readonly AudioMeter _meter = new();
    private readonly DispatcherTimer _bars = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _audible = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SilenceGate _silence = new();
    private readonly System.Diagnostics.Stopwatch _barsClock = System.Diagnostics.Stopwatch.StartNew();
    private double _barsLevel;
    private FullscreenWatcher? _fullscreen;
    private ClipboardWatcher? _clipboard;
    private bool _userHidden;
    private bool _exiting;
    private bool _released;
    private int _layoutGen;
    private IslandMode _lastMode = IslandMode.Repouso;
    private bool _layoutCompact, _layoutActions, _layoutCameraMic;
    private IntPtr _prevFg;
    private WinEventProc? _foregroundHook; // campo: o delegate não pode ser coletado enquanto o hook vive
    private IntPtr _foregroundHookHandle;
#if DEBUG
    private bool _debugActivity;
#endif

    public IslandWindow(IslandViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        vm.MonitorChanged += Recenter;

        _hover.Tick += (_, _) => { _hover.Stop(); _vm.Expand(); };
        _leave.Tick += (_, _) => { _leave.Stop(); _vm.Collapse(); };
        _peek.Tick += (_, _) => { _peek.Stop(); _vm.PeekExpired(); };
        _bars.Tick += (_, _) => UpdateBars();
        // Mídia "tocando" sem som no PC (Spotify Connect no celular, mudo): some da pílula.
        _audible.Tick += (_, _) =>
        {
            if (!_vm.MediaPlaying) { _silence.Reset(); _vm.SetMediaAudible(true); return; }
            _vm.SetMediaAudible(_silence.Feed(_meter.Peak()));
        };
        _audible.Start();
        // Parada, a ilha quase não aloca, então o GC nunca roda sozinho e o que as abas carregaram
        // (views, capas, contadores, JSON) fica retido. Uma coleta agressiva após recolher devolve
        // isso ao Windows (~100 MB → de volta perto do repouso). Custo: alguns ms, uma vez.
        // ponytail: GC manual; trocar por limite de heap (GCHeapHardLimit) se um dia incomodar.
        _trim.Tick += (_, _) =>
        {
            _trim.Stop();
            if (_vm.Mode != IslandMode.Expandida) GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        };
        // Pílula e orelhas do notch dividem um pincel próprio (não congelado): a cor de alerta anima nele.
        Pill.Background = EarLeft.Fill = EarRight.Fill = _pillBrush;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IslandViewModel.Mode)) { OnModeChanged(); OnPillTintChanged(); }
            else if (e.PropertyName == nameof(IslandViewModel.PillTint)) OnPillTintChanged();
            else if (e.PropertyName == nameof(IslandViewModel.ShowAudioBars)) OnAudioBarsChanged();
            else if (e.PropertyName == nameof(IslandViewModel.ShowCameraMic)) OnCameraMicChanged();
            else if (e.PropertyName == nameof(IslandViewModel.ShowUpdating)) OnUpdatingChanged();
            // Próximo alerta da fila: o modo continua Alerta, então reinicia o timer aqui.
            else if (e.PropertyName == nameof(IslandViewModel.Peek) && _vm.Mode == IslandMode.Alerta && !_userHidden)
            {
                _peek.Stop();
                _peek.Interval = _vm.Peek?.Duration ?? DefaultPeek;
                _peek.Start();
                // Alerta de uma linha ↔ normal mudam o tamanho da pílula sem mudar o modo.
                if ((_vm.Peek?.Compact == true) != _layoutCompact || (_vm.Peek?.HasActions == true) != _layoutActions)
                    ApplyLayout(IslandMode.Alerta, animate: true);
            }
        };

        _tray = new TrayIcon();
        _tray.ToggleVisibility += () =>
        {
            _userHidden = !_userHidden;
            _vm.UserHidden = _userHidden;
            UpdateVisibility();
            // Alerta só conta tempo visível: escondida, ele espera; ao mostrar, começa a contar.
            if (_userHidden) _peek.Stop();
            else if (_vm.Mode == IslandMode.Alerta) _peek.Start();
        };
        _tray.SettingsRequested += () =>
        {
            if (_vm.Mode is IslandMode.Oculta or IslandMode.Jogo) return; // não rouba o foco do jogo/vídeo em tela cheia
            _userHidden = false; _vm.UserHidden = false; UpdateVisibility(); _vm.OpenTab("ajustes");
            Activate();
        };
        _tray.ExitRequested += () => { _exiting = true; Application.Current.Shutdown(); };
        _tray.SendClipboard += () => _vm.SendClipboard();
        _tray.UpdateRequested += () => _ = _vm.UpdateNowAsync();
        _tray.Recent = _vm.RecentAlerts;
        _tray.DevicesOn = () => _vm.DevicesOn;
        _vm.ExitForUpdate += () => { _exiting = true; Application.Current.Shutdown(); };
        _vm.Clips.PasteRequested += PasteIntoPrevious;
#if DEBUG
        _tray.DebugPeek += () => _vm.RaisePeek(new Peek("Alerta de teste", "github.com/… · abrindo no navegador", "energia"));
        _tray.DebugActivity += () =>
        {
            _debugActivity = !_debugActivity;
            _vm.SetActivity(ActivityKind.Midia, _debugActivity ? "▶  lofi beats · lofi radio" : null);
        };
#endif

        ApplyLayout(_vm.Mode, animate: false);
        // Alerta levantado antes da janela assinar o VM (ex.: "Orbit atualizado" na abertura): o
        // OnModeChanged não rodou, então o timer que fecha o alerta é ligado aqui.
        if (_vm.Mode == IslandMode.Alerta && !_userHidden) { _peek.Interval = _vm.Peek?.Duration ?? DefaultPeek; _peek.Start(); }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        // WS_EX_TOOLWINDOW: fora do Alt+Tab.
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        Recenter(); // antes do Show: já nasce no monitor certo

        // Último app em primeiro plano que não é a ilha (alvo do "colar" e de quem recebe o foco de
        // volta ao recolher). WM_ACTIVATE não serve: o lParam vem nulo quando o app anterior é de
        // outro processo. EVENT_SYSTEM_FOREGROUND é por evento (zero polling).
        var fg = GetForegroundWindow();
        if (fg != hwnd) _prevFg = fg;
        _foregroundHook = (_, _, window, _, _, _, _) =>
        {
            if (window != IntPtr.Zero && window != hwnd)
            {
                _prevFg = window;
                GetWindowThreadProcessId(window, out var pid);
                _vm.OnForegroundProcess((int)pid);
                // Outra janela topmost (barra de tarefas, PiP, app que se crava no topo) passa na frente da
                // ilha e o WPF não devolve a posição: a cada troca de foco, reafirma o topo (barato, por evento).
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        };
        _foregroundHookHandle = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _foregroundHook, 0, 0, WINEVENT_OUTOFCONTEXT);

        _hotKey = new GlobalHotKey(hwnd);
        _hotKey.Pressed += () =>
        {
            // Oculta = app em tela cheia: Activate() tiraria o foco do jogo.
            if (_userHidden || _vm.Mode is IslandMode.Oculta or IslandMode.Jogo) return;
            if (_vm.Mode == IslandMode.Expandida) _vm.Collapse();
            else ExpandFocused();
        };

        // Ctrl+Alt+I: copia a seleção do app em foco e manda pro aparelho, sem abrir a ilha
        // (sem seleção, vai o que já estava no clipboard).
        _sendHotKey = new GlobalHotKey(hwnd, GlobalHotKey.VK_I);
        _sendHotKey.Pressed += async () =>
        {
            if (!_vm.DevicesOn) return; // recurso Dispositivos desligado: o atalho não faz nada (nem copia)
            await Input.CopySelectionAsync((ushort)GlobalHotKey.VK_I);
            _vm.SendClipboard();
        };

        // Ctrl+Alt+C conta-gotas, Ctrl+Alt+D desenhar: tela congelada por cima de tudo.
        _colorHotKey = new GlobalHotKey(hwnd, GlobalHotKey.VK_C);
        _colorHotKey.Pressed += () => OpenOverlay(() =>
        {
            var w = new ColorPickerWindow();
            w.Closed += (_, _) =>
            {
                if (w.Picked is not { } c) return;
                var hex = FrozenScreen.Hex(c);
                Orbit.Services.ClipboardReader.SetText(hex);
                _vm.RaisePeek(new Peek($"Cor copiada · {hex}", $"RGB {c.R}, {c.G}, {c.B}", "clipboard"));
            };
            return w;
        });
        _drawHotKey = new GlobalHotKey(hwnd, GlobalHotKey.VK_D);
        _drawHotKey.Pressed += () => OpenOverlay(() =>
        {
            var w = new DrawWindow(withDevice: _vm.DevicesOn);
            w.SendToDeviceRequested += png => _vm.ChooseDevice("desenho", d => _vm.SendFiles(new[] { png }, d, $"desenho-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
            return w;
        });

        // Ctrl+Alt+M: mudo global do microfone. Vale em tela cheia também (não ativa a janela).
        _micHotKey = new GlobalHotKey(hwnd, GlobalHotKey.VK_M);
        _micHotKey.Pressed += () => _vm.ToggleMicMute();

        _fullscreen = new FullscreenWatcher(hwnd);
        _fullscreen.Changed += (on, fg) => _vm.SetFullscreen(on, on && GameDetector.IsGameWindow(fg));

        _clipboard = new ClipboardWatcher(hwnd);
        _clipboard.Changed += () => _ = _vm.Clips.CaptureAsync();
    }

    // Em Closing (HWND ainda vivo): ABM_REMOVE e UnregisterHotKey precisam do handle válido.
    protected override void OnClosing(CancelEventArgs e)
    {
        // Só sai pela bandeja; Alt+F4 na ilha ativa é ignorado.
        if (!_exiting) { e.Cancel = true; return; }
        ReleaseResources();
        base.OnClosing(e);
    }

    // Idempotente. Chamado no "Sair" (OnClosing) e pelo App (OnExit e falha no startup) —
    // cobre encerramentos que não passam pela bandeja, senão o ícone fica fantasma.
    public void ReleaseResources()
    {
        if (_released) return;
        _released = true;
        try
        {
            _tray.Dispose(); // primeiro: se os outros lançarem, o ícone não fica fantasma
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; // evento estático: vaza se não soltar
            _hotKey?.Dispose();
            _sendHotKey?.Dispose();
            _colorHotKey?.Dispose();
            _drawHotKey?.Dispose();
            _micHotKey?.Dispose();
            _bars.Stop();
            _audible.Stop();
            _meter.Dispose();
            _fullscreen?.Dispose();
            _clipboard?.Dispose();
            if (_foregroundHookHandle != IntPtr.Zero) UnhookWinEvent(_foregroundHookHandle);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Falha ao liberar recursos da ilha");
        }
    }

    // Cola no app que estava em foco antes da ilha: recolhe (OnModeChanged devolve o foco pro
    // _prevFg) e, se ele de fato voltou ao primeiro plano, manda Ctrl+V.
    private void PasteIntoPrevious()
    {
        var target = _prevFg;
        Log.Information("Colar: alvo {Alvo:X}, ilha ativa {Ativa}", target.ToInt64(), IsActive);
        _vm.Collapse();
        if (target == IntPtr.Zero) return;
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        wait.Tick += (_, _) =>
        {
            wait.Stop();
            var fg = GetForegroundWindow();
            if (fg != target)
            {
                Log.Warning("Colar: o foco não voltou pro alvo (primeiro plano {Fg:X})", fg.ToInt64());
                return;
            }
            uint sent = Input.SendCtrlV();
            Log.Information("Colar: Ctrl+V enviado ({Enviados}/4 eventos)", sent);
        };
        wait.Start();
    }

    // Monitor conectado/desconectado, resolução ou escala mudou: reposiciona (o monitor salvo
    // some → principal; volta → ele de novo).
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Recenter);

    // Topo central do monitor escolhido em Ajustes, em pixels físicos (processo PerMonitorV2).
    private void Recenter()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var screens = System.Windows.Forms.Screen.AllScreens;
        var b = screens[IslandGeometry.PickScreen(Array.ConvertAll(screens, s => s.DeviceName),
            Array.FindIndex(screens, s => s.Primary), _vm.MonitorDevice)].Bounds;
        var monitor = MonitorFromPoint(new POINT { X = b.X + 1, Y = b.Y + 1 }, MONITOR_DEFAULTTONEAREST);
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1;
        // 1º leva a janela pro monitor (o WPF reescala no WM_DPICHANGED), depois crava o retângulo.
        SetWindowPos(hwnd, IntPtr.Zero, b.X, b.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        var r = IslandGeometry.PlaceOn(b.X, b.Y, b.Width, scale);
        SetWindowPos(hwnd, IntPtr.Zero, r.X, r.Y, r.W, r.H, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private readonly SolidColorBrush _pillBrush = new((Color)ColorConverter.ConvertFromString(IslandViewModel.PillBlack));

    // Chamado na troca de cor e de modo (Discreta usa a cor cheia; com texto, a misturada).
    private void OnPillTintChanged()
    {
        var to = (Color)ColorConverter.ConvertFromString(IslandViewModel.PillColor(_vm.PillTint, _vm.Mode));
        _pillBrush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(to, TimeSpan.FromMilliseconds(250)) { EasingFunction = new QuadraticEase() });
    }

    private void OnModeChanged()
    {
        var mode = _vm.Mode;
        // Campo de texto (UpdateSourceTrigger=LostFocus) ainda com foco ao recolher: grava agora,
        // senão desativar a janela por Esc/clique fora perderia o valor digitado.
        if (mode != IslandMode.Expandida && FocusManager.GetFocusedElement(this) is TextBox tb)
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (mode == IslandMode.Alerta && !_userHidden) { _peek.Interval = _vm.Peek?.Duration ?? DefaultPeek; _peek.Start(); }
        else _peek.Stop();
        UpdateVisibility();
        SetClickThrough(mode == IslandMode.Jogo); // a faixa do jogo nunca pega clique (nem o foco do jogo)
        // Devolve o teclado pra quem estava digitando antes da hotkey/clique.
        if (mode != IslandMode.Expandida && IsActive && _prevFg != IntPtr.Zero) SetForegroundWindow(_prevFg);
        ApplyLayout(mode, animate: true);
        if (mode == IslandMode.Expandida) _trim.Stop();
        else if (_lastMode == IslandMode.Expandida) _trim.Start(); // depois da animação de recolher
        _lastMode = mode;
    }

    // Abertura intencional (hotkey/clique) pega o foco pra Esc e "clique fora" funcionarem.
    // Hover NÃO ativa: encostar o mouse no topo não pode roubar o foco de quem está digitando.
    private void ExpandFocused()
    {
        _vm.Expand();
        Activate();
    }

    // Abre o conta-gotas/desenho (um por vez). A ilha recolhe antes da foto da tela, pra não sair nela.
    private async void OpenOverlay(Func<Window> create)
    {
        // Atalho de novo com o conta-gotas/desenho aberto = fechar (saída garantida: o atalho é global,
        // funciona mesmo se a janela perder o foco do teclado).
        if (_overlay is not null) { _overlay.Close(); return; }
        bool wasOpen = _vm.Mode == IslandMode.Expandida;
        _vm.Collapse();
        if (wasOpen) await System.Threading.Tasks.Task.Delay(400); // espera a animação de recolher
        try
        {
            _overlay = create();
            _overlay.Closed += (_, _) =>
            {
                _overlay = null;
                // a foto da área de trabalho (dezenas de MB) só volta pro Windows com uma coleta
                Dispatcher.BeginInvoke(() => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true),
                    DispatcherPriority.ApplicationIdle);
            };
            _overlay.Show();
        }
        catch (Exception ex)
        {
            _overlay = null;
            Log.Warning(ex, "Não abriu o conta-gotas/desenho");
        }
    }

    // Bolinha do indicador pulsa devagar (como no aparelho); a animação só roda com ele visível.
    private void OnCameraMicChanged()
    {
        // Atividade trocou pra câmera/mic (ou saiu dela) sem mudar o modo: a pílula muda de largura.
        if (_vm.Mode == IslandMode.Atividade && _vm.ShowCameraMic != _layoutCameraMic && !_userHidden)
            ApplyLayout(IslandMode.Atividade, animate: true);
        if (_vm.ShowCameraMic)
            CameraMicDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(1.1))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() });
        else
            CameraMicDot.BeginAnimation(OpacityProperty, null);
    }

    // Anel do "Atualizando Orbit…": gira só enquanto aparece.
    private void OnUpdatingChanged()
    {
        bool on = _vm.ShowUpdating;
        UpdateSpinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateSpinner.RenderTransform.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
            on ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    private void OnAudioBarsChanged()
    {
        bool on = _vm.ShowAudioBars;
        AudioBars.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) _bars.Start(); else _bars.Stop();
    }

    // Sobe rápido e desce devagar (como um VU), depois distribui nas barras com fases diferentes.
    private void UpdateBars()
    {
        var peak = _meter.Peak();
        _barsLevel = peak > _barsLevel ? peak : _barsLevel * 0.82 + peak * 0.18;
        var heights = AudioMeter.Bars(_barsLevel, _barsClock.Elapsed.TotalSeconds, AudioBars.Children.Count);
        for (int i = 0; i < heights.Length; i++)
            ((FrameworkElement)AudioBars.Children[i]).Height = 2 + heights[i] * 6; // cabe na pílula discreta (10)
    }

    // WS_EX_TRANSPARENT: o clique atravessa a janela inteira (a faixa do jogo é só pra ver).
    private void SetClickThrough(bool on)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        int next = on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        if (next != ex) SetWindowLong(hwnd, GWL_EXSTYLE, next);
    }

    private void UpdateVisibility() =>
        Visibility = _userHidden || _vm.Mode == IslandMode.Oculta ? Visibility.Hidden : Visibility.Visible;

    // Anima a pílula até o tamanho do estado e só então revela a camada de conteúdo.
    private void ApplyLayout(IslandMode mode, bool animate)
    {
        int gen = ++_layoutGen;
        bool compact = _layoutCompact = mode == IslandMode.Alerta && _vm.Peek?.Compact == true;
        bool actions = _layoutActions = mode == IslandMode.Alerta && !compact && _vm.Peek?.HasActions == true;
        bool cameraMic = _layoutCameraMic = mode == IslandMode.Atividade && _vm.ShowCameraMic;
        var size = compact ? IslandGeometry.CompactPeek : actions ? IslandGeometry.ActionPeek
            : cameraMic ? IslandGeometry.CameraMicPill : IslandGeometry.SizeFor(mode);
        var r = IslandGeometry.RadiusFor(compact ? IslandMode.Atividade : mode);
        Pill.CornerRadius = new CornerRadius(0, 0, r, r);
        // Orelhas do notch: do tamanho do canto (até 10), pra curva acompanhar a pílula.
        EarLeft.Width = EarLeft.Height = EarRight.Width = EarRight.Height = Math.Min(r, 10);

        ActivityLayer.Visibility = Visibility.Collapsed;
        PeekLayer.Visibility = Visibility.Collapsed;
        ExpandedLayer.Visibility = Visibility.Collapsed;
        GameLayer.Visibility = Visibility.Collapsed;
        ActivityContent.Visibility = mode == IslandMode.Discreta ? Visibility.Collapsed : Visibility.Visible;
        UIElement? layer = mode switch
        {
            IslandMode.Atividade or IslandMode.Discreta => ActivityLayer,
            IslandMode.Alerta => PeekLayer,
            IslandMode.Expandida => ExpandedLayer,
            IslandMode.Jogo => GameLayer,
            _ => null,
        };

        if (!animate)
        {
            Pill.BeginAnimation(WidthProperty, null);
            Pill.BeginAnimation(HeightProperty, null);
            Pill.Width = size.Width;
            Pill.Height = size.Height;
            if (layer is not null) layer.Visibility = Visibility.Visible;
            return;
        }

        bool growing = size.Width * size.Height > Pill.ActualWidth * Pill.ActualHeight;
        IEasingFunction ease = growing
            ? new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(growing ? 320 : 220);

        var w = new DoubleAnimation(size.Width, duration) { EasingFunction = ease };
        var h = new DoubleAnimation(size.Height, duration) { EasingFunction = ease };
        if (layer is not null)
            h.Completed += (_, _) => { if (gen == _layoutGen) FadeIn(layer); };

        Pill.BeginAnimation(WidthProperty, w);
        Pill.BeginAnimation(HeightProperty, h);
    }

    private static void FadeIn(UIElement element)
    {
        element.Visibility = Visibility.Visible;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
    }

    private void OnPillEnter(object sender, MouseEventArgs e)
    {
        _leave.Stop();
        _hoverFrom = e.GetPosition(this);
    }

    // A pílula cresce por conta própria (alerta, atividade) e o WPF avisa MouseEnter/MouseMove mesmo com
    // o cursor parado: só abre por hover se o mouse se mexeu de verdade.
    private void OnPillMove(object sender, MouseEventArgs e)
    {
        if (_hoverFrom is not { } from || _hover.IsEnabled || _vm.Mode is not (IslandMode.Repouso or IslandMode.Atividade or IslandMode.Discreta)) return;
        var at = e.GetPosition(this);
        if (IslandGeometry.CursorMoved(at.X - from.X, at.Y - from.Y)) _hover.Start();
    }

    private void OnPillLeave(object sender, MouseEventArgs e)
    {
        _hoverFrom = null;
        _hover.Stop();
        // Digitando num campo: só recolhe por Esc/clique fora/hotkey, não pela saída do mouse.
        if (_vm.Mode == IslandMode.Expandida && Keyboard.FocusedElement is not TextBox) _leave.Start();
    }

    private void OnPillWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta >= 0 || _vm.Mode == IslandMode.Expandida) return;
        _hover.Stop();
        _vm.Expand();
    }

    private static readonly TimeSpan DefaultPeek = TimeSpan.FromSeconds(4);

    // Botão de ação dentro do alerta: executa e fecha o alerta (sem abrir a aba).
    private void OnPeekAction(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: PeekAction action })
        {
            _vm.PeekExpired();
            try { action.Run(); } catch (Exception ex) { Log.Warning(ex, "Ação do alerta falhou"); }
        }
    }

    private void OnPillClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.CancelSendIfShowing() || _vm.JoinMeetingIfShowing()) return;
        if (_vm.Mode == IslandMode.Alerta) { _vm.OpenPeekTab(); Activate(); }
        else if (_vm.OpenFocusIfShowing()) Activate();
        else if (_vm.Mode != IslandMode.Expandida) ExpandFocused();
    }

    // Arquivo arrastado pra pílula: expande (vira alvo grande) e, ao soltar, manda pro dispositivo.
    // Preview*: nenhum campo do painel engole o arquivo. DragLeave dispara a cada filho cruzado,
    // então só agenda o recolher; o próximo DragEnter cancela.
    private void OnPillDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (!_vm.DevicesOn) { e.Effects = DragDropEffects.None; e.Handled = true; return; } // sem Dispositivos: não é alvo
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        _leave.Stop();
        _vm.BuildDropTargets();
        DropHint.Visibility = Visibility.Visible;
        if (_vm.Mode != IslandMode.Expandida) _vm.Expand();
    }

    private void OnPillDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (!_vm.DevicesOn) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnPillDragLeave(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        _leave.Start();
    }

    private void OnPillDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (!_vm.DevicesOn || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        var files = SendToDevice.FilesFrom(paths);
        var target = (e.OriginalSource as FrameworkElement)?.DataContext as IslandViewModel.DropTarget;
        _vm.Collapse();
        if (files.Length == 0) return;
        // Soltou fora das zonas: pergunta, pro arquivo nunca se perder.
        if (target is not null) _vm.SendFiles(files, target.Devices);
        else _vm.ChooseDevice(files.Length == 1 ? System.IO.Path.GetFileName(files[0]) : $"{files.Length} arquivos", d => _vm.SendFiles(files, d));
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) _vm.Collapse();
    }

    private void OnDeactivated(object? sender, EventArgs e) => _vm.Collapse();

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_TRANSPARENT = 0x00000020;
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0x0000;
    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventProc proc,
        uint idProcess, uint idThread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, MONITOR_DEFAULTTONEAREST = 2;
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
