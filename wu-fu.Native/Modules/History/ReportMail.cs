using System.Net.Mail;
using System.Text;

namespace WuFu.Native;

internal sealed class ReportMail
{
    internal string Server { get; private set; } = "";
    internal int Port { get; private set; } = 587;
    internal bool StartTls { get; private set; } = true;
    internal string Credential { get; private set; } = "";
    internal string From { get; private set; } = "";
    internal string To { get; private set; } = "";
    internal bool Html { get; private set; } = true;

    internal void Set(string key, string value)
    {
        if (value.Any(char.IsControl)) throw new ArgumentException("Control characters are not allowed in mail settings.");
        switch (key)
        {
            case "smtp_server":
                if (value != "" && Uri.CheckHostName(value) == UriHostNameType.Unknown)
                    throw new ArgumentException("Enter an SMTP host name or IP without a port.");
                Server = value;
                break;
            case "smtp_port":
                if (!int.TryParse(value, out int port) || port is < 1 or > 65535)
                    throw new ArgumentException("SMTP port must be 1..65535.");
                Port = port;
                break;
            case "smtp_tls":
                StartTls = value.ToLowerInvariant() switch { "yes" => true, "no" => false,
                    _ => throw new ArgumentException("smtp_tls must be yes or no.") };
                break;
            case "smtp_credential":
                if (value != "" && !Options.IsCredential(value)) throw new ArgumentException("Invalid SMTP credential reference.");
                Credential = value;
                break;
            case "smtp_from":
                if (value != "") ValidateAddress(value);
                From = value;
                break;
            case "smtp_to":
                if (value != "") foreach (var address in Addresses(value)) ValidateAddress(address);
                To = value;
                break;
            case "smtp_format":
                Html = value.ToLowerInvariant() switch { "html" => true, "text" => false,
                    _ => throw new ArgumentException("smtp_format must be html or text.") };
                break;
            default: throw new ArgumentException("Unknown SMTP setting. Use smtp_credential for a vault reference.");
        }
    }

    private static string[] Addresses(string list) => list.Split([',', ';'], StringSplitOptions.TrimEntries);
    private static void ValidateAddress(string value)
    {
        if (!MailAddress.TryCreate(value, out var address) || address.Address != value)
            throw new ArgumentException("Use plain email addresses, separated by commas for recipients.");
    }

    internal void Validate()
    {
        if (Server == "" || From == "" || To == "")
            throw new InvalidOperationException("Set SMTP server, sender and recipients in F9 > Options > Email settings.");
        if (!StartTls && Credential != "")
            throw new InvalidOperationException("SMTP credentials require STARTTLS. Enable SMTP TLS in F9 > Options > Email settings.");
    }

    internal MailMessage Compose(RunReport run, bool html)
    {
        Validate();
        var message = new MailMessage
        {
            From = new MailAddress(From),
            Subject = $"WU-FU {run.Started:yyyy-MM-dd} | {run.Operation} | {run.Summary}",
            BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8,
            Body = html ? ReportText.Html(run) : ReportText.Plain(run),
            IsBodyHtml = html
        };
        foreach (var address in Addresses(To)) message.To.Add(new MailAddress(address));
        return message;
    }

    internal async Task Send(RunReport report, bool html, CancellationToken ct)
    {
        using var message = Compose(report, html);
        using var client = new SmtpClient(Server, Port) { EnableSsl = StartTls, UseDefaultCredentials = false };
        if (Credential != "") client.Credentials = WindowsCredential.ReadSmtp(Credential);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try { await client.SendMailAsync(message, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("SMTP timed out. Check delivery before retrying."); }
    }
}
