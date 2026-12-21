using System.Net.NetworkInformation;

namespace PowerDesk.Modules.DnsDesk.Models;

// Windows can return the same active addresses in either mode. An empty manual
// list means automatic DNS. A null list means the setting couldn't be read.
internal sealed record DnsServers(string Active, string? Manual)
{
    public bool Matches(string expected) =>
        Manual == expected && (expected.Length == 0 || Active == expected);

    public string Description => Manual switch
    {
        null => $"{Active} (source unknown)",
        "" => Active == "-" ? "Automatic, no servers yet" : $"{Active} (automatic)",
        _ when Manual != Active => $"{Manual} (manual), currently using {Active}",
        _ => $"{Active} (manual)",
    };
}

public sealed record DnsAdapter
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public NetworkInterfaceType InterfaceType { get; init; }
    public OperationalStatus Status { get; init; }
    internal DnsServers Ipv4 { get; init; } = new("-", null);
    internal DnsServers Ipv6 { get; init; } = new("-", null);
    public bool HasGateway { get; init; }
    public bool HasIpv4 { get; init; }
    public bool HasIpv6 { get; init; }
    public bool HasUsableIpv6 { get; init; }

    public bool IsUp => Status == OperationalStatus.Up;
    public string? CurrentIpv4 => HasIpv4 ? $"IPv4   {Ipv4.Description}" : null;
    public string? CurrentIpv6
    {
        get
        {
            if (!HasIpv6) return null;
            if (HasIpv4 && !HasUsableIpv6 && Ipv6 is { Active: "-", Manual: "" }) return null;
            return $"IPv6   {Ipv6.Description}";
        }
    }

    public override string ToString() => IsUp ? $"{Name} (connected)" : $"{Name} (disconnected)";
}

public sealed class DnsProfile
{
    public string Name { get; init; } = string.Empty;
    public string Ipv4Primary { get; init; } = string.Empty;
    public string Ipv4Secondary { get; init; } = string.Empty;
    public string Ipv6Primary { get; init; } = string.Empty;
    public string Ipv6Secondary { get; init; } = string.Empty;
    public bool UseDhcp { get; init; }
    /// <summary>True for the editable "Custom" profile whose addresses come from the view.</summary>
    public bool IsCustom { get; init; }

    public override string ToString() => Name;
}
