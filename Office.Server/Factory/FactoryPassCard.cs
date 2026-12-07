using System.Text;

namespace Office.Server.Factory;

/// <summary>Pass card code as the SKUD reader sees it: six upper-case hex digits.</summary>
public static class FactoryPassCard
{
    // keys of the Russian layout that sit where A-F are
    private static readonly Dictionary<char, char> RussianLayout = new()
    {
        ['Ф'] = 'A', ['И'] = 'B', ['С'] = 'C', ['В'] = 'D', ['У'] = 'E', ['А'] = 'F',
    };

    /// <summary>
    /// Upper-cases, maps Russian-layout letters, drops everything but hex,
    /// and keeps the last six of the reader's eight digits. Empty becomes null.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (value == null) return null;

        var hex = new StringBuilder();
        foreach (var raw in value.ToUpperInvariant())
        {
            var c = RussianLayout.GetValueOrDefault(raw, raw);
            if (c is >= '0' and <= '9' or >= 'A' and <= 'F') hex.Append(c);
        }

        if (hex.Length == 8) hex.Remove(0, 2);
        return hex.Length == 0 ? null : hex.ToString();
    }
}
