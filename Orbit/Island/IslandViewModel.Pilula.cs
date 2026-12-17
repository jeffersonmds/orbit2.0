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

// Pílula: o que ela mostra além do texto (cor, barrinhas, câmera/mic, faixa do jogo) e os cliques com atividade na vez.
public sealed partial class IslandViewModel
{
    // Barrinhas no ritmo do som: só com a pílula em Atividade e a música como atividade da vez.
    [ObservableProperty] private bool _showAudioBars;
    private string? _lastTrack;
    private string? _mediaText;
    private bool _mediaAudible = true;

    // O app diz que está tocando (a janela então mede se sai som de verdade).
    public bool MediaPlaying => _mediaText is not null;

    // Sem som saindo do PC: a pílula de mídia some, mesmo com o app dizendo "tocando".
    public void SetMediaAudible(bool audible)
    {
        if (_mediaAudible == audible) return;
        _mediaAudible = audible;
        UpdateMediaActivity();
    }

    private void UpdateMediaActivity() => SetActivity(ActivityKind.Midia, _mediaAudible ? _mediaText : null, quiet: true);
    // Câmera/microfone em uso: a pílula troca o texto pelo desenho próprio (bolinha, nome, ícones, tempo).
    [ObservableProperty] private bool _showCameraMic;
    [ObservableProperty] private bool _showPomodoroBar;
    [ObservableProperty] private bool _showUpdating;
    // Contagem da reunião com link: "Entrar" visível na pílula (o clique na pílula já entra).
    [ObservableProperty] private bool _showJoin;
    // Cor de fundo da pílula (#RRGGBB) quando o que ela mostra é importante; null = preta.
    [ObservableProperty] private string? _pillTint;

    // Escuras o bastante pro texto branco ficar legível em cima.
    // Por significado: Claude, pausa, reunião, hora de algo (timer), algo acabando (cota, bateria).
    public const string ClaudeTint = "#C15F3C", BreakTint = "#248A3D", MeetingTint = "#2B63C6",
        TimerTint = "#8F6A00", WarningTint = "#B34700";

    // Só a pílula (alerta ou atividade) muda de cor; painel aberto, jogo e repouso continuam pretos.
    // Fundo da pílula: com texto (alerta/atividade), a cor misturada ao preto pra o texto contrastar (o ícone leva a
    // cor cheia); a pílula fininha (Discreta) não tem texto e usa a cor cheia pra ser vista. null = preto.
    public const string PillBlack = "#0E0E10"; // = IslandBg
    public const double TintStrength = 0.4;

    public static string PillColor(string? tint, IslandMode mode)
    {
        if (tint is null) return PillBlack;
        if (mode == IslandMode.Discreta) return tint;
        static int Ch(string hex, int i) => Convert.ToInt32(hex.Substring(1 + 2 * i, 2), 16);
        var mix = new int[3];
        for (int i = 0; i < 3; i++) mix[i] = (int)Math.Round(Ch(PillBlack, i) + (Ch(tint, i) - Ch(PillBlack, i)) * TintStrength);
        return $"#{mix[0]:X2}{mix[1]:X2}{mix[2]:X2}";
    }

    // meetingNow: a reunião da contagem começa em até 1 min (ou já começou).
    public static string? TintFor(IslandMode mode, ActivityKind? activity, Peek? peek, bool pomodoroBreak, bool meetingNow = false) => mode switch
    {
        IslandMode.Alerta => peek?.Tint,
        IslandMode.Atividade or IslandMode.Discreta => activity switch
        {
            ActivityKind.Claude => ClaudeTint, // a atividade do Claude só existe com sessão esperando você
            ActivityKind.Pomodoro when pomodoroBreak => BreakTint,
            ActivityKind.Agenda when meetingNow => MeetingTint,
            _ => null,
        },
        _ => null,
    };
    [ObservableProperty] private double _pomodoroProgress;
    private double TimerProgress { get; set; }
    [ObservableProperty] private CameraMicDisplay? _cameraMicView;

    // Formato notch (Ajustes): orelhas côncavas nos cantos de cima da pílula.
    public bool NotchShape => _settings.NotchShape;

    // Mudo global do microfone (Ctrl+Alt+M / Controles). Lido de novo a cada mudança de uso do microfone.
    [ObservableProperty] private bool _micMuted;

    // Faixa do jogo em tela cheia: amostra a cada 2 s, só enquanto ela aparece (contrato de leveza).
    [ObservableProperty] private string _gameStatsText = "";
    private readonly System.Windows.Threading.DispatcherTimer _gameTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SystemStats _gameSys = new();
    private readonly GpuStats _gameGpu = new();
    private bool _gameBusy, _gameReset;

    // Mudo global: alerta curto (substitui o anterior) e o ícone do microfone na pílula muda.
    public bool? ToggleMicMute()
    {
        var muted = MicMute.Toggle();
        MicMuted = muted == true;
        RaisePeek(new Peek(muted switch { true => "Microfone mudo", false => "Microfone ligado", null => "Nenhum microfone" }, null, "controles")
            { Key = "mic-mudo", Duration = TimeSpan.FromSeconds(2), Compact = true });
        ShowCameraMicActivity();
        return muted;
    }

    private async Task SampleGameAsync()
    {
        if (_gameBusy) return;
        _gameBusy = true;
        try
        {
            bool reset = _gameReset;
            _gameReset = false;
            var (sys, gpu) = await Task.Run(() =>
            {
                if (reset) _gameGpu.Reset(); // aqui, em sequência com a leitura (nunca em paralelo)
                return (_gameSys.Read(disk: false), _gameGpu.Read());
            });
            if (Mode == IslandMode.Jogo) GameStatsText = GameStats(sys.CpuPercent, gpu, sys.Ram.Percent, DateTime.Now);
        }
        catch (Exception ex) { Log.Warning(ex, "Faixa do jogo: falha ao amostrar"); }
        finally { _gameBusy = false; }
    }

    public static string GameStats(double cpu, double gpu, double ram, DateTime now) =>
        $"CPU {cpu:0}%   GPU {gpu:0}%   RAM {ram:0}%   {now:HH:mm}";

    private void UpdateGameTimer()
    {
        if (Mode == IslandMode.Jogo)
        {
            if (_gameTimer.IsEnabled) return;
            GameStatsText = GameStats(0, 0, 0, DateTime.Now); // 1ª leitura de CPU/GPU sempre volta 0 (sem delta)
            _gameTimer.Start();
            _ = SampleGameAsync();
        }
        else if (_gameTimer.IsEnabled)
        {
            _gameTimer.Stop();
            _gameReset = true; // a próxima partida não faz média com o tempo parado
        }
    }

    // Clique na pílula com a reunião na vez: entra nela em vez de abrir a ilha.
    // Clique na pílula com Pomodoro/timer na vez: abre direto na aba Foco.
    public bool OpenFocusIfShowing()
    {
        if (_machine.Mode is not (IslandMode.Atividade or IslandMode.Discreta)
            || _machine.CurrentActivity is not (ActivityKind.Pomodoro or ActivityKind.Timer)) return false;
        OpenTab("foco");
        return true;
    }

    public bool JoinMeetingIfShowing() =>
        _machine.Mode == IslandMode.Atividade && _machine.CurrentActivity == ActivityKind.Agenda && _agenda.JoinCountdown();

    private void ShowCameraMicActivity()
    {
        CameraMicView = CameraMicWatcher.Display(_cameraMicUses, DateTime.Now, MicMuted, _agenda.Ongoing(DateTime.Now)?.Title);
        SetActivity(ActivityKind.CameraMic, CameraMicWatcher.Describe(_cameraMicUses, DateTime.Now));
    }

    // Serviços de fundo que viram atividade na pílula: Pomodoro, timers e mídia tocando.
    private void WirePill()
    {
        Pomodoro.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PomodoroViewModel.ActivityText))
            {
                // Primeiro minuto da fase com a pílula cheia (dá pra ver o tempo); depois só a barrinha.
                SetActivity(ActivityKind.Pomodoro, Pomodoro.ActivityText, quiet: Pomodoro.Elapsed >= TimeSpan.FromMinutes(1));
                if (_machine.CurrentActivity != ActivityKind.Timer) PomodoroProgress = Pomodoro.ElapsedFraction;
            }
        };
        Timer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TimersViewModel.ActivityText)) return;
            var now = DateTime.Now;
            SetActivity(ActivityKind.Timer, Timer.ActivityText, quiet: Timer.Quiet(now));
            TimerProgress = Timer.Fraction(now);
        };
        NowPlaying.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NowPlayingViewModel.ActivityText))
            {
                var text = NowPlaying.ActivityText;
                _mediaText = text;
                UpdateMediaActivity();
                // Pílula discreta não mostra o título: avisa por alguns segundos quando começa a tocar ou troca.
                if (text is not null && text != _lastTrack)
                {
                    _machine.RaiseAmbientPeek(new Peek(text.TrimStart('▶', ' '), null, "controles") { Key = "midia", Duration = TimeSpan.FromSeconds(4), Compact = true, Image = NowPlaying.Thumbnail });
                    Refresh();
                }
                _lastTrack = text;
            }
        };
    }
}
