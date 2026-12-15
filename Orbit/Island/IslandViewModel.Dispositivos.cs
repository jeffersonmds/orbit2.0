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

// Aparelhos: o que a ponte faz (BridgeHandlers), escolha do destino, envio PC → aparelho (caixa de saída),
// zonas de soltar e o texto da tela remota na pílula.
public sealed partial class IslandViewModel
{
    // Aba Dispositivos escondida em Ajustes = recurso desligado: some de todo lugar (Clipboard, atalho,
    // bandeja, desenho, arrastar pra ilha, avisos de print/download) e a ponte desliga.
    public bool DevicesOn => !_settings.HiddenTabs.Contains("dispositivos");

    private void StopBridgeIfDevicesOff()
    {
        if (!DevicesOn && Dispositivos.Enabled) Dispositivos.Enabled = false;
    }

    // O que a ponte faz de verdade. Roda em threads do Kestrel: o que toca UI/clipboard/SMTC
    // volta pra UI thread via Dispatcher.
    private BridgeHandlers BuildBridgeHandlers()
    {
        var ui = Application.Current.Dispatcher;
        var stats = new SystemStats();
        stats.Read(ram: false, disk: false); // 1ª leitura de CPU é sempre 0 (sem delta)
        var statsGate = new object();
        return new BridgeHandlers
        {
            OpenUrl = url =>
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return Task.CompletedTask;
            },
            GetClipboard = () => ui.InvokeAsync(() =>
                !ClipboardReader.IsPrivateNow() && System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : "").Task,
            // Decodifica fora do Dispatcher (foto grande travaria a ilha); só o clipboard volta pra UI.
            SetClipboardImage = async bytes =>
            {
                System.Windows.Media.Imaging.BitmapSource img;
                try { img = await Task.Run(() => PhotoDecoder.Decode(bytes)); }
                catch (Exception ex) { Log.Warning(ex, "Foto do aparelho: não decodificou"); return false; }
                return await ui.InvokeAsync(() => ClipboardReader.SetImage(img)).Task;
            },
            Outbox = _outbox,
            SetClipboard = text => ui.InvokeAsync(() =>
            {
                if (!ClipboardReader.SetText(text)) throw new InvalidOperationException("Clipboard ocupado");
            }).Task,
            GetNotes = () => ui.InvokeAsync(() => Notas.Text).Task,
            // Gravou só na memória: a ponte responde erro em vez de "salvas no PC".
            SetNotes = text => ui.InvokeAsync(() =>
            {
                Notas.Write(text);
                if (Notas.SaveError is { } err) throw new IOException(err);
            }).Task,
            Power = action =>
            {
                // Responde antes: suspender só retorna quando o PC acorda; desligar mataria a resposta.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    try { Orbit.Services.Power.Execute(action); }
                    catch (Exception ex) { Log.Warning(ex, "Ponte: falha em {Acao}", action); }
                });
                return Task.CompletedTask;
            },
            Media = command => ui.InvokeAsync(() => command switch
            {
                MediaCommand.PlayPause => NowPlaying.PlayPauseCommand.ExecuteAsync(null),
                MediaCommand.Next => NowPlaying.NextCommand.ExecuteAsync(null),
                _ => NowPlaying.PreviousCommand.ExecuteAsync(null),
            }).Task.Unwrap(),
            // Capa que o SMTC já entrega pra aba Controles (128 px), reencodada em PNG.
            GetCover = () => ui.InvokeAsync(() => NowPlaying.ThumbnailBytes).Task,
            GetMedia = () => ui.InvokeAsync(() =>
            {
                using var volume = new Volume();
                return new MediaState(
                    NowPlaying.HasSession ? NowPlaying.Title : null,
                    NowPlaying.HasSession ? NowPlaying.Subtitle : null,
                    NowPlaying.ActivityText is not null,
                    volume.Available ? volume.Percent : 0);
            }).Task,
            SetVolume = percent =>
            {
                using var volume = new Volume();
                volume.SetPercent(percent);
                return Task.CompletedTask;
            },
            GetStats = () =>
            {
                lock (statsGate)
                {
                    var s = stats.Read();
                    var (battery, charging) = Battery.Read();
                    return new StatsSnapshot(Math.Round(s.CpuPercent), Math.Round(s.Ram.UsedGb, 1), Math.Round(s.Ram.TotalGb, 1),
                        Math.Round(s.Disk.UsedGb), Math.Round(s.Disk.TotalGb), battery, charging);
                }
            },
            UploadFolder = () => BridgeRules.UploadFolder(_settings.BridgeUploadFolder),
            PcRoots = () => PcFiles.DefaultRoots(BridgeRules.UploadFolder(_settings.BridgeUploadFolder)),
            Push = _push,
            Screens = ScreenCapture.Screens,
            CaptureScreen = ScreenCapture.Capture,
            RemoteInput = Orbit.Services.RemoteInput.Execute,
            CursorPos = Orbit.Services.RemoteInput.CursorIn,
            Windows = OpenWindows.List,
            FocusWindow = OpenWindows.Focus,
            MicDevices = MicCapture.Devices,
            RemoteChanged = state => ui.BeginInvoke(() =>
            {
                SetActivity(ActivityKind.TelaRemota, RemoteActivity(state));
                Dispositivos.SetRemote(state);
            }),
            ValidTokens = ValidTokenHashes,
            Notify = e => ui.BeginInvoke(() => Notify(new Peek(PeekTitle(e), e.Detail, "dispositivos", e.OpenPath), false)),
        };
    }

    // Indicador de privacidade na pílula: tudo que o aparelho está usando agora.
    // 2+ aparelhos em tela cheia: o seletor não pode ir pra fila (apareceria muito depois, sem contexto).
    // blocked: tela cheia ou ilha escondida pela bandeja (o seletor ficaria invisível).
    public static DeviceChoice DecideChoice(int devices, bool blocked) =>
        devices == 0 ? DeviceChoice.None
        : devices == 1 ? DeviceChoice.Direct
        : blocked ? DeviceChoice.Blocked
        : DeviceChoice.Ask;

    // Um botão por aparelho (na ordem dada) e "Todos" com 2 ou mais. Quem chama ordena por CreatedAt.
    public static List<PeekAction> DeviceActions(IReadOnlyList<TokenInfo> devices, Action<IReadOnlyList<TokenInfo>> send)
    {
        var acts = devices.Select(d => new PeekAction(d.Name.Length > 12 ? d.Name[..12] + "…" : d.Name, () => send(new[] { d }))).ToList();
        if (devices.Count >= 2) acts.Add(new PeekAction("Todos", () => send(devices)));
        return acts;
    }

    // Hashes escolhidos que ainda existem (o aparelho pode ter sido revogado entre a escolha e o envio).
    public static List<string> LiveRecipients(IEnumerable<TokenInfo> chosen, IReadOnlyList<TokenInfo> current) =>
        chosen.Select(c => c.Hash).Where(h => current.Any(t => t.Hash == h)).ToList();

    // A janela marca quando a ilha está escondida pela bandeja.
    public bool UserHidden { get; set; }

    private List<TokenInfo> Devices() => _tokens.List().OrderBy(t => t.CreatedAt).ToList();

    // Todo envio PC → dispositivo passa por aqui. what: o que vai (aparece no seletor).
    public void ChooseDevice(string what, Action<IReadOnlyList<TokenInfo>> send)
    {
        if (!DevicesOn) return; // recurso desligado: nem o "Ligue a ponte"
        if (!_settings.BridgeEnabled) { RaisePeek(new Peek("Ligue a ponte", "Aba Dispositivos → Ponte ligada", "dispositivos")); return; }
        var devices = Devices();
        switch (DecideChoice(devices.Count, _machine.Fullscreen || UserHidden))
        {
            case DeviceChoice.None:
                RaisePeek(new Peek("Pareie um dispositivo", "Aba Dispositivos → Parear", "dispositivos"));
                break;
            case DeviceChoice.Direct:
                send(devices);
                break;
            case DeviceChoice.Blocked:
                ToastNotifier.Notify("Não mandei", _machine.Fullscreen
                    ? "Saia da tela cheia para escolher o dispositivo"
                    : "Mostre a ilha para escolher o dispositivo", false);
                break;
            default:
                Collapse(); // o alerta fica atrás do painel aberto
                RaisePeek(new Peek("Mandar para…", what, "dispositivos")
                {
                    Key = IslandMachine.DeviceChoiceKey,
                    Duration = TimeSpan.FromSeconds(10),
                    Actions = DeviceActions(devices, send),
                });
                break;
        }
    }

    // Caixa de saída: copia (fora da UI thread — pode ser arquivo grande), confirma na pílula e avisa
    // os dispositivos escolhidos, cujo toque abre "Recebidos do PC". name: nome amigável (só com 1 arquivo).
    public void SendFiles(IReadOnlyList<string> files, IReadOnlyList<TokenInfo> to, string? name = null)
    {
        if (files.Count == 0 || !DevicesOn) return; // aviso antigo na tela depois de esconder a aba
        var live = LiveRecipients(to, _tokens.List());
        if (live.Count == 0) { RaisePeek(new Peek("Dispositivo revogado", "Nada foi copiado", "dispositivos")); return; }
        // Copiar até 2 GB demora: a pílula mostra "Preparando 2/5" e um clique nela cancela.
        // Um envio novo não cancela o anterior: só passa a ser o mostrado (e o cancelável) na pílula.
        var cts = _sendCts = new System.Threading.CancellationTokenSource();
        var ui = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            var added = new List<OutboxItem>();
            for (int i = 0; i < files.Count && !cts.IsCancellationRequested; i++)
            {
                var f = files[i];
                var text = SendProgressText(i, files.Count, Path.GetFileName(f));
                ui?.BeginInvoke(() => { if (_sendCts == cts) SetActivity(ActivityKind.Envio, text); });
                try { if (_outbox.AddFile(f, DateTime.Now, live, files.Count == 1 ? name : null, cts.Token) is { } item) added.Add(item); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warning(ex, "Mandar pro dispositivo: não copiou {Arquivo}", f); }
            }
            ui?.BeginInvoke(() =>
            {
                if (_sendCts == cts) { _sendCts = null; SetActivity(ActivityKind.Envio, null); }
                if (cts.IsCancellationRequested)
                {
                    // cancelado: o que já tinha ido pra caixa de saída sai também (nada pela metade no aparelho)
                    foreach (var item in added) foreach (var d in live) _outbox.Remove(item.Id, d);
                    RaisePeek(new Peek("Envio cancelado", added.Count > 0 ? $"{added.Count} arquivo(s) retirados" : null, null));
                }
                else Announce(added, files.Count, live);
                cts.Dispose();
            });
        });
    }

    private System.Threading.CancellationTokenSource? _sendCts;

    public static string SendProgressText(int index, int total, string file) =>
        (total == 1 ? "Preparando " + file : $"Preparando {index + 1}/{total} · {file}") + " — clique pra cancelar";


    // Clique na pílula com o envio na vez: cancela em vez de abrir a ilha.
    public bool CancelSendIfShowing()
    {
        if (_sendCts is null || _machine.Mode != IslandMode.Atividade || _machine.CurrentActivity != ActivityKind.Envio) return false;
        _sendCts.Cancel();
        return true;
    }

    public enum ClipSend { Files, Image, Text, Private, Empty }

    // O que mandar do clipboard: arquivos copiados no Explorer vão como os originais; senha copiada
    // de gerenciador (privado) nunca sai do PC.
    public static ClipSend DecideClip(string[]? files, bool isPrivate, bool hasImage, string? text) =>
        isPrivate ? ClipSend.Private
        : files is { Length: > 0 } ? ClipSend.Files
        : hasImage ? ClipSend.Image
        : !string.IsNullOrWhiteSpace(text) ? ClipSend.Text
        : ClipSend.Empty;

    // Ctrl+Alt+I / bandeja: manda o que estiver no clipboard agora (só escolhe o destino com conteúdo válido).
    public void SendClipboard()
    {
        string[]? files = null;
        try { if (System.Windows.Clipboard.ContainsFileDropList()) files = SendToDevice.FilesFrom(System.Windows.Clipboard.GetFileDropList().Cast<string>()); }
        catch (Exception ex) { Log.Warning(ex, "Mandar clipboard: não leu os arquivos"); }
        // com arquivos não decodifica nada, mas o marcador de privado vale igual
        var snap = files is { Length: > 0 } ? (ClipboardReader.IsPrivateNow() ? new ClipSnapshot(null, null, true) : null) : ClipboardReader.Read();
        switch (DecideClip(files, snap?.IsPrivate == true, snap?.Image is not null, snap?.Text))
        {
            case ClipSend.Files:
                ChooseDevice(files!.Length == 1 ? Path.GetFileName(files[0]) : $"{files.Length} arquivos", d => SendFiles(files, d));
                break;
            case ClipSend.Image:
                var png = Path.Combine(Path.GetTempPath(), $"orbit-clip-{Guid.NewGuid():N}.png");
                try
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(snap!.Image!));
                    using (var fs = File.Create(png)) enc.Save(fs);
                    ChooseDevice("imagem", d => SendFiles(new[] { png }, d, $"imagem-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
                }
                catch (Exception ex) { Log.Warning(ex, "Mandar clipboard: não salvou a imagem"); }
                break;
            case ClipSend.Text:
                var text = snap!.Text!;
                ChooseDevice("texto", d => SendText(text, d));
                break;
            case ClipSend.Private:
                RaisePeek(new Peek("Não mandei", "Conteúdo privado (senha?) fica só no PC", "clipboard"));
                break;
            default:
                RaisePeek(new Peek("Nada pra mandar", "Selecione algo e aperte Ctrl+Alt+I", "clipboard"));
                break;
        }
    }

    public void SendText(string text, IReadOnlyList<TokenInfo> to)
    {
        var live = LiveRecipients(to, _tokens.List());
        if (live.Count == 0) { RaisePeek(new Peek("Dispositivo revogado", "Nada foi copiado", "dispositivos")); return; }
        var item = _outbox.AddText(text, DateTime.Now, live);
        Announce(item is null ? new() : new() { item }, 1, live);
    }

    private void Sweep()
    {
        _outbox.Sweep(DateTime.Now);
        DeleteOldTemp(Path.GetTempPath(), DateTime.Now);
    }

    // PNGs que a ilha cria pra mandar ao aparelho (já copiados pra caixa de saída, ou envio cancelado).
    // Uma hora de folga: um envio em andamento ainda lê o arquivo.
    public static void DeleteOldTemp(string dir, DateTime now)
    {
        foreach (var pattern in new[] { "orbit-clip-*.png", "orbit-desenho-*.png" })
            foreach (var f in Directory.EnumerateFiles(dir, pattern))
                try { if (now - File.GetLastWriteTime(f) > TimeSpan.FromHours(1)) File.Delete(f); } catch { }
    }

    private void Announce(List<OutboxItem> added, int asked, IReadOnlyList<string> live)
    {
        if (added.Count == 0) { RaisePeek(new Peek("Não deu pra mandar", "Arquivo sumiu ou passa de 2 GB", "dispositivos")); return; }
        var (title, body) = OutboxAnnouncement(added);
        var current = _tokens.List();
        var dest = live.Count == 1 ? $"Mandado para {current.FirstOrDefault(t => t.Hash == live[0])?.Name ?? "dispositivo"}" : $"Mandado para {live.Count} dispositivos";
        RaisePeek(new Peek(dest, body + (added.Count < asked ? $" ({asked - added.Count} falharam)" : ""), "dispositivos"));
        _ = _push.SendAsync(title, body, ValidTokenHashes(), onlyTokens: added.SelectMany(i => i.Recipients ?? Array.Empty<string>()).ToHashSet(), url: OutboxPushUrl(added));
    }

    public sealed record DropTarget(string Label, IReadOnlyList<TokenInfo> Devices);
    public ObservableCollection<DropTarget> DropTargets { get; } = new();

    // Zonas de soltar: uma por aparelho + "Todos"; com um aparelho, zona única com o nome dele.
    public void BuildDropTargets()
    {
        // Ponte desligada: sem zonas, o drop cai em ChooseDevice ("Ligue a ponte").
        var devices = _settings.BridgeEnabled ? Devices() : new List<TokenInfo>();
        var want = new List<DropTarget>();
        if (devices.Count == 1) want.Add(new DropTarget(devices[0].Name, devices));
        else
        {
            foreach (var d in devices) want.Add(new DropTarget(d.Name, new[] { d }));
            if (devices.Count >= 2) want.Add(new DropTarget("Todos", devices));
        }
        // Já igual: não mexe (Clear destrói o Border sob o cursor e o WPF dispara DragEnter de novo).
        if (want.Count == DropTargets.Count && want.Zip(DropTargets).All(z => z.First.Label == z.Second.Label
            && z.First.Devices.Select(t => t.Hash).SequenceEqual(z.Second.Devices.Select(t => t.Hash)))) return;
        DropTargets.Clear();
        foreach (var t in want) DropTargets.Add(t);
    }

    public static (string Title, string Body) OutboxAnnouncement(IReadOnlyList<OutboxItem> added)
    {
        if (added.Count > 1) return ($"{added.Count} arquivos do PC", string.Join(", ", added.Select(i => i.Name)));
        var i = added[0];
        if (i.Text is { } t)
            return IsLink(t) ? ("Link do PC", t.Trim()) : ("Texto do PC", t.Length > 160 ? t[..160].TrimEnd() + "…" : t);
        return ("Arquivo do PC", $"{i.Name} · {Orbit.Tabs.Stats.StatsViewModel.FormatBytes(i.Size)}");
    }

    // Link sozinho: tocar no aviso abre o próprio link no aparelho. O resto abre "Recebidos do PC"
    // (texto precisa de um toque na página pra ir pro clipboard — regra do iOS).
    public static string OutboxPushUrl(IReadOnlyList<OutboxItem> added) =>
        added is [{ Text: { } t }] && IsLink(t) ? t.Trim() : "./#recebidos";

    private static bool IsLink(string t) => ClipHistory.ClassifyText(t) == ClipKind.Link;

    // ponytail: aparelhos comparados pelo nome (RemoteState só tem nomes); dois com o mesmo nome parecem um só.
    public static string? RemoteActivity(RemoteState s)
    {
        var viewer = s.Viewer ?? "Aparelho";
        var controller = s.Controller ?? "Aparelho";
        var screen = s.Controlling
            ? (s.Viewing && viewer != controller ? $"{viewer} vendo a tela · {controller} controlando o PC" : controller + " controlando o PC")
            : s.Viewing ? viewer + " vendo a tela" : null;
        var screenDevices = new[] { s.Viewing ? s.Viewer : null, s.Controlling ? s.Controller : null };
        if (s.Listening)
        {
            var mic = s.Listener ?? "Aparelho";
            screen = screen is null ? "Microfone no " + mic
                : screen + (screenDevices.All(d => d is null || d == s.Listener) ? " · microfone" : " · Microfone no " + mic);
        }
        if (s.Camera is not { } cam) return screen;
        if (screen is null) return cam + " vendo a câmera";
        var others = screenDevices.Append(s.Listening ? s.Listener : null);
        return screen + (others.All(d => d is null || d == cam) ? " · câmera" : " · Câmera no " + cam);
    }

    private IReadOnlyCollection<string> ValidTokenHashes() => _tokens.List().Select(t => t.Hash).ToHashSet();

    // Entradas do PC → aparelho: botão da aba Clipboard e Explorer → Enviar para.
    private void WireSendToDevice()
    {
        Clips.SendToDeviceRequested += item =>
        {
            if (item.Kind == ClipKind.Image && item.ImagePath is { } img)
                ChooseDevice("imagem", d => SendFiles(new[] { img }, d, $"imagem-{item.CopiedAt:yyyyMMdd-HHmmss}.png"));
            else if (item.Text is { } text) ChooseDevice("texto", d => SendText(text, d));
        };
        // Explorer → Enviar para → "Dispositivo (Orbit)" chega por pipe (thread do pool).
        SendToDevice.Listen(files => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (files.Length == 0) return;
            ChooseDevice(files.Length == 1 ? Path.GetFileName(files[0]) : $"{files.Length} arquivos", d => SendFiles(files, d));
        }), _sendToCts.Token);
    }
}
