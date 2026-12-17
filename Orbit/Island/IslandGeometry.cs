using System;

namespace Orbit.Island;

public readonly record struct IslandSize(double Width, double Height);

// Tamanhos em DIPs. A janela é fixa; só a pílula anima até estes tamanhos.
public static class IslandGeometry
{
    public const double WindowWidth = 760;
    public const double WindowHeight = 400;

    // Tremida de 1 px não conta como o usuário mover o mouse até a pílula.
    public static bool CursorMoved(double dx, double dy) => dx * dx + dy * dy >= 4;

    public static IslandSize SizeFor(IslandMode mode) => mode switch
    {
        IslandMode.Atividade => new IslandSize(300, 24), // baixa: não cobre as abas do navegador
        IslandMode.Discreta => new IslandSize(130, 10),
        IslandMode.Alerta => new IslandSize(360, 56),
        IslandMode.Expandida => new IslandSize(720, 380),
        IslandMode.Jogo => new IslandSize(340, 22),
        _ => new IslandSize(110, 10), // Repouso e Oculta
    };

    // Alerta de uma linha (Peek.Compact): mesma altura da pílula de atividade.
    public static readonly IslandSize CompactPeek = new(280, 24);
    // Câmera/microfone em uso: só bolinha, ícones e tempo (quem está usando é óbvio pra quem está na reunião).
    public static readonly IslandSize CameraMicPill = new(124, 24);
    // Alerta com botões: os botões vão numa linha larga embaixo do texto.
    public static readonly IslandSize ActionPeek = new(360, 96);

    // Raio dos cantos de baixo (os de cima encostam na borda da tela).
    public static double RadiusFor(IslandMode mode) => mode switch
    {
        IslandMode.Expandida => 22,
        IslandMode.Alerta => 18,
        IslandMode.Atividade => 12,
        IslandMode.Discreta => 5,
        IslandMode.Jogo => 9,
        _ => 5,
    };

    // Índice do monitor da ilha: o salvo se estiver conectado, senão o principal.
    public static int PickScreen(string[] deviceNames, int primaryIndex, string? wanted)
    {
        int i = wanted is null ? -1 : Array.FindIndex(deviceNames, n => string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : Math.Max(primaryIndex, 0);
    }

    // Retângulo físico da janela, centralizada no topo do monitor (bounds em pixels físicos;
    // scale = DPI do monitor / 96).
    public static (int X, int Y, int W, int H) PlaceOn(int boundsX, int boundsY, int boundsWidth, double scale)
    {
        int w = (int)Math.Round(WindowWidth * scale), h = (int)Math.Round(WindowHeight * scale);
        return (boundsX + (boundsWidth - w) / 2, boundsY, w, h);
    }
}
