using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Serilog;

namespace Orbit.Services;

// Evento já no horário local. JoinUrl = link da reunião (Teams/Meet/Zoom) achado no local, URL ou descrição.
public sealed record AgendaEvent(string Title, DateTime Start, DateTime End, bool AllDay, string? JoinUrl)
{
    public bool IsNow { get; init; }
    // Tarefa da aba Hoje com horário, misturada na agenda do dia (só a hora; Late = venceu e não foi feita).
    public bool IsTask { get; init; }
    public bool Late { get; init; }
    // Cor da agenda de origem; null com uma agenda só (bolinha seria ruído).
    public string? Color { get; init; }
    public string When => IsTask ? $"{Start:HH:mm}" : AllDay ? "Dia todo" : IsNow ? $"agora–{End:HH:mm}" : $"{Start:HH:mm}–{End:HH:mm}";
    public bool HasJoin => JoinUrl is not null;
    public string Key => $"{Title}|{Start:o}";
}

// Agenda por link iCal (Google: "endereço secreto"; Outlook/Teams: "publicar calendário"). Recorrência e
// fusos (IANA do Google, nomes do Windows do Outlook) ficam com o Ical.Net.
public static class Agenda
{
    private static readonly Regex Join = new(
        @"https://(?:[\w-]+\.)?(?:teams\.microsoft\.com/l/meetup-join|teams\.live\.com/meet|meet\.google\.com|zoom\.us/j)/[^\s""'<>\\]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // webcal:// vira https://; o resto que não é http(s) é recusado (link colado errado).
    public static string? NormalizeUrl(string raw)
    {
        var url = raw.Trim();
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? url : null;
    }

    public static string? JoinLink(params string?[] texts) =>
        texts.Select(t => t is null ? null : Join.Match(t)).FirstOrDefault(m => m is { Success: true })?.Value;

    // Puro: ocorrências que começam em [from, to) (horário local). .ics inválido = lista vazia.
    public static List<AgendaEvent> Parse(string ics, DateTime from, DateTime to)
    {
        try
        {
            var cal = Calendar.Load(ics);
            if (cal is null) return new();
            var toUtc = to.ToUniversalTime();
            return cal.GetOccurrences<CalendarEvent>(new CalDateTime(from.ToUniversalTime()))
                .TakeWhile(o => o.Period.StartTime.AsUtc < toUtc) // ocorrências vêm em ordem; RRULE sem fim é infinita
                .Select(o =>
                {
                    var e = (CalendarEvent)o.Source;
                    var start = o.Period.StartTime;
                    bool allDay = !start.HasTime;
                    // Dia todo é data "flutuante": não converte fuso, senão 11/11 vira 10/11 21:00.
                    var s = allDay ? start.Value.Date : start.AsUtc.ToLocalTime();
                    var end = o.Period.EffectiveEndTime is { } en ? (allDay ? en.Value.Date : en.AsUtc.ToLocalTime()) : s;
                    return new AgendaEvent(string.IsNullOrWhiteSpace(e.Summary) ? "(sem título)" : e.Summary.Trim(), s, end, allDay,
                        JoinLink(e.Location, e.Url?.ToString(), e.Description));
                })
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Agenda: .ics ilegível");
            return new();
        }
    }

    // Próximo aviso: o evento com hora que começa antes, ainda não avisado; o aviso sai `before` antes do início
    // (ou já, se o Orbit abriu em cima da hora). null = nada pela frente.
    public static (AgendaEvent Event, DateTime At)? NextReminder(IEnumerable<AgendaEvent> events, ISet<string> alerted, DateTime now, TimeSpan before)
    {
        var next = events.Where(e => !e.AllDay && e.Start > now && !alerted.Contains(e.Key)).MinBy(e => e.Start);
        if (next is null) return null;
        var at = next.Start - before;
        return (next, at < now ? now : at);
    }

    private static readonly string[] Palette = { "#0A84FF", "#30D158", "#FF9F0A", "#BF5AF2", "#FF375F", "#64D2FF" };
    public static string? ColorOf(int source, int sources) => sources > 1 ? Palette[source % Palette.Length] : null;

    // Evento da pílula: começa dentro de `window` ou começou há menos de `grace` (dá tempo de entrar atrasado).
    // Um que ainda vai começar passa na frente do que já está rolando.
    public static AgendaEvent? Countdown(IEnumerable<AgendaEvent> events, DateTime now, TimeSpan window, TimeSpan grace) =>
        events.Where(e => !e.AllDay && e.Start - window <= now && now < e.Start + grace)
            .OrderBy(e => e.Start <= now).ThenBy(e => e.Start).FirstOrDefault();

    // Reunião acontecendo agora (entra `early` antes: costuma-se entrar um pouco antes). Com sobreposição, a que
    // começou por último (a anterior provavelmente acabou atrasada). Dia todo nunca é reunião.
    public static AgendaEvent? Ongoing(IEnumerable<AgendaEvent> events, DateTime now, TimeSpan early) =>
        events.Where(e => !e.AllDay && !e.IsTask && e.Start - early <= now && now < e.End).MaxBy(e => e.Start);

    // "Daily · 9 min" / "Daily · agora"; com link, avisa que o clique entra.
    public static string CountdownText(AgendaEvent e, DateTime now)
    {
        int min = (int)Math.Ceiling((e.Start - now).TotalMinutes);
        var title = e.Title.Length > 28 ? e.Title[..27] + "…" : e.Title;
        return $"{title} · {(min > 0 ? $"{min} min" : "agora")}{(e.HasJoin ? " — clique pra entrar" : "")}";
    }

    // Quando a contagem do próximo evento começa (pra ligar o timer só aí); null = nada pela frente.
    public static DateTime? CountdownStart(IEnumerable<AgendaEvent> events, DateTime now, TimeSpan window) =>
        events.Where(e => !e.AllDay && e.Start > now).MinBy(e => e.Start) is { } e ? e.Start - window : null;

    // Dia que o evento ocupa (dia todo de vários dias conta em cada um).
    public static bool Covers(AgendaEvent e, DateTime day) =>
        e.Start.Date == day.Date || (e.AllDay && e.Start.Date <= day.Date && day.Date < e.End.Date);

    // Lista da aba Hoje para `day`: hoje tira o que já acabou e marca o que está rolando; outro dia mostra tudo.
    public static List<AgendaEvent> OfDay(IEnumerable<AgendaEvent> events, DateTime day, DateTime now, int max) =>
        events.Where(e => Covers(e, day) && (day.Date != now.Date || e.AllDay || e.End > now))
            .OrderBy(e => e.Start).Take(max)
            .Select(e => !e.AllDay && e.Start <= now && now < e.End ? e with { IsNow = true } : e)
            .ToList();

    // Dias com algo marcado (pontinho na semana).
    public static HashSet<DateTime> Days(IEnumerable<AgendaEvent> events, DateTime from, DateTime to)
    {
        var days = new HashSet<DateTime>();
        foreach (var e in events)
            for (var d = e.Start.Date; d < to && (d == e.Start.Date || Covers(e, d)); d = d.AddDays(1))
                if (d >= from) days.Add(d);
        return days;
    }
}
