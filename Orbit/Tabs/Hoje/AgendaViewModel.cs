using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orbit.Models;
using Orbit.Services;

namespace Orbit.Tabs.Hoje;

// Agenda dos links iCal de Ajustes. Roda com a ilha recolhida (o aviso de 5 min não pode depender da aba
// aberta): busca a cada 15 min e só com link configurado; o aviso é um timer único até o próximo evento.
public sealed partial class AgendaViewModel : ObservableObject
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(15), Before = TimeSpan.FromMinutes(5), Window = TimeSpan.FromMinutes(10), Grace = TimeSpan.FromMinutes(5);
    private const int MaxShown = 4;

    private readonly ApiService _api;
    private readonly OrbitSettings _settings;
    private readonly DispatcherTimer _fetch = new() { Interval = Every };
    private readonly DispatcherTimer _remind = new();
    private readonly DispatcherTimer _countdown = new();
    private readonly HashSet<string> _alerted = new();
    // Última resposta boa de cada link: um link que falha mostra a leitura anterior em vez de sumir.
    // ponytail: só em memória; abrir o Orbit já sem rede começa sem agenda (no disco seria a agenda em claro).
    private readonly Dictionary<string, string> _lastGood = new();
    private List<AgendaEvent> _events = new();
    private string _urlsAt = "";
    private DateTime? _fetchedAt;
    private bool _fetching;

    public ObservableCollection<AgendaEvent> Today { get; } = new();
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private string? _empty;
    [ObservableProperty] private string _heading = "Agenda";
    [ObservableProperty] private string? _more;
    // Pílula: "Daily · 9 min" nos 10 min antes de um evento (só com o aviso ligado em Ajustes).
    [ObservableProperty] private string? _activityText;
    public AgendaEvent? CountdownEvent { get; private set; }

    // Dia mostrado (semana da aba Hoje); volta pra hoje a cada abertura.
    public DateTime Day { get; private set; } = DateTime.Today;
    public HashSet<DateTime> Days { get; private set; } = new();

    // Tarefas com horário do dia pedido (a aba Hoje fornece); entram na lista junto dos eventos.
    public Func<DateTime, IEnumerable<AgendaEvent>>? Tasks { get; set; }

    // Tarefas mudaram: redesenha a lista e os pontinhos sem buscar de novo.
    public void Republish() => Publish();

    // Lista ou dias com evento mudaram (a semana redesenha os pontinhos).
    public event Action? Changed;

    // Evento começando em 5 min (só com o aviso ligado em Ajustes).
    public event Action<AgendaEvent>? Reminder;

    public AgendaViewModel(ApiService api, OrbitSettings settings)
    {
        _api = api;
        _settings = settings;
        _fetch.Tick += async (_, _) => await Refresh();
        _remind.Tick += (_, _) => { _remind.Stop(); Fire(); };
        _countdown.Tick += (_, _) => UpdateCountdown();
    }

    // Reunião acontecendo agora (a pílula de câmera/mic mostra o nome dela).
    public AgendaEvent? Ongoing(DateTime now) => Agenda.Ongoing(_events, now, TimeSpan.FromMinutes(5));

    // Clique na pílula com a contagem na vez: entra na reunião (false = sem link, segue o clique normal).
    public bool JoinCountdown()
    {
        if (CountdownEvent is not { HasJoin: true } e) return false;
        Join(e);
        return true;
    }

    [RelayCommand]
    private void Join(AgendaEvent e)
    {
        if (e.JoinUrl is { } url) try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public void Start()
    {
        _fetch.Start();
        _ = Refresh();
    }

    // Aba Hoje aberta: link novo/removido em Ajustes ou dado velho busca de novo; senão só tira o que já acabou.
    // newDay: virou o dia com a aba aberta; busca de novo porque a semana buscada pode ser a anterior.
    public void Touch(bool newDay = false)
    {
        Day = DateTime.Today;
        if (newDay || UrlsKey() != _urlsAt || Freshness.IsStale(_fetchedAt, Every, DateTime.Now)) _ = Refresh();
        else Publish();
    }

    // Dia todo primeiro, depois por horário; tarefa empata depois do evento que começa na mesma hora.
    public static List<AgendaEvent> Merge(IEnumerable<AgendaEvent> events, IEnumerable<AgendaEvent>? tasks) =>
        events.Concat(tasks ?? Enumerable.Empty<AgendaEvent>())
            .OrderBy(e => !e.AllDay).ThenBy(e => e.Start).ThenBy(e => e.IsTask).ToList();

    public void Show(DateTime day)
    {
        Day = day.Date;
        Publish();
    }

    private List<string> Urls() => _settings.CalendarUrls.Select(Agenda.NormalizeUrl).OfType<string>().Distinct().ToList();
    private string UrlsKey() => string.Join("\n", Urls());

    private async Task Refresh()
    {
        var urls = Urls();
        Enabled = urls.Count > 0;
        if (_fetching) return;
        if (!Enabled)
        {
            _events = new();
            _urlsAt = "";
            Status = null;
            Publish();
            Plan();
            return;
        }
        _fetching = true;
        try
        {
            // Semana inteira (de segunda) pros pontinhos; no domingo vai até amanhã pro aviso de segunda cedo.
            var from = WeekStart(DateTime.Today);
            var to = new[] { from.AddDays(7), DateTime.Today.AddDays(2) }.Max();
            var fresh = await Task.WhenAll(urls.Select(_api.GetTextAsync));
            var texts = WithLastGood(urls, fresh, _lastGood);
            int failed = fresh.Count(t => t is null), stale = texts.Count(t => t is not null) - (urls.Count - failed);
            // Cor pela posição do link em Ajustes: estável enquanto a lista não muda. Texto em cache é reparseado:
            // a janela (semana) anda e a recorrência sai certa mesmo dias depois.
            if (texts.Any(t => t is not null))
                _events = await Task.Run(() => texts
                    .SelectMany((t, i) => t is null ? Enumerable.Empty<AgendaEvent>()
                        : Agenda.Parse(t, from, to).Select(e => e with { Color = Agenda.ColorOf(i, urls.Count) }))
                    .OrderBy(e => e.Start).ToList());
            Status = FetchStatus(urls.Count, failed, stale);
            if (failed < urls.Count) _fetchedAt = DateTime.Now;
            _urlsAt = string.Join("\n", urls);
        }
        finally { _fetching = false; }
        Publish();
        Plan();
    }

    // Junta a busca nova com a última boa de cada link (e atualiza o cache). Links tirados de Ajustes saem do cache.
    public static string?[] WithLastGood(IReadOnlyList<string> urls, IReadOnlyList<string?> fresh, Dictionary<string, string> lastGood)
    {
        foreach (var gone in lastGood.Keys.Except(urls).ToList()) lastGood.Remove(gone);
        var result = new string?[urls.Count];
        for (int i = 0; i < urls.Count; i++)
        {
            if (fresh[i] is { } t) lastGood[urls[i]] = t;
            result[i] = fresh[i] ?? lastGood.GetValueOrDefault(urls[i]);
        }
        return result;
    }

    // failed = links sem resposta agora; stale = desses, quantos ainda mostram a leitura anterior.
    public static string? FetchStatus(int total, int failed, int stale) => failed switch
    {
        0 => null,
        _ when stale == failed => failed == total ? "sem conexão · mostrando a última leitura" : $"{failed} agenda(s) sem resposta · última leitura",
        _ when failed == total => "agenda indisponível",
        _ => $"{failed} agenda(s) sem resposta",
    };

    private void Publish()
    {
        var now = DateTime.Now;
        bool today = Day == now.Date;
        var all = Merge(Agenda.OfDay(_events, Day, now, int.MaxValue), Tasks?.Invoke(Day));
        Today.Clear();
        foreach (var e in all.Take(MaxShown)) Today.Add(e);
        More = all.Count > MaxShown ? $"+{all.Count - MaxShown} mais" : null;
        Empty = Today.Count > 0 || _fetchedAt is null ? null : today ? "Nada mais hoje" : "Nada neste dia";
        Heading = today ? "Agenda" : $"Agenda · {HojeViewModel.DayLabel(Day)} {Day.Day}";
        var from = WeekStart(now.Date);
        Days = Agenda.Days(_events, from, from.AddDays(7));
        foreach (var d in Enumerable.Range(0, 7).Select(i => from.AddDays(i)).Where(d => Tasks?.Invoke(d).Any() == true)) Days.Add(d);
        Changed?.Invoke();
    }

    public static DateTime WeekStart(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    private void Plan()
    {
        UpdateCountdown();
        _remind.Stop();
        if (Agenda.NextReminder(_events, _alerted, DateTime.Now, Before) is not { } next) return;
        var wait = next.At - DateTime.Now;
        _remind.Interval = wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1);
        _remind.Start();
    }

    // Timer só perto de evento: até a contagem começar, um disparo único; contando, a cada 15 s.
    private void UpdateCountdown()
    {
        var now = DateTime.Now;
        _countdown.Stop();
        CountdownEvent = _settings.CalendarAlertEnabled ? Agenda.Countdown(_events, now, Window, Grace) : null;
        ActivityText = CountdownEvent is { } e ? Agenda.CountdownText(e, now) : null;
        if (ActivityText is not null) _countdown.Interval = TimeSpan.FromSeconds(15);
        else if (Agenda.CountdownStart(_events, now, Window) is { } at) _countdown.Interval = at > now ? at - now : TimeSpan.FromSeconds(1);
        else return;
        _countdown.Start();
    }

    private void Fire()
    {
        var now = DateTime.Now;
        if (Agenda.NextReminder(_events, _alerted, now, Before) is { } next && next.At <= now.AddSeconds(1))
        {
            _alerted.Add(next.Event.Key);
            if (_settings.CalendarAlertEnabled) Reminder?.Invoke(next.Event);
        }
        Plan();
    }
}
