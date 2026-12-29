sealed record DownloadRow(Game Game)
{
    public string Name => Game.name;
    public double progress => Game.progress;
    public bool Unknown => Game.total <= 0;
    public string Percent => Unknown ? "" : $"{progress:0.#}%";
    public string Description => $"{Name} · {Percent} · {Detail}";
    public string Detail => $"{Game.status}   ·   {Size}" + (Game.estimated ? "   ·   Estimated" : "");
    string Size => Game.total switch
    {
        <= 0 => "Size unknown",
        < 10000000 => $"{Game.downloaded:N0} of {Game.total:N0} bytes",
        < 1000000000 => $"{Game.downloaded / 1e6:0.00} of {Game.total / 1e6:0.00} MB",
        _ => $"{Game.downloaded / 1e9:0.00} of {Game.total / 1e9:0.00} GB"
    };
}
