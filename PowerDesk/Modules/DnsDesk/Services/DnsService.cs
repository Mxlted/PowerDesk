using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using PowerDesk.Core.Logging;
using PowerDesk.Modules.DnsDesk.Models;

namespace PowerDesk.Modules.DnsDesk.Services;

internal sealed record DnsApplyResult(bool Success, string Message, IReadOnlyList<DnsAdapter>? Adapters);
internal delegate Task<(int ExitCode, string Output, string Error)> DnsProcessRunner(
    string fileName, string[] args, CancellationToken cancellationToken);

public sealed class DnsService
{
    private readonly TimeSpan _processTimeout = TimeSpan.FromSeconds(15);

    // netsh/ipconfig write their (possibly localized) output in the OEM code page, not UTF-8.
    // Decoding with the wrong encoding turns failure text into mojibake, so resolve it once.
    private static readonly Encoding? ConsoleEncoding = ResolveConsoleEncoding();

    private readonly ILogger _log;
    private readonly Func<IReadOnlyList<DnsAdapter>> _readAdapters;
    private readonly DnsProcessRunner _runProcess;

    public DnsService(ILogger log)
    {
        _log = log;
        _readAdapters = ReadWindowsAdapters;
        _runProcess = RunProcessAsync;
    }

    internal DnsService(ILogger log, Func<IReadOnlyList<DnsAdapter>> readAdapters,
        DnsProcessRunner runProcess, TimeSpan? processTimeout = null)
    {
        _log = log;
        _readAdapters = readAdapters;
        _runProcess = runProcess;
        if (processTimeout.HasValue) _processTimeout = processTimeout.Value;
    }

    /// <summary>
    /// Enumerates physical/virtual adapters (loopback and tunnels excluded) with their DNS servers,
    /// gateways and IPv6 usability. Safe to call from a background thread.
    /// </summary>
    public IReadOnlyList<DnsAdapter> GetAdapters() => _readAdapters();

    private IReadOnlyList<DnsAdapter> ReadWindowsAdapters()
    {
        var adapters = new List<DnsAdapter>();
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (Exception ex)
        {
            _log.Error("DNS adapter enumeration", ex);
            throw;
        }

        foreach (var adapter in interfaces)
        {
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            if (string.IsNullOrWhiteSpace(adapter.Name))
                continue;

            try { adapters.Add(ReadAdapter(adapter)); }
            catch (Exception ex)
            {
                _log.Error($"DNS adapter properties: {adapter.Name}", ex);
            }
        }

        return adapters
            .OrderByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private DnsAdapter ReadAdapter(NetworkInterface adapter)
    {
        var props = adapter.GetIPProperties();
        var supportsIpv4 = adapter.Supports(NetworkInterfaceComponent.IPv4);
        var supportsIpv6 = adapter.Supports(NetworkInterfaceComponent.IPv6);
        var dns = props.DnsAddresses;
        var gateways = props.GatewayAddresses.Select(g => g.Address).ToList();
        var unicast = props.UnicastAddresses.Select(a => a.Address);
        return new DnsAdapter
        {
            Id = adapter.Id,
            Name = adapter.Name,
            Description = adapter.Description,
            InterfaceType = adapter.NetworkInterfaceType,
            Status = adapter.OperationalStatus,
            Ipv4 = new(DnsLogic.FormatAddresses(dns, AddressFamily.InterNetwork),
                supportsIpv4 ? ReadManualServers(adapter.Id, AddressFamily.InterNetwork) : null),
            Ipv6 = new(DnsLogic.FormatAddresses(dns, AddressFamily.InterNetworkV6),
                supportsIpv6 ? ReadManualServers(adapter.Id, AddressFamily.InterNetworkV6) : null),
            GatewayAddresses = FormatGateways(gateways),
            HasIpv4 = supportsIpv4,
            HasIpv6 = supportsIpv6,
            HasUsableIpv6 = supportsIpv6 && DnsLogic.HasUsableIpv6(adapter.OperationalStatus, unicast, gateways),
        };
    }

    // IP address assignment and DNS assignment are independent. Check the per-family
    // DNS override, even when DHCP happens to supply the same servers as the profile.
    private string? ReadManualServers(string id, AddressFamily family)
    {
        if (!Guid.TryParse(id, out var guid)) return null;
        var stack = family == AddressFamily.InterNetwork ? "Tcpip" : "Tcpip6";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{stack}\Parameters\Interfaces\{guid:B}");
            if (key is null) return null;
            var value = key.GetValue("NameServer", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null && !key.GetValueNames().Contains("NameServer", StringComparer.OrdinalIgnoreCase))
                return string.Empty;
            return DnsLogic.ParseManualServers(value, family);
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not read {stack} DNS settings: {ex.Message}");
            return null;
        }
    }

    // One scan after confirmation and one after every attempt. Each readback is
    // also the preflight for the next step and the final one feeds the grid.
    internal async Task<DnsApplyResult> ApplyProfileAsync(DnsApplyPlan plan)
    {
        if (plan.Error is not null) return new(false, plan.Error, null);

        string? failure = null;
        for (var completed = 0; ; completed++)
        {
            IReadOnlyList<DnsAdapter> adapters;
            try { adapters = await Task.Run(GetAdapters); }
            catch (Exception ex)
            {
                _log.Error("Check DNS settings", ex);
                return Failed($"{failure} Could not read DNS settings. Refresh to check the adapter.".Trim(), null, completed);
            }

            failure ??= DnsLogic.VerifySnapshot(plan, adapters, completed);
            if (failure is not null) return Failed(failure, adapters, completed);
            if (completed == plan.Steps.Count)
                return new(true, DnsLogic.DescribeSuccess(plan), adapters);

            var step = plan.Steps[completed];
            try
            {
                var result = await RunToolAsync("netsh.exe", step.Args);
                if (!result.Success) failure = $"{step.Label} failed. {result.Message}";
            }
            catch (Exception ex)
            {
                _log.Error(step.Label, ex);
                failure = $"{step.Label} failed. {ex.Message}";
            }
        }

        DnsApplyResult Failed(string reason, IReadOnlyList<DnsAdapter>? adapters, int attempts)
        {
            var outcome = attempts == 0 ? "No commands were run." : "DNS may have changed.";
            if (attempts > 0 && adapters is not null) outcome += " Check the current settings.";
            return new(false, $"'{plan.Adapter.Name}' · {reason} {outcome}", adapters);
        }
    }

    public async Task<(bool Success, string Message)> FlushDnsAsync()
    {
        var result = await RunToolAsync("ipconfig.exe", "/flushdns");
        return result.Success ? (true, "DNS resolver cache flushed.") : result;
    }

    private async Task<(bool Success, string Message)> RunToolAsync(string exe, params string[] args)
    {
        using var timeout = new CancellationTokenSource(_processTimeout);
        try
        {
            var result = await _runProcess(Path.Combine(Environment.SystemDirectory, exe), args, timeout.Token);
            if (result.ExitCode == 0) return (true, string.Empty);
            var message = FirstNonEmpty(result.Error, result.Output);
            return (false, message.Length == 0 ? $"{exe} exited with code {result.ExitCode}." : message);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var message = $"{exe} timed out after {_processTimeout.TotalSeconds:0.###} seconds.";
            _log.Warn(message);
            return (false, message);
        }
    }

    private async Task<(int ExitCode, string Output, string Error)> RunProcessAsync(
        string fileName, string[] args, CancellationToken token)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ConsoleEncoding,
            StandardErrorEncoding = ConsoleEncoding,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        Process? process;
        try { process = Process.Start(psi); }
        catch (Exception ex)
        {
            _log.Error($"Start {fileName}", ex);
            return (-1, string.Empty, $"Could not start {Path.GetFileName(fileName)}: {ex.Message}");
        }
        if (process is null) return (-1, string.Empty, $"Could not start {Path.GetFileName(fileName)}.");

        using (process)
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(token);
            var errorTask = process.StandardError.ReadToEndAsync(token);
            try
            {
                // Include redirected pipes in the deadline, even if a child keeps one open.
                await Task.WhenAll(process.WaitForExitAsync(token), outputTask, errorTask).WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
                _log.Warn($"{Path.GetFileName(fileName)} {string.Join(' ', args)} exited {process.ExitCode}: {FirstNonEmpty(error, output)}");
            return (process.ExitCode, output, error);
        }
    }

    private static string FirstNonEmpty(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) ? CollapseWhitespace(a) : CollapseWhitespace(b);

    private static string CollapseWhitespace(string text) =>
        string.Join(" ", (text ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string FormatGateways(IEnumerable<IPAddress> gateways)
    {
        var list = gateways
            .Where(g => !IPAddress.Any.Equals(g) && !IPAddress.IPv6Any.Equals(g))
            .Select(g => g.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list.Count == 0 ? "-" : string.Join(", ", list);
    }

    private static Encoding? ResolveConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var codePage = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            return codePage > 0 ? Encoding.GetEncoding(codePage) : null;
        }
        catch
        {
            return null;
        }
    }
}
