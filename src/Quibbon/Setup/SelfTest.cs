using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Alerts;
using Quibbon.Attacks;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Helper;
using Quibbon.Incidents;
using Quibbon.Llm;
using Quibbon.Metrics;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Telegram;
using Quibbon.Updates;
using Quibbon.Watches;

namespace Quibbon.Setup;

/// <summary><c>quibbon --test</c>: tries everything the settings name, with the rights of whoever runs it, and says what does not work.</summary>
public sealed class SelfTest(IServiceProvider services, Settings settings, TextWriter output)
{
    private int _failures;

    /// <returns>The number of things that do not work.</returns>
    public async Task<int> RunAsync(bool useHelper, CancellationToken cancellation)
    {
        Report(true, $"The settings are valid. Actions: {(settings.Harness.DryRun ? "dry run, nothing is changed" : "live")}.");
        await DashboardAsync(cancellation);

        if (useHelper)
        {
            var reached = await TryAsync("The helper answers and has the same settings", async () => await services.GetRequiredService<HelperClient>().SendAsync(new HelperRequest(HelperOperation.Blocks, ""), cancellation));
            if (!reached) return _failures;
        }

        var snapshot = await services.GetRequiredService<Collector>().CollectAsync(cancellation);
        foreach (var service in snapshot.Services) Report(service.State == ServiceState.Running, $"{Capital(ServiceNames.Describe(service.Name))}: {service.State.ToString().ToLowerInvariant()}");
        foreach (var site in snapshot.Websites) Report(site.Up, $"Website {site.Name}: {(site.Up ? string.Create(CultureInfo.InvariantCulture, $"status {site.StatusCode}, {site.LatencyMs} ms") : site.Error ?? $"status {site.StatusCode}")}");

        foreach (var disk in settings.Monitor.Disks)
            Report(snapshot.Machine.Disks.Any(d => disk.Is(d.Name)), snapshot.Machine.Disks.FirstOrDefault(d => disk.Is(d.Name)) is { } seen ? string.Create(CultureInfo.InvariantCulture, $"Disk {seen.Name}: {seen.UsedPercent:0.#}% used, {Text.Size(seen.FreeBytes)} free")
                : $"Disk {disk.Path} from monitor.disks is not among the disks that Quibbon sees: {string.Join(", ", snapshot.Machine.Disks.Select(d => d.Name))}");

        await WatchesAsync(cancellation);
        if (settings.Harness.AnyCommand.Enabled) Note($"The LLM may propose any command here (harness.anyCommand). A person has to approve each one{(settings.Harness.AnyCommand.AllowFromHub ? ", also on the hub" : " on this server, not on a hub")}.");
        if (settings.Terminal is { Enabled: true, AskPassword: false }) Note($"The terminal does not ask for the password of {settings.Terminal.Account} (terminal.askPassword). So whoever takes over the service of Quibbon has that account, and all rights if it may use sudo without a password.");
        var probes = services.GetRequiredService<ProbeCatalog>();
        foreach (var log in settings.Diagnostics.Logs) await ProbeAsync(probes, $"Log {log.Name}", "read_log", new() { ["log"] = log.Name, ["lines"] = "1" }, cancellation);
        foreach (var setting in settings.Harness.AppSettings) await ProbeAsync(probes, $"Setting {setting.Name}", "read_setting", new() { ["setting"] = setting.Name }, cancellation);

        if (settings.Attacks.Enabled)
            await TryAsync("The logs can be searched for attacks", () => services.GetRequiredService<IAttackReader>().ReadAsync(cancellation));
        else Note("This server is not watched for attacks. To change that, set attacks.enabled in the settings.");
        var firewall = services.GetRequiredService<IFirewall>();
        if (LocalServer.WhyNotBlocking(settings, firewall) is not { } reason) Report(true, "Addresses can be blocked in the firewall.");
        else if (settings.Harness.Firewall.Enabled) Report(false, reason);
        else Note(reason);

        await LlmAsync(cancellation);
        foreach (var automation in settings.Automations) Note($"Automation {automation.Name}: {AutomationSchedule.Describe(automation)}, {TimeZoneInfo.Local.Id} time{(automation.Reports ? ", with a report after every run" : "")}.");
        if (settings.Automations.Count == 0) Note("No automations are set. install.md shows how to add the nightly security review and the weekly cleanup.");
        await UpdatesAsync(cancellation);
        if (settings.Telegram.Enabled) await TryAsync("The Telegram bot can write to your chat", () => new TelegramApi(TelegramApi.CreateClient(), settings.Telegram.Token).CheckChatAsync(settings.Telegram.ChatId, cancellation));
        foreach (var channel in services.GetServices<AlertChannel>())
            await TryAsync($"A test alert was sent by {channel.Name}", () => channel.SendAsync(new Alert("This is a test", "The command \"quibbon check\" sent this. Alerts arrive here.", "ok", ""), cancellation));
        if (settings.Telegram is { Enabled: true, Account.Length: > 0 } && services.GetRequiredService<AccountBook>().FindByName(settings.Telegram.Account) is null)
            Note($"telegram.account is {settings.Telegram.Account}, but there is no such account, so the chat can only receive messages. An administrator adds it on the dashboard, under People.");
        if (!settings.AlertsItself) Note("Neither Telegram, e-mail nor a webhook is set up, so alerts are only in the log and on the dashboard.");
        if (settings.Fleet.Enabled) await HubAsync(Peer.Parse(settings.Fleet.Hub)!, cancellation);
        if (settings.Hub.Enabled) await ServersAsync(cancellation);
        if (settings.Phone.Enabled) await PhoneAsync();
        if (settings.ClientAccess.Enabled) await ClientsAsync(cancellation);
        foreach (var device in settings.Devices) await PortAsync($"the PC {device.Name}", cancellation);

        await output.WriteLineAsync(_failures == 0 ? "\nEverything works." : $"\nNot working: {_failures}.");
        return _failures;
    }

    private Task CertificateAsync(string who, EntranceAccess access) =>
        TryAsync($"The certificate for {who} can be used", () =>
        {
            try
            {
                var certificate = EntranceCertificate.Read(access).TargetCertificate;
                var host = new Uri(access.Url).Host;
                if (!certificate.MatchesHostname(host)) throw new IOException($"It is not for {host}.");
                if (certificate.NotAfter < DateTime.Now) throw new IOException($"It ended on {certificate.NotAfter:yyyy-MM-dd}.");
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                throw new IOException(e.Message);
            }

            return Task.CompletedTask;
        });

    private async Task ClientsAsync(CancellationToken cancellation)
    {
        await CertificateAsync("clients", settings.ClientAccess);
        var url = new Uri(settings.ClientAccess.Url);
        var local = settings.ClientAccess.LocalPort;
        if (local is { } behind)
            await TryAsync($"Quibbon waits for clients at 127.0.0.1:{behind}, behind the web server", () => PageAsync(async stop =>
            {
                var stream = await ConnectAsync(new IPEndPoint(IPAddress.Loopback, behind), stop);
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"PROXY TCP4 127.0.0.1 127.0.0.1 {behind} {url.Port}\r\n"), stop);
                return stream;
            }));
        await TryAsync("The address for clients answers on this server", async () =>
        {
            try
            {
                await PageAsync(async stop =>
                {
                    try
                    {
                        // Here and not where the name leads, which may be a router that lets nobody in from this side.
                        return await ConnectAsync(new IPEndPoint(IPAddress.Loopback, url.Port), stop);
                    }
                    catch (SocketException) when (local is not null)
                    {
                        // A web server can have the port on its public address only.
                        return await ConnectAsync(new DnsEndPoint(url.IdnHost, url.Port), stop);
                    }
                });
            }
            catch (Exception e) when (local is not null && e is HttpRequestException or IOException or OperationCanceledException && !cancellation.IsCancellationRequested)
            {
                throw new IOException($"{e.Message} The web server has to pass the connections for {url.Host} at port {url.Port} on to 127.0.0.1:{local}, with proxy_protocol on.");
            }
        });
        Note(local is null ? $"The people of your clients sign in at {settings.ClientAccess.Url}, from everywhere. The port must be open in every firewall in between."
            : $"The people of your clients sign in at {settings.ClientAccess.Url}, from everywhere, through your web server. Its port must be open in every firewall in between, and {local} in none.");
        if (!services.GetRequiredService<AccountBook>().All.Any(a => a.Client.Length > 0)) Note("No client has an account yet. An administrator adds clients and their people on the dashboard, under People.");

        async Task PageAsync(Func<CancellationToken, Task<Stream>> connect)
        {
            using var handler = new SocketsHttpHandler { ConnectCallback = async (_, stop) => await connect(stop) };
            // Nothing is sent that matters, and the certificate has its own line above.
#pragma warning disable CA5359
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            var page = await http.GetStringAsync(settings.ClientAccess.Url, cancellation);
            if (!page.Contains("<body class=\"client\">", StringComparison.Ordinal)) throw new IOException("Another program answers there.");
        }

        static async Task<Stream> ConnectAsync(EndPoint to, CancellationToken stop)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(to, stop);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private async Task PhoneAsync()
    {
        await CertificateAsync("phones", settings.Phone);
        Note(settings.Phone.Public ? $"Phones may open the dashboard from the internet, at {settings.Phone.Url}. The port must be open in every firewall in between."
            : "Phones may open the dashboard only from the network of this server.");
        if (settings.Phones.Count == 0) Note("No phone was added yet. To add one, run: quibbon add-phone NAME");
    }

    private async Task WatchesAsync(CancellationToken cancellation)
    {
        IReadOnlyList<WatchResult> results;
        try
        {
            results = (await services.GetRequiredService<IWatchSource>().ReadAsync(wait: true, cancellation)).Results;
        }
        catch (ProcessFailedException e)
        {
            Report(false, $"Backups, applications and the rest cannot be watched. {e.Message}");
            return;
        }

        foreach (var result in results)
        {
            if (!result.IsKnown) Report(false, $"{result.Id} cannot be read. {result.Problem ?? "It takes too long."}");
            foreach (var line in result.Lines) Report(true, line);
            // The watching works. That something needs attention is for the dashboard and the alerts.
            foreach (var finding in result.Findings) Note($"Needs attention: {finding.Title}. {Text.OneLine(finding.Details, 300)}");
        }
    }

    private async Task DashboardAsync(CancellationToken cancellation)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        await TryAsync($"Quibbon runs, with its dashboard on {settings.Dashboard.Url}", async () =>
        {
            using var response = await http.GetAsync(settings.Dashboard.Url, cancellation);
            response.EnsureSuccessStatusCode();
        });
    }

    private async Task UpdatesAsync(CancellationToken cancellation)
    {
        if (!settings.Updates.Check) return;
        try
        {
            Note(await services.GetRequiredService<DotNetReleases>().ProblemOfAsync(Environment.Version, cancellation) ?? $"The .NET inside Quibbon, {Environment.Version}, has all security fixes.");
        }
        catch (HttpRequestException e)
        {
            // A server may well have no way to Microsoft.
            Note($"Whether the .NET inside Quibbon misses security fixes is not known: {e.Message}");
        }
    }

    /// <summary>Only asks the AI something.</summary>
    /// <returns>0 when it answers, or when there is none on this server.</returns>
    public async Task<int> RunAiAsync(CancellationToken cancellation)
    {
        if (settings.LlmProvider is not ("none" or "hub")) output.WriteLine("Asking it something. With a local model, this can take some minutes.");
        await LlmAsync(cancellation);
        return _failures;
    }

    private async Task LlmAsync(CancellationToken cancellation)
    {
        if (settings.LlmProvider is "none" or "hub")
        {
            Note(settings.LlmProvider == "hub" ? "This server uses the LLM of its hub. The dashboard shows which one it is, and whether it is connected."
                : $"No LLM is set, so Quibbon reports problems but does not look for the cause.{(settings.Fleet.Enabled ? TrustCommand.HowToUseHubLlm : "")}");
            return;
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["answer"] = new JsonObject { ["type"] = "string" } },
            ["required"] = new JsonArray("answer"),
            ["additionalProperties"] = false,
        };
        var watch = Stopwatch.StartNew();
        await TryAsync(() => string.Create(CultureInfo.InvariantCulture, $"The LLM {settings.LlmProvider} {settings.Llm.Model} answers, in {watch.Elapsed.TotalSeconds:0.0} s"),
            () => services.GetRequiredService<ILanguageModel>().AnswerAsync(new LlmRequest("Answer with one JSON object.", """Answer with {"answer": "ready"}.""", schema), cancellation));
    }

    /// <summary>The calls say that they are a test, because a real one would push out the link of the running service.</summary>
    private async Task HubAsync(Peer hub, CancellationToken cancellation)
    {
        if (settings.Fleet.HubAwayMinutes > 0)
            Note(settings.AlertsItself ? string.Create(CultureInfo.InvariantCulture, $"You hear from this server when its hub has been away for {settings.Fleet.HubAwayMinutes:0.#} min.")
                : "When the hub is down, nobody hears of it from this server, because it has no alerts of its own.");
        if (hub.HasAddress) await TryAsync($"The hub {hub.Address} knows this server", () => CallAsync(hub, cancellation));
        else
        {
            await PortAsync("the hub", cancellation);
            Note($"Whether the hub gets through to port {settings.Port} depends on the firewalls. The hub's dashboard shows it.");
        }
    }

    private async Task ServersAsync(CancellationToken cancellation)
    {
        if (settings.Hub.AcceptCalls) await PortAsync("servers", cancellation);
        foreach (var member in services.GetRequiredService<Hub>().Members)
            if (member.Peer is { HasAddress: true } peer) await TryAsync($"The server {member.Name} answers this hub on {peer.Address}", () => CallAsync(peer, cancellation));
    }

    private async Task CallAsync(Peer peer, CancellationToken cancellation)
    {
        using var link = await LinkCaller.CallAsync(peer, services.GetRequiredService<Identity>(), test: true, cancellation);
    }

    private async Task PortAsync(string whom, CancellationToken cancellation) => await TryAsync($"Quibbon waits for {whom} on port {settings.Port}", async () =>
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync("127.0.0.1", settings.Port, cancellation);
        }
        catch (SocketException e)
        {
            throw new IOException(e.Message, e);
        }
    });

    private async Task ProbeAsync(ProbeCatalog probes, string what, string check, Dictionary<string, string> arguments, CancellationToken cancellation) =>
        await TryAsync($"{what} can be read", async () =>
        {
            var text = await probes.RunAsync(check, arguments, cancellation);
            if (text.StartsWith(ProbeCatalog.Failed, StringComparison.Ordinal)) throw new IOException(text[ProbeCatalog.Failed.Length..].Trim());
        });

    private Task<bool> TryAsync(string what, Func<Task> attempt) => TryAsync(() => what, attempt);

    private async Task<bool> TryAsync(Func<string> what, Func<Task> attempt)
    {
        try
        {
            await attempt();
            Report(true, $"{what()}.");
            return true;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or LlmException or TelegramException or ProcessFailedException or RejectedException or TaskCanceledException)
        {
            Report(false, $"{what()}: no. {e.Message}");
            return false;
        }
    }

    private void Report(bool ok, string text)
    {
        if (!ok) _failures++;
        output.WriteLine($"{(ok ? "ok  " : "FAIL")}  {text}");
    }

    private void Note(string text) => output.WriteLine($"note  {text}");

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
