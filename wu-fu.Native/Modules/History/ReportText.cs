using System.Net;
using System.Text;

namespace WuFu.Native;

internal static class ReportText
{
    internal static string Stamp(DateTimeOffset? t) => t?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "—";
    private static string Duration(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    internal static string Downtime(IEnumerable<HostReport> hosts)
    {
        int restarts = hosts.Sum(h => h.Restarts);
        if (restarts == 0) return "00:00:00 (no restart)";
        int measured = hosts.Sum(h => h.Measured);
        if (measured == 0) return "Unknown";
        string time = Duration(TimeSpan.FromTicks(hosts.Sum(h => h.Observed.Ticks)));
        return measured == restarts ? time : $"{time} + unknown ({measured}/{restarts} measured)";
    }

    private static string Package(ReportPackage p) =>
        $"{(p.Outcome == "Selected" ? "Unconfirmed" : p.Outcome)}  {p.Kb}  {p.Title}  [{p.Id.Id:D} rev {p.Id.Revision}]";
    private static IEnumerable<string> Packages(HostReport h) =>
        h.Packages.Count == 0 ? ["No packages recorded"] : h.Packages.Select(Package);
    private static string Scope(RunReport run) => $"{run.Hosts.Count} {(run.Hosts.Count == 1 ? "host" : "hosts")}";
    private const string Note = "Downtime sums observed RDA outages during restarts. Unmeasured time is unknown.";
    private static string Version(HostReport h) => $"{h.Before} → {h.After ?? "unknown"}";
    internal static IEnumerable<string> Lines(RunReport run)
    {
        yield return $"WU-FU   {run.Operation}   {run.Summary}";
        yield return $"Started  {Stamp(run.Started)}";
        yield return $"Ended    {Stamp(run.Ended)}";
        yield return $"Scope    {Scope(run)}   |   Total downtime   {Downtime(run.Hosts)}";
        yield return Note;
        yield return $"Run ID   {run.Id:D}";
        foreach (var h in run.Hosts)
        {
            yield return "";
            yield return $"{h.Name}   |   {h.Outcome}";
            yield return $"  Windows   {Version(h)}";
            yield return $"  Started   {Stamp(h.Started)}   Ended   {Stamp(h.Ended)}";
            yield return $"  Downtime  {Downtime([h])}";
            if (h.RestorePoint != null) yield return "  Restore point  " + h.RestorePoint.Detail;
            if (h.Detail.Length != 0) yield return "  " + h.Detail;
            foreach (var line in Packages(h)) yield return "    " + line;
        }
    }

    internal static string Plain(RunReport run) => string.Join(Environment.NewLine, Lines(run));

    internal static string Html(RunReport run)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var html = new StringBuilder("<!doctype html><html><head><meta charset=\"utf-8\"></head>" +
            "<body style=\"font:14px Segoe UI,Arial,sans-serif;color:#16344b\">" +
            $"<h2>WU-FU &nbsp; {E(run.Operation)}</h2><h3>{E(run.Summary)}</h3>" +
            $"<p>Started &nbsp; {Stamp(run.Started)}<br>Ended &nbsp; {Stamp(run.Ended)}<br>" +
            $"Scope &nbsp; {Scope(run)}<br><b>Total downtime &nbsp; {E(Downtime(run.Hosts))}</b></p>" +
            $"<p>{Note}</p><table role=\"presentation\" width=\"100%\" cellpadding=\"9\" cellspacing=\"0\">");
        foreach (var h in run.Hosts)
        {
            string color = h.Outcome switch { "Success" => "#116252", "Failed" => "#942323", _ => "#794909" };
            html.Append($"<tr><td style=\"background:{color};color:white\"><b>{E(h.Name)} &nbsp; {E(h.Outcome)}</b></td></tr>" +
                $"<tr><td>Windows &nbsp; {E(Version(h))}<br>Started &nbsp; {Stamp(h.Started)} &nbsp; Ended &nbsp; {Stamp(h.Ended)}" +
                $"<br>Downtime &nbsp; {E(Downtime([h]))}" +
                (h.RestorePoint == null ? "" : $"<br>Restore point &nbsp; {E(h.RestorePoint.Detail)}") +
                $"<p>{E(h.Detail)}</p><ul>");
            foreach (var line in Packages(h)) html.Append($"<li>{E(line)}</li>");
            html.Append("</ul></td></tr>");
        }
        return html.Append($"</table><p>Run ID &nbsp; {run.Id:D}</p></body></html>").ToString();
    }
}
