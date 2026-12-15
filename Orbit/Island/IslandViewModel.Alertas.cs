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

// Alertas: Notify (ponto único), recentes da bandeja e os alertas montados aqui (timer, Pomodoro, chuva, print,
// download, sinais do sistema).
public sealed partial class IslandViewModel
{
    // Ponto único de alerta dos serviços/abas. Em tela cheia com a preferência ligada vira
    // toast do Windows; senão é peek na pílula (com bip curto, já que o peek é silencioso).
    // Avisos de verdade (Claude, Pomodoro, ponte, chuva), pro menu "Alertas recentes" da bandeja:
    // um alerta que passou enquanto você não olhava não some de vez.
    private readonly List<Peek> _recent = new();
    public const int MaxRecent = 15;

    public IReadOnlyList<(string Label, Action Open)> RecentAlerts() =>
        _recent.AsEnumerable().Reverse().Select(p => (RecentLabel(p), (Action)(() => OpenRecent(p)))).ToList();

    public static string RecentLabel(Peek p) =>
        $"{p.CreatedAt:HH:mm}  {p.Title}" + (string.IsNullOrEmpty(p.Detail) ? "" : " · " + p.Detail);

    private void OpenRecent(Peek p)
    {
        if (p.OpenPath is not null)
        {
            try { Process.Start(new ProcessStartInfo(p.OpenPath) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warning(ex, "Não abri {Caminho}", p.OpenPath); }
        }
        else if (p.TabId is not null) OpenTab(p.TabId);
        else Expand();
    }

    public void Notify(Peek peek, bool sound)
    {
        _recent.Add(peek);
        if (_recent.Count > MaxRecent) _recent.RemoveAt(0);
        // Também no aparelho (Web Push), com a ponte ligada. Eventos causados pelo próprio aparelho
        // (link aberto, arquivo recebido) não voltam pra ele.
        if (DevicesOn && _settings.BridgeEnabled && peek.TabId != "dispositivos")
            _ = _push.SendAsync(peek.Title, peek.Detail ?? "", ValidTokenHashes());
        if (ShouldToast(_machine.Fullscreen, _settings.AlertsAsToastInFullscreen))
        {
            ToastNotifier.Notify(peek.Title, peek.Detail ?? "", sound);
            return;
        }
        if (sound && !_machine.Fullscreen) SystemSounds.Asterisk.Play();
        RaisePeek(peek);
    }

    public static bool ShouldToast(bool fullscreen, bool preferToast) => fullscreen && preferToast;

    // "iPad · Link aberto no PC"; sem aparelho (ex.: pareamento) fica só o título.
    public static string PeekTitle(BridgeEvent e) => e.Device is { Length: > 0 } d ? d + " · " + e.Title : e.Title;

    private void OnTimerFinished(string? name, int minutes) =>
        Notify(new Peek(name is null ? "Timer acabou" : $"{name} · acabou", $"{minutes} min", "foco") { Tint = TimerTint }, true);

    private void OnPomodoroPhase(PomodoroPhase phase, int minutes)
    {
        if (phase != PomodoroPhase.Focus) // um foco acabou de fechar: grava a contagem do dia
        {
            _settings.FocusToday = Pomodoro.FocusToday;
            _settings.FocusDay = Pomodoro.FocusDay;
            SettingsStore.Save(_settings);
        }
        Notify(new Peek(PomodoroViewModel.PhaseLabel(phase), $"{minutes} min", "foco")
            { Tint = phase == PomodoroPhase.Focus ? null : BreakTint }, _settings.PomodoroSoundEnabled);
    }

    private async Task CheckRainAsync()
    {
        if (!_settings.RainAlertEnabled) return;
        _rainLocation ??= await _api.GetLocationAsync();
        if (_rainLocation is null || await _api.GetRainAsync(_rainLocation.Lat, _rainLocation.Lon) is not { } f) return;
        if (_rain.Next(f) is { } minutes)
            Notify(new Peek(RainAlert.Text(minutes), _rainLocation.City, "hoje"), false); // Notify: vai pro aparelho também
    }

    // Print novo: 6 s com um botão por aparelho (+ "Todos") e "Abrir"; sem aparelhos, só "Abrir".
    public Peek ScreenshotPeek(string path, IReadOnlyList<TokenInfo> devices)
    {
        var actions = DeviceActions(devices, d => SendFiles(new[] { path }, d));
        actions.Add(new PeekAction("Texto", () => _ = CopyTextFromImageAsync(path)));
        actions.Add(new PeekAction("Abrir", () =>
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warning(ex, "Não abri o print"); }
        }));
        return new Peek("Print salvo", Path.GetFileName(path), null) { Key = "print", Duration = TimeSpan.FromSeconds(6), Actions = actions };
    }

    // "Texto" no aviso de print: OCR do Windows, texto vai pro clipboard e a pílula diz quantas linhas.
    private async Task CopyTextFromImageAsync(string path)
    {
        var text = await TextFromImage.FromFileAsync(path);
        if (!string.IsNullOrEmpty(text))
        {
            if (ClipboardReader.SetText(text)) await Clips.IngestAsync(new ClipSnapshot(text, null, false)); // entra no histórico
            else text = null;
        }
        RaisePeek(new Peek(TextFromImage.Summary(text), string.IsNullOrEmpty(text) ? null : text.Split('\n')[0], "clipboard")
            { Key = "ocr", Duration = TimeSpan.FromSeconds(3) });
    }

    // Download terminado: 8 s com "Abrir", "Pasta" (Explorer com o arquivo selecionado) e um botão por aparelho.
    public Peek DownloadPeek(string path, IReadOnlyList<TokenInfo> devices)
    {
        var actions = new List<PeekAction>
        {
            new("Abrir", () =>
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Warning(ex, "Não abri o download"); }
            }),
            new("Pasta", () =>
            {
                try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
                catch (Exception ex) { Log.Warning(ex, "Não abri a pasta do download"); }
            }),
        };
        actions.AddRange(DeviceActions(devices, d => SendFiles(new[] { path }, d)));
        return new Peek("Download concluído", Path.GetFileName(path), null) { Key = "download", Duration = TimeSpan.FromSeconds(8), Actions = actions };
    }

    public static bool SignalAllowed(OrbitSettings s, SignalKind kind) =>
        s.SystemSignalsEnabled && !s.MutedSignals.Contains(kind.ToString());

    // Volume some rápido (1,5 s); PC no limite fica 6 s (e o clique abre Stats); os outros 2,5 s. A mesma chave substitui o alerta anterior.
    public static Peek SignalPeek(SystemSignal s) => new(s.Title, s.Detail, s.Kind == SignalKind.PcLimit ? "stats" : null)
    {
        Key = "sinal:" + s.Kind,
        Warning = s.Kind == SignalKind.PcLimit,
        Tint = s.Low ? WarningTint : null,
        Duration = TimeSpan.FromSeconds(s.Kind switch { SignalKind.Volume => 1.5, SignalKind.PcLimit => 6, _ => 2.5 }),
        Level = s.Level,
    };

    // Vigias de fundo que viram alerta ou atividade: --notify, câmera/mic, faixa do jogo, sinais do sistema, print,
    // download, chuva e a faxina da caixa de saída.
    private void StartWatchers()
    {
        // `Orbit.exe --notify`: alerta de qualquer script (com a ponte ligada, vai pros aparelhos também).
        NotifyCommand.Listen(m => Application.Current?.Dispatcher.BeginInvoke(() =>
            Notify(new Peek(m.Title, m.Detail, null), m.Sound)), _sendToCts.Token);
        // Quem está usando câmera/microfone: o watcher avisa (thread própria) e a pílula mostra.
        _cameraMicClock.Tick += (_, _) => ShowCameraMicActivity();
        _cameraMic.Changed += uses => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _cameraMicUses = uses;
            MicMuted = MicMute.IsMuted() == true; // mudado fora (Configurações do Windows) também aparece
            if (uses.Count > 0) _cameraMicClock.Start(); else _cameraMicClock.Stop();
            ShowCameraMicActivity();
        });
        _cameraMic.Start();
        MicMuted = MicMute.IsMuted() == true;
        _gameTimer.Tick += async (_, _) => await SampleGameAsync();
        // Eventos do sistema: alerta curto na pílula (não vai pro aparelho nem vira toast em tela cheia).
        _signals.Raised += sig => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (SignalAllowed(_settings, sig.Kind)) RaisePeek(SignalPeek(sig));
        });
        _signals.Start();
        _screenshots.Captured += path => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_settings.ScreenshotOfferEnabled) RaisePeek(ScreenshotPeek(path, DevicesOn && _settings.BridgeEnabled ? Devices() : Array.Empty<TokenInfo>()));
        });
        _screenshots.Start();
        _downloads.Finished += path => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_settings.DownloadOfferEnabled) RaisePeek(DownloadPeek(path, DevicesOn && _settings.BridgeEnabled ? Devices() : Array.Empty<TokenInfo>()));
        });
        _downloads.Start();
        // "Vai chover": a cada 20 min (1ª checagem 1 min depois de abrir, pra não disputar o começo).
        _rainTimer.Tick += async (_, _) => { _rainTimer.Interval = TimeSpan.FromMinutes(20); await CheckRainAsync(); };
        _rainTimer.Interval = TimeSpan.FromMinutes(1);
        _rainTimer.Start();
        // Faxina: itens vencidos da caixa de saída e PNGs temporários de print/desenho pra aparelho.
        Sweep();
        _sweepTimer.Tick += (_, _) => Sweep();
        _sweepTimer.Start();
    }
}
