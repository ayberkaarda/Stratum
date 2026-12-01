namespace Stratum.Studio.ViewModels.Inspection;

internal abstract record SstTarget
{
    internal sealed record Live(ulong FileNumber) : SstTarget;
    internal sealed record Path(string FilePath) : SstTarget;
}
internal abstract record LogTarget
{
    internal sealed record Live(ulong? WalNumber) : LogTarget;
    internal sealed record Path(string FilePath) : LogTarget;
}
