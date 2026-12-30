using System.Globalization;
using System.Text.RegularExpressions;

namespace SqlDbTransfer.Core.Schema;

/// <summary>A declared column type split into its parts, e.g. <c>DECIMAL(10,2) UNSIGNED</c>.</summary>
public sealed partial record TypeSpec(string Name, int? Length = null, int? Scale = null, bool Unsigned = false)
{
    public static TypeSpec Parse(string? declared)
    {
        var text = (declared ?? "").Trim().ToUpperInvariant();
        int? length = null, scale = null;

        var args = Arguments().Match(text);
        if (args.Success)
        {
            length = ParseInt(args.Groups[1].Value);
            if (args.Groups[2].Success) scale = ParseInt(args.Groups[2].Value);
        }

        var paren = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        var words = (paren < 0 ? text : text[..paren] + " " + (close > paren ? text[(close + 1)..] : ""))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var name = string.Join(' ', words.Where(w => w is not ("UNSIGNED" or "SIGNED" or "ZEROFILL")));
        return new TypeSpec(name, length, scale, words.Contains("UNSIGNED"));
    }

    private static int? ParseInt(string s) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    [GeneratedRegex(@"\(\s*(\d+)\s*(?:,\s*(\d+)\s*)?\)")]
    private static partial Regex Arguments();
}
