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
    public string Ipv4DnsServers => Ipv4.Active;
    public string Ipv6DnsServers => Ipv6.Active;
    public string GatewayAddresses { get; init; } = string.Empty;
    public bool HasIpv4 { get; init; }
    public bool HasIpv6 { get; init; }
    public bool HasUsableIpv6 { get; init; }

    public bool IsUp => Status == OperationalStatus.Up;
    public string StatusLabel => Status.ToString();
    public string TypeLabel => InterfaceType.ToString();
    public string Ipv6StatusLabel => HasUsableIpv6
        ? "Usable"
        : !HasIpv6 ? "Unavailable"
        : IsUp ? "No route" : "Adapter down";

    public override string ToString() => Name;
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

    public string ServerLabel => UseDhcp
        ? "Obtain DNS servers automatically (DHCP)."
        : IsCustom ? "Enter your own resolver addresses below."
        : $"IPv4: {Ipv4Label}\nIPv6: {Ipv6Label}";

    public string Ipv4Label => string.IsNullOrWhiteSpace(Ipv4Primary)
        ? "-"
        : string.IsNullOrWhiteSpace(Ipv4Secondary) ? Ipv4Primary : $"{Ipv4Primary}, {Ipv4Secondary}";

    public string Ipv6Label => string.IsNullOrWhiteSpace(Ipv6Primary)
        ? "-"
        : string.IsNullOrWhiteSpace(Ipv6Secondary) ? Ipv6Primary : $"{Ipv6Primary}, {Ipv6Secondary}";

    public override string ToString() => Name;
}
