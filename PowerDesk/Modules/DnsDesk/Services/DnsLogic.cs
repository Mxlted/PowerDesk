using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using PowerDesk.Modules.DnsDesk.Models;

namespace PowerDesk.Modules.DnsDesk.Services;

/// <summary>A single netsh invocation planned by <see cref="DnsLogic.PlanApply"/>.</summary>
internal sealed record NetshStep(string Label, string[] Args, AddressFamily Family, string ExpectedManual);

/// <summary>
/// The pure result of planning a DNS profile change: which netsh calls to run, which stacks
/// they touch, and human-readable notes about stacks that were intentionally skipped.
/// </summary>
internal sealed class DnsApplyPlan(DnsAdapter adapter, DnsProfile profile)
{
    public DnsAdapter Adapter { get; } = adapter;
    public DnsProfile Profile { get; } = profile;
    public List<NetshStep> Steps { get; } = new();
    public List<AddressFamily> TargetFamilies { get; } = new();
    public List<string> Notes { get; } = new();
    public string Ipv4Preview { get; set; } = string.Empty;
    public string Ipv6Preview { get; set; } = string.Empty;
    public string? Error { get; set; }
    public string Confirmation =>
        $"Apply '{Profile.Name}' to '{Adapter.Name}'?\n\n{Ipv4Preview}\n\n{Ipv6Preview}\n\n" +
        "Changing DNS can interrupt access to websites and local services.";
}

/// <summary>
/// Windows-free DNS logic so it can be unit tested: IPv6 usability, address validation,
/// list formatting and netsh command planning.
/// </summary>
internal static class DnsLogic
{
    /// <summary>
    /// True for an IPv6 unicast address that could plausibly reach a public resolver:
    /// global unicast (2000::/3) or unique-local (fc00::/7). Link-local, site-local (deprecated),
    /// multicast, loopback, unspecified and IPv4-mapped addresses are rejected.
    /// </summary>
    public static bool IsUsableIpv6Address(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal) return false;
        if (address.IsIPv4MappedToIPv6) return false;
        if (IPAddress.IPv6Loopback.Equals(address) || IPAddress.IPv6Any.Equals(address) || IPAddress.IPv6None.Equals(address))
            return false;
        var first = address.GetAddressBytes()[0];
        var isGlobal = (first & 0xE0) == 0x20;   // 2000::/3
        var isUniqueLocal = (first & 0xFE) == 0xFC; // fc00::/7
        return isGlobal || isUniqueLocal;
    }

    /// <summary>True for an IPv6 gateway entry that represents a real next hop.</summary>
    public static bool IsIpv6Gateway(IPAddress? address) =>
        address is not null &&
        address.AddressFamily == AddressFamily.InterNetworkV6 &&
        !IPAddress.IPv6Any.Equals(address) &&
        !IPAddress.IPv6None.Equals(address);

    /// <summary>
    /// An adapter has a usable IPv6 route when it is up, owns a routable IPv6 unicast address
    /// and has an IPv6 default gateway. Adapters that only carry a link-local fe80:: address
    /// (the common "IPv6 enabled but not provisioned" case) are not usable, so IPv6 DNS is skipped.
    /// </summary>
    public static bool HasUsableIpv6(OperationalStatus status, IEnumerable<IPAddress> unicast, IEnumerable<IPAddress> gateways)
    {
        if (status != OperationalStatus.Up) return false;
        return unicast.Any(IsUsableIpv6Address) && gateways.Any(IsIpv6Gateway);
    }

    /// <summary>Distinct, ordered, comma-joined address list for one family, or "-" when empty.</summary>
    public static string FormatAddresses(IEnumerable<IPAddress> addresses, AddressFamily family)
    {
        var list = addresses
            .Where(a => a is not null && a.AddressFamily == family)
            .Select(a => a.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list.Count == 0 ? "-" : string.Join(", ", list);
    }

    // The per-interface NameServer value can use spaces or commas. Preserve order,
    // and never interpret unreadable data as a request for automatic DNS.
    public static string? ParseManualServers(object? value, AddressFamily family)
    {
        if (value is not string text) return null;
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var servers = new List<string>();
        foreach (var part in text.Split([',', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPAddress.TryParse(part, out var ip) || ip.AddressFamily != family) return null;
            servers.Add(ip.ToString());
        }
        return servers.Count > 0 ? string.Join(", ", servers) : null;
    }

    /// <summary>
    /// Strict parse of a DNS server address for the given family. Rejects shorthand IPv4
    /// ("1.1"), ports, zone ids, unspecified, multicast and broadcast addresses.
    /// </summary>
    public static bool TryParseAddress(string? text, AddressFamily family, out IPAddress? address, out string error)
    {
        address = null;
        error = string.Empty;
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "Address is empty.";
            return false;
        }
        if (family == AddressFamily.InterNetworkV6 && value.StartsWith('[') && value.EndsWith(']'))
            value = value[1..^1];

        if (value.Contains('%'))
        {
            error = $"'{value}' contains a zone index, which cannot be used for a DNS server.";
            return false;
        }

        if (value.Contains('[') || value.Contains(']') ||
            !IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != family)
        {
            error = family == AddressFamily.InterNetwork
                ? $"'{value}' is not a valid IPv4 address."
                : $"'{value}' is not a valid IPv6 address.";
            return false;
        }

        if (family == AddressFamily.InterNetwork)
        {
            var parts = value.Split('.');
            if (parts.Length != 4 || parts.Any(p => p.Length == 0 || p.Length > 3 ||
                (p.Length > 1 && p[0] == '0') || !p.All(char.IsAsciiDigit)))
            {
                error = $"'{value}' is not a valid dotted IPv4 address.";
                return false;
            }
            if (IPAddress.Any.Equals(parsed) || IPAddress.Broadcast.Equals(parsed))
            {
                error = $"'{value}' cannot be used as a DNS server.";
                return false;
            }
            var first = parsed.GetAddressBytes()[0];
            if (first >= 224)
            {
                error = $"'{value}' is a multicast or reserved address.";
                return false;
            }
        }
        else
        {
            if (IPAddress.IPv6Any.Equals(parsed) || IPAddress.IPv6None.Equals(parsed) || parsed.IsIPv6Multicast || parsed.IsIPv4MappedToIPv6)
            {
                error = $"'{value}' cannot be used as a DNS server.";
                return false;
            }
        }

        address = parsed;
        return true;
    }

    /// <summary>
    /// Validates every address in a static profile. Returns an empty list when the profile is
    /// usable. DHCP profiles are always valid. A profile with no addresses at all is invalid.
    /// </summary>
    public static IReadOnlyList<string> ValidateProfile(DnsProfile profile)
    {
        var errors = new List<string>();
        if (profile.UseDhcp) return errors;

        var primary4 = Check(profile.Ipv4Primary, AddressFamily.InterNetwork, "IPv4 primary");
        var secondary4 = Check(profile.Ipv4Secondary, AddressFamily.InterNetwork, "IPv4 secondary");
        var primary6 = Check(profile.Ipv6Primary, AddressFamily.InterNetworkV6, "IPv6 primary");
        var secondary6 = Check(profile.Ipv6Secondary, AddressFamily.InterNetworkV6, "IPv6 secondary");

        if (string.IsNullOrWhiteSpace(profile.Ipv4Primary) && !string.IsNullOrWhiteSpace(profile.Ipv4Secondary))
            errors.Add("IPv4 secondary requires an IPv4 primary address.");
        if (string.IsNullOrWhiteSpace(profile.Ipv6Primary) && !string.IsNullOrWhiteSpace(profile.Ipv6Secondary))
            errors.Add("IPv6 secondary requires an IPv6 primary address.");
        if (string.IsNullOrWhiteSpace(profile.Ipv4Primary) && string.IsNullOrWhiteSpace(profile.Ipv6Primary))
            errors.Add("Enter at least one primary DNS address.");
        if (primary4?.Equals(secondary4) == true)
            errors.Add("IPv4 primary and secondary must differ.");
        if (primary6?.Equals(secondary6) == true)
            errors.Add("IPv6 primary and secondary must differ.");
        return errors;

        IPAddress? Check(string value, AddressFamily family, string label)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (TryParseAddress(value, family, out var ip, out var error)) return ip;
            errors.Add($"{label} — {error}");
            return null;
        }
    }

    /// <summary>Use the same canonical addresses in previews, netsh arguments and readback.</summary>
    public static DnsProfile Normalize(DnsProfile profile) => new()
    {
        Name = profile.Name,
        UseDhcp = profile.UseDhcp,
        IsCustom = profile.IsCustom,
        Ipv4Primary = Clean(profile.Ipv4Primary, AddressFamily.InterNetwork),
        Ipv4Secondary = Clean(profile.Ipv4Secondary, AddressFamily.InterNetwork),
        Ipv6Primary = Clean(profile.Ipv6Primary, AddressFamily.InterNetworkV6),
        Ipv6Secondary = Clean(profile.Ipv6Secondary, AddressFamily.InterNetworkV6),
    };

    private static string Clean(string? value, AddressFamily family) =>
        TryParseAddress(value, family, out var address, out _) ? address!.ToString() : value?.Trim() ?? string.Empty;

    private static string FamilyLabel(AddressFamily family) =>
        family == AddressFamily.InterNetwork ? "IPv4" : "IPv6";

    public static DnsApplyPlan PlanApply(DnsAdapter adapter, DnsProfile profile)
    {
        profile = Normalize(profile);
        var plan = new DnsApplyPlan(adapter, profile);
        var errors = ValidateProfile(profile);
        if (errors.Count > 0) plan.Error = string.Join(" ", errors);
        if (string.IsNullOrWhiteSpace(adapter.Id) || string.IsNullOrWhiteSpace(adapter.Name))
            plan.Error = "Cannot identify this adapter. Refresh and select it again.";

        var name = $"name={adapter.Name}";
        plan.Ipv4Preview = PlanFamily(AddressFamily.InterNetwork, adapter.HasIpv4, adapter.Ipv4,
            profile.Ipv4Primary, profile.Ipv4Secondary);
        plan.Ipv6Preview = PlanFamily(AddressFamily.InterNetworkV6, adapter.HasIpv6, adapter.Ipv6,
            profile.Ipv6Primary, profile.Ipv6Secondary);

        if (plan.Error is not null)
            plan.Steps.Clear();
        else if (plan.Steps.Count == 0)
            plan.Error = plan.TargetFamilies.Count > 0
                ? "DNS already matches this profile."
                : $"'{adapter.Name}' has no usable IP stack matching the '{profile.Name}' profile.";
        return plan;

        string PlanFamily(AddressFamily family, bool supported, DnsServers current, string primary, string secondary)
        {
            var label = FamilyLabel(family);
            var stack = family == AddressFamily.InterNetwork ? "ipv4" : "ipv6";
            if (!supported) return $"{label} unavailable on this adapter.";
            var before = $"{label} now · {current.Description}\n";
            if (errors.Count > 0) return before + "Check the profile addresses.";
            var noIpv6Route = family == AddressFamily.InterNetworkV6 && !adapter.HasUsableIpv6;
            if (!profile.UseDhcp && (primary.Length == 0 || noIpv6Route))
            {
                var note = noIpv6Route ? "IPv6 skipped because the adapter has no usable IPv6 route"
                    : $"{label} skipped because the profile has no {label} DNS servers";
                plan.Notes.Add(note);
                return before + note;
            }

            var target = profile.UseDhcp ? string.Empty : secondary.Length == 0 ? primary : $"{primary}, {secondary}";
            if (current.Manual is null)
                plan.Error ??= $"Cannot read the {label} DNS setting. Refresh before applying.";
            plan.TargetFamilies.Add(family);
            if (current.Matches(target)) return before + "Already matches this profile.";

            if (profile.UseDhcp)
            {
                plan.Steps.Add(new NetshStep($"{label} DNS to automatic",
                    ["interface", stack, "set", "dnsservers", name, "source=dhcp"], family, target));
                return before + "After · Automatic (DHCP)";
            }

            plan.Steps.Add(new NetshStep($"{label} primary DNS",
                ["interface", stack, "set", "dnsservers", name, "source=static", $"address={primary}", "register=primary", "validate=no"],
                family, primary));
            if (secondary.Length > 0)
                plan.Steps.Add(new NetshStep($"{label} secondary DNS",
                    ["interface", stack, "add", "dnsservers", name, $"address={secondary}", "index=2", "validate=no"],
                    family, target));
            return before + $"After · {target} (manual)";
        }
    }

    // The command uses the alias, while the picker tracks the adapter by id. Both
    // must still identify one and the same adapter for every step of the plan.
    public static string? VerifySnapshot(DnsApplyPlan plan, IReadOnlyList<DnsAdapter> adapters, int completed)
    {
        var before = plan.Adapter;
        var matches = adapters.Where(a => string.Equals(a.Id, before.Id, StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(a.Name, before.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1 || !string.Equals(matches[0].Id, before.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(matches[0].Name, before.Name, StringComparison.OrdinalIgnoreCase))
            return $"Cannot confirm the identity of '{before.Name}'. Select the adapter again.";

        var live = matches[0];
        if (live.InterfaceType != before.InterfaceType || live.Status != before.Status ||
            live.HasIpv4 != before.HasIpv4 || live.HasIpv6 != before.HasIpv6 ||
            (!plan.Profile.UseDhcp && live.HasUsableIpv6 != before.HasUsableIpv6))
            return $"The network status or IP support on '{before.Name}' changed. Review the adapter again.";

        foreach (var family in plan.TargetFamilies)
        {
            var label = FamilyLabel(family);
            var original = family == AddressFamily.InterNetwork ? before.Ipv4 : before.Ipv6;
            var current = family == AddressFamily.InterNetwork ? live.Ipv4 : live.Ipv6;
            var last = plan.Steps.Take(completed).LastOrDefault(s => s.Family == family);
            if (last is null)
            {
                if (original != current) return $"{label} DNS changed since the preview. Review the new settings.";
                continue;
            }
            if (current.Matches(last.ExpectedManual)) continue;
            var expected = last.ExpectedManual.Length == 0 ? "automatic DNS" : last.ExpectedManual;
            return $"Could not verify {label} DNS. Expected {expected}. Windows reports {current.Description}.";
        }
        return null;
    }

    /// <summary>Success message summarising what was applied and what was skipped.</summary>
    public static string DescribeSuccess(DnsApplyPlan plan)
    {
        var stacks = string.Join(" + ", plan.TargetFamilies.Select(FamilyLabel));
        if (plan.Profile.UseDhcp)
            return $"DNS set to automatic ({stacks}) on '{plan.Adapter.Name}'.";
        var notes = plan.Notes.Count == 0 ? string.Empty : $" {string.Join(". ", plan.Notes)}.";
        return $"Verified '{plan.Profile.Name}' DNS on '{plan.Adapter.Name}' ({stacks}).{notes}";
    }

    public static string? DescribeChange(DnsApplyPlan? plan)
    {
        if (plan is null || plan.Error is not null || plan.Profile.IsCustom) return null;

        // A secondary server is added separately. Only show the final list for each changed family.
        var changes = plan.Steps.GroupBy(s => s.Family);
        if (plan.Profile.UseDhcp)
            return $"Use the network's DNS servers for {string.Join(" and ", changes.Select(g => FamilyLabel(g.Key)))}.";
        return string.Join("\n", changes.Select(g => $"{FamilyLabel(g.Key)}   {g.Last().ExpectedManual}"));
    }

    public static IReadOnlyList<DnsAdapter> ConfigurableAdapters(IEnumerable<DnsAdapter> adapters) =>
        adapters
            .Where(a => a.InterfaceType != NetworkInterfaceType.Loopback && (a.HasIpv4 || a.HasIpv6))
            .OrderByDescending(a => a.IsUp)
            .ThenByDescending(a => a.HasGateway)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Pick the first connection initially. Never substitute another adapter for a lost selection.</summary>
    public static DnsAdapter? SelectAfterRefresh(IReadOnlyList<DnsAdapter> adapters, string? previousId)
    {
        if (previousId is null) return adapters.FirstOrDefault();
        return adapters.FirstOrDefault(a => string.Equals(a.Id, previousId, StringComparison.OrdinalIgnoreCase));
    }
}
