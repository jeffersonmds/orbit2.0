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

// Autoatualização: aviso ao abrir e a troca de versão (Services/SelfUpdate).
public sealed partial class IslandViewModel
{
    // Autoatualização: a janela fecha o app (sem perguntar) quando o script de troca já foi disparado.
    public event Action? ExitForUpdate;
    private bool _updating;

    // Ao abrir: resultado da última troca (se foi agora) ou "tem versão nova no código".
    private async Task AnnounceUpdateAsync()
    {
        try
        {
            if (SelfUpdate.RecentOutcome(SelfUpdate.LastLogLine(), DateTime.Now) is { } r)
            {
                RaisePeek(r.Ok
                    ? new Peek("Orbit atualizado", SelfUpdate.Current.Commit is { } c ? $"Versão {c}" : null, "ajustes")
                    : new Peek("Atualização desfeita", r.Message, "ajustes"));
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(15)); // não disputa o começo com o resto
            var s = await SelfUpdate.CheckAsync();
            if (s.CanUpdate && s.Behind > 0)
                RaisePeek(new Peek("Atualização do Orbit disponível", SelfUpdate.Describe(s), "ajustes"));
        }
        catch (Exception ex) { Log.Warning(ex, "Autoatualização: falha ao verificar"); }
    }

    // Republica a partir do código e troca os arquivos (script com backup e volta atrás).
    public async Task UpdateNowAsync()
    {
        if (_updating) return;
        _updating = true; // antes do 1º await: bandeja e Ajustes ao mesmo tempo não publicam duas vezes
        try
        {
            var s = await SelfUpdate.CheckAsync();
            if (!s.CanUpdate) { RaisePeek(new Peek("Não dá pra atualizar", s.Reason, "ajustes")); return; }
            Collapse(); // a pílula mostra o progresso; a ilha aberta só atrapalharia
            SetActivity(ActivityKind.Atualizacao, s.DownloadUrl is null ? "Atualizando Orbit…" : "Baixando Orbit…");
            var staging = await Task.Run(() => SelfUpdate.PrepareAsync(s));
            SetActivity(ActivityKind.Atualizacao, "Reiniciando o Orbit…");
            SelfUpdate.LaunchSwap(staging);
            ExitForUpdate?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Autoatualização: falhou");
            RaisePeek(new Peek("Atualização falhou", ex.Message, "ajustes"));
        }
        finally
        {
            _updating = false;
            SetActivity(ActivityKind.Atualizacao, null);
        }
    }
}
