namespace HSAssist.Core.Updates;

/// <summary>
/// The public keys whose signature an update needs: one of them is enough, so a spare key can be kept elsewhere. While there is none,
/// updates are checked by the size and SHA-256 that GitHub lists. "installer\sign.ps1 new-key" adds a line. The private keys are never in here.
/// </summary>
public static class UpdateKeys
{
    public static readonly IReadOnlyList<string> Accepted =
    [
    ];
}
