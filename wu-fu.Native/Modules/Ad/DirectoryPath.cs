using System.Text;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal static class DirectoryPath
{
    // SearchResultEntry supplies the full DN even for a subtree search. Keep the
    // ancestry above the search base so identically named OUs stay distinct.
    public static string[] ForComputer(string domain, string? dn)
    {
        var path = new List<string> { $"Domain {domain}" };
        if (string.IsNullOrEmpty(dn)) return path.ToArray();
        var components = new List<string>();
        int start = 0;
        for (int i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\') { i++; continue; }
            if (dn[i] != ',') continue;
            components.Add(dn[start..i]);
            start = i + 1;
        }
        components.Add(dn[start..]);
        // Skip the computer's own RDN and the domain components.
        for (int i = components.Count - 1; i > 0; i--)
        {
            string part = components[i].TrimStart();
            int eq = part.IndexOf('=');
            if (eq <= 0) throw new InvalidDataException("Invalid computer distinguished name.");
            string kind = part[..eq].Trim().ToUpperInvariant();
            if (kind == "DC") continue;
            string name = Regex.Replace(part[(eq + 1)..], @"(?:\\[0-9A-Fa-f]{2})+|\\.", m =>
                m.Length == 2 ? m.Value[1..] :
                Encoding.UTF8.GetString(Convert.FromHexString(m.Value.Replace("\\", ""))));
            // Computers is normally a CN container. Keep it separate from an OU of the same name.
            path.Add(kind == "OU" ? $"OU {name}" : $"{kind} {name}");
        }
        return path.ToArray();
    }
}
