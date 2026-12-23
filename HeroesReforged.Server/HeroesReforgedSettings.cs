namespace HeroesReforged.Server;

internal sealed record HeroesReforgedSettings
{
    public int MaxHeroes { get; init; } = 7;
    public bool ReloadMapOnSwitch { get; init; }
}
