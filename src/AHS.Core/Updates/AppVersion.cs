using System.Text.RegularExpressions;

namespace HSAssist.Core.Updates;

/// <summary>
/// A version as the release tags carry it (<c>v0.1.0-alpha.3</c>), ordered as semantic versions are: numbers as
/// numbers (alpha.10 is after alpha.9), a pre-release before its release, and <c>+commit</c> ignored.
/// </summary>
public sealed partial class AppVersion : IComparable<AppVersion>
{
    private readonly int[] _numbers;
    private readonly string[] _pre;

    private AppVersion(int[] numbers, string[] pre) { _numbers = numbers; _pre = pre; }

    [GeneratedRegex(@"^[vV]?(\d{1,6})\.(\d{1,6})\.(\d{1,6})(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex Form();

    public bool IsPreRelease => _pre.Length > 0;

    public static AppVersion? TryParse(string? text)
    {
        var m = Form().Match(text?.Trim() ?? "");
        if (!m.Success) return null;
        return new([int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)],
            m.Groups[4].Success ? m.Groups[4].Value.Split('.') : []);
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null) return 1;
        for (int i = 0; i < 3; i++)
            if (_numbers[i] != other._numbers[i]) return _numbers[i].CompareTo(other._numbers[i]);
        if (_pre.Length == 0 || other._pre.Length == 0) return other._pre.Length.CompareTo(_pre.Length);     // the release is after its pre-releases
        for (int i = 0; i < Math.Min(_pre.Length, other._pre.Length); i++)
        {
            bool a = int.TryParse(_pre[i], out int x), b = int.TryParse(other._pre[i], out int y);
            int order = a && b ? x.CompareTo(y) : a != b ? (a ? -1 : 1) : string.CompareOrdinal(_pre[i], other._pre[i]);
            if (order != 0) return order;
        }
        return _pre.Length.CompareTo(other._pre.Length);
    }

    public override string ToString() => string.Join('.', _numbers) + (_pre.Length > 0 ? "-" + string.Join('.', _pre) : "");
}
