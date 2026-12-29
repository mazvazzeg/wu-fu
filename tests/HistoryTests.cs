using System.Net;
using System.Net.Sockets;
using System.Text;
using WuFu;
using WuFu.Native;

internal static class HistoryTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("wu-fu-history-");
        try
        {
            var archive = new RunArchive(folder.FullName);
            var config = Path.Combine(folder.FullName, "wu-fu.conf");
            File.WriteAllText(config, "[global]\nsmtp_server=\nsmtp_from=\nsmtp_to=\n");
            var options = await Options.LoadAsync(["--config", config], default);
            var menu = new CommanderMenu(options, MenuView.Tree);
            for (int i = 0; i < 3; i++) menu.Input(new('\0', ConsoleKey.RightArrow, false, false, false));
            menu.Input(new('\r', ConsoleKey.Enter, false, false, false));
            check(menu.OpenHistory && menu.Closed, "F9 History opens reports from the tree");
            var web = new Target("web.invalid", "web.invalid", false, [])
                { ReportedWindows = new(new(10, 0, 17763, 1), "2019") };
            var app = new Target("app.invalid", "app.invalid", false, []);
            var skip = new Target("skip.invalid", "skip.invalid", false, []);
            var review = new ReviewSelection([web, app, skip]);
            var patch = new Patch("Test <img> & CU", "KB401", "-", false, new(Guid.NewGuid(), 3));
            var other = patch with { Kb = "KB402", Identity = new(Guid.NewGuid(), 1) };
            var scan = new ScanResult([patch, other], false, Info: new(new(), "WU", "-", "-", "-", false));
            review.Update(new(web, Result: scan, Done: true));
            review.Update(new(app, Result: scan, Done: true));
            for (int i = 0; i < 3; i++) review.Toggle(i);
            var plan = InstallPlan.MarkedHosts(review, true);
            var recorder = archive.Begin(plan);
            var initial = archive.Read(plan.RunId);
            check(initial.Hosts.Count == 3 && initial.Find(skip).Outcome == "Skipped" && initial.Ended == null,
                "report checkpoints full scope before work, including exclusions");
            recorder.Start(web);
            PatchId[] ids = [patch.Identity!, other.Identity!];
            recorder.Pass(web, ids, scan with { Installed = true });
            recorder.Change(web, h =>
            {
                h.BeginRestart();
                h.Probe(false, initial.Started);
                h.Probe(false, initial.Started.AddSeconds(5));
                h.Probe(true, initial.Started.AddSeconds(32));
                h.Probe(true, initial.Started.AddMinutes(6));
            });
            web.ReportedWindows = new(new(10, 0, 17763, 2), "2019");
            recorder.Finish(new(web, "Done", Result: scan with { Updates = [] }, Done: true));
            var saved = SavedPlan.Capture(plan, options.Port);
            var resume = InstallPlan.Resume(saved, [plan.Choices.Single(c => c.Row.Host == app)]);
            recorder = archive.Begin(resume);
            recorder.Start(app);
            var failed = scan with { Error = "Failed <unsafe>", Packages =
                [new(ids[0], true), new(ids[1], false, "Install failed 0x80000001")] };
            recorder.Pass(app, ids, failed);
            recorder.Finish(new(app, failed.Error!, Result: failed, Done: true, Failed: true));
            recorder.End();
            var report = archive.Read(archive.List().Single());
            string plain = ReportText.Plain(report);
            string html = ReportText.Html(report);
            check(recorder.Error == null && report.Started == initial.Started && report.Ended >= report.Started &&
                report.Outcome == "Warning" && report.Success == 1 && report.Find(web).Started <= report.Find(web).Ended &&
                plain.Contains("17763.1") && plain.Contains("17763.2") && plain.Contains("00:00:32") &&
                report.Find(app).Packages[0].Outcome == "Installed" && plain.Contains("0x80000001"),
                "resume joins host timings, builds, measured downtime, partial package failures and success count");
            check(!html.Contains("<img>") && html.Contains("&lt;img&gt;") && html.Contains("&lt;unsafe&gt;") &&
                plain.Contains("Test <img> & CU"), "HTML report encodes host-supplied values");
            check(!Encoding.UTF8.GetString(File.ReadAllBytes(Directory.GetFiles(folder.FullName, "*.run").Single())).Contains("KB401"),
                "run history protected on disk");
            var manualArchive = new RunArchive(Path.Combine(folder.FullName, "manual"));
            var manualRecorder = manualArchive.Begin(plan);
            foreach (var target in new[] { web, app })
            {
                manualRecorder.Start(target);
                var result = scan with { Installed = target == web, Packages = [
                    new(ids[0], target == web, Skipped: target != web),
                    new(ids[1], false, "Installer may prompt", Skipped: true)] };
                manualRecorder.Pass(target, ids, result);
                manualRecorder.Finish(new(target, Result: result, Done: true));
            }
            manualRecorder.End();
            var manualRun = manualArchive.Read(manualArchive.List().Single());
            check(manualRun.Find(web).Outcome == "Warning" && manualRun.Find(app).Outcome == "Skipped" &&
                ReportText.Plain(manualRun).Contains("Skipped (MANUAL) Installer may prompt  KB402") &&
                ReportText.Html(manualRun).Contains("Skipped (MANUAL) Installer may prompt  KB402"),
                "manual receipts report skipped packages and distinguish mixed from skipped-only hosts");
            report.Find(app).BeginRestart();
            check(ReportText.Downtime(report.Hosts).Contains("unknown") &&
                ReportText.Downtime([report.Find(app)]) == "Unknown", "unobserved reboot duration stays unknown");
            var email = new CommanderMenu(options, MenuView.Tree);
            void Key(ConsoleKey key) => email.Input(new('\0', key, false, false, false));
            void Field(string text, bool cancel = false)
            {
                Key(ConsoleKey.Enter);
                foreach (char c in text) email.Input(new(c, ConsoleKey.A, false, false, false));
                Key(cancel ? ConsoleKey.Escape : ConsoleKey.Enter);
            }
            Key(ConsoleKey.LeftArrow);
            Key(ConsoleKey.End);
            Key(ConsoleKey.UpArrow);
            Key(ConsoleKey.UpArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.DownArrow);
            Field("ignore.invalid", cancel: true);
            check(options.AutoReport && options.Mail.Server == "" && !email.Closed,
                "Email settings toggles reporting and Esc cancels only the field");
            Field("127.0.0.1");
            Key(ConsoleKey.DownArrow);
            Field("2525");
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            check(!options.Mail.StartTls, "Email settings toggles STARTTLS");
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            check(email.PickingSmtp && !email.Closed, "SMTP credential opens picker inside Email settings");
            email.FinishSmtp("mailtest");
            Key(ConsoleKey.RightArrow);
            check(email.PickingSmtp, "right arrow reopens the SMTP picker on the same row");
            email.FinishSmtp(null);
            check(!email.PickingSmtp && options.Mail.Credential == "mailtest", "cancelling picker preserves SMTP reference");
            Key(ConsoleKey.DownArrow);
            Field("source@example.invalid");
            Key(ConsoleKey.DownArrow);
            Field("one@example.invalid,two@example.invalid");
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.Escape);
            Key(ConsoleKey.RightArrow);
            Key(ConsoleKey.LeftArrow);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            check(email.Closed && email.Save, "Esc and Left return to the Email settings row with Save two rows below");
            options.SaveSettings();
            var savedOptions = await Options.LoadAsync(["--config", config], default);
            var mail = savedOptions.Mail;
            check(savedOptions.AutoReport && !mail.Html && mail.Credential == "mailtest" && mail.StartTls &&
                mail.Port == 2525 && mail.Server == "127.0.0.1" && mail.From == "source@example.invalid",
                "SMTP settings survive saving and reloading");
            using (var message = mail.Compose(report, false))
                check(message.To.Count == 2 && !message.IsBodyHtml && message.Body.Contains("KB402"),
                    "plain report, two recipients");
            mail.Set("smtp_tls", "no");
            try { mail.Validate(); throw new Exception("insecure SMTP accepted"); }
            catch (InvalidOperationException) { check(true, "SMTP authentication blocked without STARTTLS"); }
            foreach (var (key, value) in new[] { ("smtp_to", "a@invalid\r\nBcc: other@invalid"),
                ("smtp_password", "bad"), ("smtp_format", "xml"), ("smtp_port", "65536") })
            {
                try { mail.Set(key, value); throw new Exception("invalid setting accepted"); }
                catch (ArgumentException) { check(true, "reject invalid " + key); }
            }
            mail.Set("smtp_credential", "");
            foreach (bool asHtml in new[] { false, true })
            {
                string content = await Loopback(mail, report, asHtml);
                check(content.Contains(asHtml ? "text/html" : "text/plain", StringComparison.OrdinalIgnoreCase) &&
                    content.Contains("WU-FU") && !content.Contains("mailtest"), "SMTP loopback report " + (asHtml ? "html" : "text"));
            }
            await Scheduled(folder.FullName, config, check);
        }
        finally { folder.Delete(true); }
    }

    private static async Task Scheduled(string directory, string config, Action<bool, string> check)
    {
        var path = Path.Combine(directory, "plans.dat");
        var archive = new RunArchive(Path.Combine(directory, "scheduled"));
        var holds = new HoldStore(Path.Combine(directory, "holds.dat"));
        var fake = new TreeTests.PreviewModule();
        File.WriteAllText(config, "[global]\nsmtp_server=127.0.0.1\nsmtp_tls=no\nsmtp_from=sender@example.invalid\n" +
            "smtp_to=two@example.invalid\n[group:Test]\nhosts=app.invalid,default01.invalid\n");
        var options = await Options.LoadAsync(["--config", config, "--run-plan", "Tuesday", "--no-state"], default, _ => fake);
        check(options.Plain && !options.PlanRestart && !options.AutoReport && options.Restore == RestorePolicy.Off,
            "scheduled mode defaults to install only, no email or restore");
        options.Edit("auto_email_report", "");
        check(!options.Route.AcceptEula && options.Route.InteractiveAction == "skip", "license and interaction policy defaults");
        options.Edit("accept_eula", "");
        options.Edit("interactive_updates", "");
        options.Edit("restore_point", "");
        options.Edit("restore_point", "");
        options.SaveSettings();
        options = await Options.LoadAsync(["--config", config, "--run-plan", "Tuesday", "--no-state", "--restart"],
            default, _ => fake);
        check(options.AutoReport && options.PlanRestart && options.Restore == RestorePolicy.Required,
            "automatic mail and restore policy round trip, explicit restart");
        check(options.Route.AcceptEula && options.Route.AbortInteractive, "license and interaction Options round trip through config");
        options.Edit("interactive_updates", "");
        options.SaveSettings();
        var forced = await Options.LoadAsync(["--config", config, "--no-state"], default, _ => fake);
        check(forced.Route is { ForceInteractive: true, AbortInteractive: false, AcceptEula: true } &&
            forced.Route.InteractiveAction == "force", "force round trips through menu and saved config");
        forced.Edit("interactive_updates", "");
        check(forced.Route.InteractiveAction == "skip" && forced.Route.AcceptEula, "menu cycles force back to skip independently of consent");
        options.Edit("interactive_updates", "");
        options.Edit("interactive_updates", "");
        options.SaveSettings();
        var named = NamedPlan.Create("Tuesday", options.Targets.Where(t => t.Name == "app.invalid"));
        PlanLibrary.Read(path).Change(path, named);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        async Task<int> Run() => await Dashboard.Run(options, stop, (_, _) => true, holds: holds, archive: archive, libraryPath: path);
        int exitCode = -1;
        var email = await Loopback(options.Mail, async () => { exitCode = await Run(); });
        var run = archive.Read(archive.List().Single());
        check(exitCode == 0 && run.Hosts.Single().Name == "app.invalid" && email.Contains("Tuesday") &&
            ReportText.Html(run).Contains("Created #7") && ReportText.Plain(run).Contains("Created #7") &&
            fake.RestoreRequests.SequenceEqual([RestorePolicy.Required, RestorePolicy.Off]),
            "unattended saved scope, one restore request across intermediate reboot, one automatic report");
        PlanLibrary.Read(path).Change(path, NamedPlan.Create("Tuesday", options.Targets.Where(t => t.Name == "default01.invalid")));
        options = await Options.LoadAsync(["--config", config, "--run-plan", "Tuesday", "--no-state"], default, _ => fake);
        email = await Loopback(options.Mail, async () => { exitCode = await Run(); });
        check(exitCode == 1 && email.Contains("Warning") && archive.List().Count() == 2,
            "scheduled warnings still send a report and return nonzero");
        options.Mail.Set("smtp_server", "");
        PlanLibrary.Read(path).Change(path, named);
        check(await Run() == 3 && archive.List().Count() == 3,
            "scheduled SMTP errors return code 3 without losing the run report");
        var statePath = Path.Combine(directory, "unfinished.state");
        options.SetStateFile(statePath);
        using (new PlanStore(statePath, InstallPlan.Ordered(named.Name, named.Resolve(options.Targets), options.Route, false),
            options.Port)) { }
        try { await Run(); throw new Exception("Unattended plan bypassed unfinished state"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Unfinished plan"))
        { check(archive.List().Count() == 3, "unattended plan leaves unfinished recovery intact"); }
        foreach (var args in new[] { new[] { "--restart" }, ["--run-plan", "Tuesday", "--scan"],
            ["--run-plan", "Tuesday", "--review"], ["--run-plan", "Tuesday", "--host", "unlisted.invalid"] })
        {
            try { await Options.LoadAsync(args, default, _ => fake); throw new Exception("Invalid mode accepted"); }
            catch (ArgumentException) { check(true, "reject ambiguous scheduled command " + string.Join(" ", args)); }
        }
    }

    private static Task<string> Loopback(ReportMail mail, RunReport run, bool html) =>
        Loopback(mail, () => mail.Send(run, html, default));

    private static async Task<string> Loopback(ReportMail mail, Func<Task> action)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        mail.Set("smtp_port", ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
        var send = action();
        if (send.IsCompleted) await send;
        using var client = await listener.AcceptTcpClientAsync(limit.Token);
        using var reader = new StreamReader(client.GetStream());
        using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 localhost");
        var data = new StringBuilder();
        bool body = false;
        while (await reader.ReadLineAsync(limit.Token) is { } line)
        {
            if (body && line != ".") { data.AppendLine(line); continue; }
            if (line == "QUIT") { await writer.WriteLineAsync("221 Bye"); break; }
            body = line == "DATA";
            await writer.WriteLineAsync(body ? "354 Send" : "250 OK");
        }
        await send;
        return data.ToString();
    }
}
