using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Orbit.Bridge;
using Orbit.Models;
using Orbit.Services;
using Orbit.Tabs;
using Orbit.Tabs.Ajustes;
using Orbit.Tabs.Apps;
using Orbit.Tabs.Claude;
using Orbit.Tabs.Clips;
using Orbit.Tabs.Controles;
using Orbit.Tabs.Energia;
using Orbit.Tabs.Foco;
using Orbit.Tabs.Hoje;
using Orbit.Tabs.Dispositivos;
using Orbit.Tabs.Mercado;
using Orbit.Tabs.Noticias;
using Orbit.Tabs.Notas;
using Orbit.Tabs.Stats;
using Serilog;

namespace Orbit.Island;

public enum DeviceChoice { None, Direct, Ask, Blocked }

// Orquestra a máquina de estados, as abas e os serviços de fundo que alimentam a pílula.
// A janela observa Mode/Peek/ActivityText.
public sealed partial class IslandViewModel : ObservableObject
{
    // Ordem fixa das abas no painel. Ids ainda não registrados são pulados.
    public static readonly string[] TabOrder =
        { "controles", "hoje", "foco", "stats", "clipboard", "notas", "apps", "mercado", "noticias", "claude", "dispositivos", "energia", "ajustes" };

    private readonly IslandMachine _machine = new();
    private readonly OrbitSettings _settings;

    public ClipsViewModel Clips { get; }
    public DispositivosViewModel Dispositivos { get; }
    public NotasViewModel Notas { get; } = new(NotasViewModel.FilePath);
    private readonly ApiService _api = new();
    private readonly TokenStore _tokens = new(TokenStore.FilePath);
    private readonly WebPush _push = new(WebPush.KeyPath, WebPush.SubsPath);
    private readonly Outbox _outbox = new(Outbox.DefaultDir);
    private readonly CameraMicWatcher _cameraMic = new();
    private readonly SystemSignals _signals = new();
    private readonly ScreenshotWatcher _screenshots = new();
    private readonly DownloadWatcher _downloads = new();
    private readonly RainAlert _rain = new();
    private readonly System.Windows.Threading.DispatcherTimer _rainTimer = new() { Interval = TimeSpan.FromMinutes(20) };
    private readonly System.Windows.Threading.DispatcherTimer _sweepTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private LocationResult? _rainLocation;
    private IReadOnlyList<CameraMicUse> _cameraMicUses = Array.Empty<CameraMicUse>();
    // só pra atualizar o "· 12 min" enquanto algo está em uso
    private readonly System.Windows.Threading.DispatcherTimer _cameraMicClock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly System.Threading.CancellationTokenSource _sendToCts = new();
    private readonly ClaudeHookServer _claudeServer = new();
    private readonly List<TabViewModel> _allTabs = new();

    public ObservableCollection<TabViewModel> Tabs { get; } = new();
    public PomodoroViewModel Pomodoro { get; }
    public TimersViewModel Timer { get; }
    public NowPlayingViewModel NowPlaying { get; } = new();

    [ObservableProperty] private TabViewModel? _selectedTab;
    [ObservableProperty] private IslandMode _mode = IslandMode.Repouso;
    [ObservableProperty] private string _activityText = "";
    [ObservableProperty] private Peek? _peek;
    // Monitor da ilha (Ajustes). A janela escuta MonitorChanged e se reposiciona.
    public string? MonitorDevice => _settings.IslandMonitor;
    public event Action? MonitorChanged;

    private ClaudeViewModel _claude = null!;

    // A janela avisa toda troca de primeiro plano (pid do dono): sessões do Claude ali contam como vistas.
    public void OnForegroundProcess(int pid) => _claude.OnForeground(pid);

    public IslandViewModel(OrbitSettings settings)
    {
        // Tokens de antes das permissões por aparelho herdam as seis chaves globais.
        // Falha de escrita não derruba o app: sem semear, permissão nula nega tudo e o próximo início tenta de novo.
        try
        {
            _tokens.SeedPermissions(new DevicePermissions(settings.BridgeCameraEnabled, settings.BridgePcFilesEnabled,
                settings.BridgeScreenEnabled, settings.BridgeControlEnabled, settings.BridgeMicEnabled, settings.BridgeKeyboardEnabled));
        }
        catch (Exception ex) { Log.Warning(ex, "Tokens: não semeou as permissões"); }
        _push.MigrateTokenRefs(_tokens.List());
        _settings = settings;
        // Serviços de fundo (rodam com a ilha recolhida e alimentam a pílula).
        Pomodoro = new PomodoroViewModel(settings.PomodoroFocusMinutes, settings.PomodoroShortBreakMinutes,
            settings.PomodoroLongBreakMinutes, settings.PomodoroCyclesUntilLongBreak, OnPomodoroPhase,
            settings.FocusToday, settings.FocusDay);
        Timer = new TimersViewModel(OnTimerFinished);
        WirePill();
        NowPlaying.Start();
        // Sem DI: abas e serviços de fundo são criados aqui na mão.
        Register(new EnergiaViewModel());
        Register(new AjustesViewModel(settings, Pomodoro, () => _allTabs, ApplyTabVisibility, () => MonitorChanged?.Invoke(),
            SelfUpdate.CheckAsync, UpdateNowAsync, () => OnPropertyChanged(nameof(NotchShape))));
        var agenda = _agenda = new AgendaViewModel(_api, settings);
        var hoje = new HojeViewModel(_api, TodoStore.FilePath, agenda);
        Register(hoje);
        Register(new FocoViewModel(Pomodoro, Timer));
        WireHoje(hoje, agenda);
        agenda.Start();
        Register(new ControlesViewModel(NowPlaying, ToggleMicMute));
        Register(new StatsViewModel());
        Register(new MercadoViewModel(_api, settings));
        Register(new NoticiasViewModel(_api, settings));
        var claude = _claude = new ClaudeViewModel(ClaudeUsageClient.FetchAsync);
        Register(claude);
        WireClaude(claude);
        // Clipboard: captura sempre por evento; aba escondida em Ajustes = não grava nada.
        Clips = new ClipsViewModel(ClipboardStore.FilePath, ClipboardStore.ImagesDir,
            () => !settings.HiddenTabs.Contains("clipboard"), () => DevicesOn);
        Register(Clips);
        WireSendToDevice();
        Register(new AppsViewModel(settings, AppIcons.CacheDir, Collapse));
        // Ponte com o aparelho: desligada até o usuário ligar na aba (BridgeEnabled).
        Dispositivos = new DispositivosViewModel(settings, _tokens, new AuditLog(AuditLog.FilePath),
            BuildBridgeHandlers, Path.Combine(AppContext.BaseDirectory, "wwwroot"), _outbox.RemoveDevice);
        Register(Dispositivos);
        StopBridgeIfDevicesOff(); // aba escondida em Ajustes = recurso desligado: nem sobe a ponte
        _ = Dispositivos.StartIfEnabledAsync();
        Register(Notas);
        _ = AnnounceUpdateAsync();
        StartWatchers();
        // novas abas/serviços entram acima desta linha
        // Guarda antes: ApplyTabVisibility seleciona a 1ª aba e isso sobrescreveria LastTab.
        var last = settings.LastTab;
        ApplyTabVisibility();
        SelectedTab = Tabs.FirstOrDefault(t => t.Id == last) ?? Tabs.FirstOrDefault();
    }

    // Lembretes das tarefas, aviso de 5 min da agenda e a contagem da reunião na pílula.
    private void WireHoje(HojeViewModel hoje, AgendaViewModel agenda)
    {
        hoje.Reminder += t => Notify(new Peek("Lembrete", t.Text, "hoje")
        {
            Duration = TimeSpan.FromSeconds(15),
            Actions = new[] { new PeekAction("Feito", () => hoje.MarkDone(t)), new PeekAction("+10 min", () => hoje.Snooze(t, TimeSpan.FromMinutes(10))) },
        }, sound: true);
        // 5 min antes: alerta com "Entrar" se o evento tem link de reunião.
        agenda.Reminder += e => Notify(new Peek($"Em 5 min · {e.Title}", e.When, "hoje")
        {
            Tint = MeetingTint,
            Duration = TimeSpan.FromSeconds(15),
            Actions = e.JoinUrl is { } join
                ? new[] { new PeekAction("Entrar", () => { try { Process.Start(new ProcessStartInfo(join) { UseShellExecute = true }); } catch { } }) }
                : Array.Empty<PeekAction>(),
        }, sound: true);
        agenda.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgendaViewModel.ActivityText)) SetActivity(ActivityKind.Agenda, agenda.ActivityText);
        };
    }

    // Claude Code: sessão esperando na pílula, alertas de atenção/cota/permissão e o pipe dos hooks.
    private void WireClaude(ClaudeViewModel claude)
    {
        claude.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClaudeViewModel.ActivityText))
                SetActivity(ActivityKind.Claude, claude.ActivityText);
        };
        claude.Attention += info =>
            Notify(new Peek($"Claude · {info.ProjectName}", info.StatusText, "claude") { Tint = ClaudeTint }, _settings.ClaudeSoundEnabled);
        claude.LimitReached += (title, detail) => Notify(new Peek(title, detail, "claude") { Tint = WarningTint }, _settings.ClaudeSoundEnabled);
        // O servidor roda em background: volta pra UI thread antes de mexer na aba.
        // ponytail: sem Dispose — o pipe morre com o processo.
        _claudeServer.HookReceived += evt => Application.Current?.Dispatcher.BeginInvoke(() => claude.HandleHookEvent(evt));
        _claudeServer.PermissionRequested = evt => Application.Current is { } app
            ? app.Dispatcher.InvokeAsync(() => claude.RequestPermission(evt)).Task.Unwrap()
            : Task.FromResult<PermissionAnswer?>(null);
        // Botões no alerta; se ele sumir antes, a aba Claude tem os mesmos no cartão da sessão.
        claude.PermissionAsked += (info, answer, canAlways) =>
        {
            var actions = new List<PeekAction> { new("Permitir", () => answer(PermissionAnswer.Allow)) };
            if (canAlways) actions.Add(new("Sempre", () => answer(PermissionAnswer.AlwaysAllow)));
            actions.Add(new("Negar", () => answer(PermissionAnswer.Deny)));
            Notify(new Peek($"Claude · {info.ProjectName}", info.StatusText, "claude")
                { Duration = TimeSpan.FromSeconds(30), Actions = actions, Tint = ClaudeTint }, _settings.ClaudeSoundEnabled);
        };
        _claudeServer.Start();
    }

    private void Register(TabViewModel tab) => _allTabs.Add(tab);

    // Ids visíveis na ordem de TabOrder. "ajustes" nunca some (senão não dá pra reverter).
    public static List<string> VisibleIds(ICollection<string> registered, ICollection<string> hidden) =>
        TabOrder.Where(id => registered.Contains(id) && (id == "ajustes" || !hidden.Contains(id))).ToList();

    // Sincroniza Tabs com as preferências sem recriar a coleção (a aba aberta continua aberta).
    public void ApplyTabVisibility()
    {
        if (Dispositivos is not null) StopBridgeIfDevicesOff(); // null: chamado antes de criar as abas
        var ids = VisibleIds(_allTabs.Select(t => t.Id).ToList(), _settings.HiddenTabs);
        for (int i = Tabs.Count - 1; i >= 0; i--)
            if (!ids.Contains(Tabs[i].Id)) Tabs.RemoveAt(i);
        for (int i = 0; i < ids.Count; i++)
            if (i >= Tabs.Count || Tabs[i].Id != ids[i])
                Tabs.Insert(i, _allTabs.First(t => t.Id == ids[i]));
        if (SelectedTab is null || !Tabs.Contains(SelectedTab)) SelectedTab = Tabs.FirstOrDefault();
    }

    partial void OnSelectedTabChanged(TabViewModel? oldValue, TabViewModel? newValue)
    {
        if (Mode == IslandMode.Expandida)
        {
            SafeSetActive(oldValue, false);
            SafeSetActive(newValue, true);
        }
        if (newValue is not null && newValue.Id != _settings.LastTab)
        {
            _settings.LastTab = newValue.Id;
            SettingsStore.Save(_settings);
        }
    }

    public void Expand() { _machine.Expand(); Refresh(); }
    public void Collapse() { _machine.Collapse(); Refresh(); }
    // game: o app em tela cheia é um jogo (GameDetector) — vira faixa se a preferência estiver ligada.
    public void SetFullscreen(bool on, bool game = false) { _machine.SetFullscreen(on, game && _settings.GameStripEnabled); Refresh(); }

    public void SetActivity(ActivityKind kind, string? text, bool quiet = false) { _machine.SetActivity(kind, text, quiet); Refresh(); }
    public void RaisePeek(Peek peek) { _machine.RaisePeek(peek); Refresh(); }
    public void PeekExpired() { _machine.PeekDone(); Refresh(); }

    private readonly AgendaViewModel _agenda;

    public void OpenTab(string id)
    {
        var tab = Tabs.FirstOrDefault(t => t.Id == id);
        if (tab is not null) SelectedTab = tab;
        Expand();
    }

    // Clique no alerta: consome o alerta e abre a aba relacionada (ou só expande).
    public void OpenPeekTab()
    {
        var tabId = _machine.CurrentPeek?.TabId;
        var openPath = _machine.CurrentPeek?.OpenPath;
        _machine.PeekDone();
        if (openPath is not null)
        {
            try { Process.Start(new ProcessStartInfo(openPath) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warning(ex, "Não abri {Caminho}", openPath); }
            Refresh();
            return;
        }
        if (tabId is null) Expand();
        else OpenTab(tabId);
    }

    private void Refresh()
    {
        var before = Mode;
        ActivityText = _machine.ActivityText ?? "";
        Peek = _machine.CurrentPeek;
        ShowAudioBars = _machine.Mode == IslandMode.Discreta && _machine.CurrentActivity == ActivityKind.Midia;
        // A barrinha de progresso serve ao Pomodoro e ao timer: mostra o da atividade da vez.
        ShowPomodoroBar = _machine.Mode == IslandMode.Discreta && _machine.CurrentActivity is ActivityKind.Pomodoro or ActivityKind.Timer;
        if (_machine.CurrentActivity == ActivityKind.Timer) PomodoroProgress = TimerProgress;
        ShowCameraMic = _machine.Mode == IslandMode.Atividade && _machine.CurrentActivity == ActivityKind.CameraMic;
        ShowUpdating = _machine.Mode == IslandMode.Atividade && _machine.CurrentActivity == ActivityKind.Atualizacao;
        ShowJoin = _machine.Mode == IslandMode.Atividade && _machine.CurrentActivity == ActivityKind.Agenda && _agenda.CountdownEvent is { HasJoin: true };
        PillTint = TintFor(_machine.Mode, _machine.CurrentActivity, _machine.CurrentPeek, Pomodoro.Phase != PomodoroPhase.Focus,
            _agenda.CountdownEvent is { } meeting && meeting.Start - DateTime.Now <= TimeSpan.FromMinutes(1));
        Mode = _machine.Mode; // por último: a janela reage a Mode e já lê Peek/ActivityText novos
        UpdateGameTimer();
        if (before != IslandMode.Expandida && Mode == IslandMode.Expandida) SafeSetActive(SelectedTab, true);
        if (before == IslandMode.Expandida && Mode != IslandMode.Expandida) SafeSetActive(SelectedTab, false);
    }

    // Uma aba quebrada não pode derrubar a ilha.
    public static void SafeSetActive(TabViewModel? tab, bool active)
    {
        if (tab is null) return;
        try
        {
            tab.SetActive(active);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Aba {Tab} falhou em SetActive({Active})", tab.Id, active);
        }
    }
}
