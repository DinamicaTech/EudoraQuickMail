using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace QuickMail.Services;

/// <summary>
/// Opt-in setup for the private tailnet endpoint. It never opens a public listener, invokes
/// Funnel, replaces an existing Serve endpoint, or stores Tailscale authentication material.
/// </summary>
public sealed class TailscaleRemoteSetupService
{
    public const int HttpsPort = 8443;
    private const string WingetPackage = "Tailscale.Tailscale";

    private sealed record CommandResult(int ExitCode, string Output);

    public async Task<string> ActivateAsync(Action<string> progress)
    {
        progress("Looking for Tailscale…");
        var cli = FindTailscale();
        if (cli == null)
        {
            progress("Installing Tailscale via Windows Package Manager…");
            var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "winget.exe");
            if (!File.Exists(winget)) throw new InvalidOperationException(
                "Windows Package Manager is unavailable. Install Tailscale from https://tailscale.com/download/windows.");
            var install = await RunAsync(winget, ["install", "--id", WingetPackage,
                "--exact", "--source", "winget", "--silent", "--accept-package-agreements",
                "--accept-source-agreements"], TimeSpan.FromMinutes(5));
            if (install.ExitCode != 0)
                throw new InvalidOperationException("Tailscale installation did not complete. " +
                    Trim(install.Output) + " You can install it from https://tailscale.com/download/windows.");
            cli = FindTailscale();
            if (cli == null) throw new InvalidOperationException(
                "Tailscale was installed but its command-line tool was not found. Restart EQM and try again.");
        }

        progress("Checking Tailscale sign-in…");
        var state = await StatusAsync(cli);
        if (state.BackendState != "Running")
        {
            progress("Waiting for Tailscale sign-in in your browser…");
            var login = await RunAsync(cli, ["login"], TimeSpan.FromMinutes(3));
            state = await StatusAsync(cli);
            if (state.BackendState != "Running" && login.ExitCode == 0)
            {
                progress("Connecting Tailscale…");
                _ = await RunAsync(cli, ["up"], TimeSpan.FromMinutes(1));
                state = await StatusAsync(cli);
            }
            if (state.BackendState != "Running")
                throw new InvalidOperationException("Complete Tailscale sign-in in the browser, then activate " +
                    "the remote client again. " + Trim(login.Output));
        }

        progress("Checking existing private web services…");
        var before = await RunAsync(cli, ["serve", "status", "--json"], TimeSpan.FromSeconds(15));
        if (before.ExitCode != 0) throw new InvalidOperationException(
            "Could not inspect the existing Tailscale Serve configuration. " + Trim(before.Output));
        EnsureServeStatusReadable(before.Output);
        var portConfig = GetPortConfig(before.Output, HttpsPort);
        var occupied = portConfig != null;
        var ours = occupied && portConfig!.Contains("127.0.0.1:48937", StringComparison.Ordinal);
        if (FunnelEnabled(before.Output, HttpsPort) && !ours)
            throw new InvalidOperationException(
                $"Tailscale Funnel already uses port {HttpsPort}. EQM left that public endpoint unchanged.");
        if (occupied && !ours) throw new InvalidOperationException(
            $"Tailscale Serve already uses HTTPS port {HttpsPort}. EQM left that configuration unchanged.");
        if (!ours || FunnelEnabled(before.Output, HttpsPort))
        {
            progress("Activating the private HTTPS endpoint…");
            var consentOpened = 0;
            var serve = await RunAsync(cli,
                ["serve", "--bg", "--yes", $"--https={HttpsPort}", PrivateRemoteAccessService.Port.ToString()],
                TimeSpan.FromMinutes(5), line =>
                {
                    if (!TryGetServeConsentUrl(line, out var consentUrl) ||
                        Interlocked.Exchange(ref consentOpened, 1) != 0) return;
                    progress("Approve Tailscale Serve and HTTPS certificates in your browser…");
                    try { Process.Start(new ProcessStartInfo(consentUrl) { UseShellExecute = true }); }
                    catch (Exception ex) { progress("Open this Tailscale approval page: " + consentUrl + " (" + ex.Message + ")"); }
                });
            if (serve.ExitCode != 0) throw new InvalidOperationException(
                "Could not activate Tailscale Serve. Complete any Tailscale HTTPS approval, then try again. " +
                Trim(serve.Output));
        }

        progress("Verifying the private endpoint…");
        var after = await RunAsync(cli, ["serve", "status", "--json"], TimeSpan.FromSeconds(15));
        if (after.ExitCode != 0 ||
            GetPortConfig(after.Output, HttpsPort)?.Contains("127.0.0.1:48937", StringComparison.Ordinal) != true ||
            FunnelEnabled(after.Output, HttpsPort))
            throw new InvalidOperationException("Tailscale did not confirm the EQM endpoint. " + Trim(after.Output));

        var dns = state.DnsName.TrimEnd('.');
        if (!dns.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ||
            Uri.CheckHostName(dns) != UriHostNameType.Dns)
            throw new InvalidOperationException("Tailscale is connected but did not report a private DNS name.");
        return $"https://{dns}:{HttpsPort}/";
    }

    internal static string? GetPortConfig(string json, int port)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("Web", out var web) && web.ValueKind == JsonValueKind.Object)
                foreach (var entry in web.EnumerateObject())
                    if (entry.Name.EndsWith(":" + port, StringComparison.Ordinal)) return entry.Value.GetRawText();
            if (document.RootElement.TryGetProperty("TCP", out var tcp) && tcp.ValueKind == JsonValueKind.Object)
                foreach (var entry in tcp.EnumerateObject())
                    if (entry.Name == port.ToString()) return entry.Value.GetRawText();
        }
        catch (JsonException) { }
        return null;
    }

    private static void EnsureServeStatusReadable(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return;
        }
        catch (JsonException) { }
        throw new InvalidOperationException(
            "Tailscale returned an unreadable Serve configuration. EQM left it unchanged.");
    }

    internal static bool TryGetServeConsentUrl(string line, out string url)
    {
        url = "";
        if (!Uri.TryCreate(line.Trim(), UriKind.Absolute, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps ||
            !candidate.Host.Equals("login.tailscale.com", StringComparison.OrdinalIgnoreCase) ||
            !candidate.AbsolutePath.Equals("/f/serve", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(candidate.UserInfo)) return false;
        url = candidate.AbsoluteUri;
        return true;
    }

    internal static bool FunnelEnabled(string json, int port)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("AllowFunnel", out var funnel) &&
                funnel.ValueKind == JsonValueKind.Object)
                foreach (var entry in funnel.EnumerateObject())
                    if (entry.Name.EndsWith(":" + port, StringComparison.Ordinal) &&
                        entry.Value.ValueKind == JsonValueKind.True) return true;
        }
        catch (JsonException) { }
        return false;
    }

    private static async Task<(string BackendState, string DnsName)> StatusAsync(string cli)
    {
        var result = await RunAsync(cli, ["status", "--json"], TimeSpan.FromSeconds(15));
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Could not check Tailscale status. " + Trim(result.Output));
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            var backend = root.GetProperty("BackendState").GetString() ?? "";
            var dns = root.TryGetProperty("Self", out var self) &&
                self.ValueKind == JsonValueKind.Object &&
                self.TryGetProperty("DNSName", out var dnsElement) ? dnsElement.GetString() ?? "" : "";
            return (backend, dns);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("Tailscale returned an unreadable status.", ex);
        }
    }

    private static string? FindTailscale()
    {
        var common = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tailscale", "tailscale.exe")
        };
        foreach (var path in common)
            if (File.Exists(path)) return path;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, "tailscale.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static async Task<CommandResult> RunAsync(string file, string[] args, TimeSpan timeout,
        Action<string>? onOutput = null)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        try { process.Start(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(file)}.", ex);
        }
        using var cts = new CancellationTokenSource(timeout);
        var stdout = ReadLinesAsync(process.StandardOutput, onOutput, cts.Token);
        var stderr = ReadLinesAsync(process.StandardError, onOutput, cts.Token);
        try { await process.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish within {timeout.TotalMinutes:N0} minutes.");
        }
        return new CommandResult(process.ExitCode, (await stdout) + "\n" + (await stderr));
    }

    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string>? onOutput,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            output.AppendLine(line);
            onOutput?.Invoke(line);
        }
        return output.ToString();
    }

    private static string Trim(string text) => text.Length > 500 ? text[..500] : text.Trim();
}
