using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Modules.DnsDesk.Models;
using PowerDesk.Modules.DnsDesk.Services;
using PowerDesk.Modules.DnsDesk.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class DnsDeskTests
{
    private sealed class NullLogger : ILogger
    {
        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    private static readonly IPAddress Global = IPAddress.Parse("2001:db8::10");
    private static readonly IPAddress UniqueLocal = IPAddress.Parse("fd12:3456::1");
    private static readonly IPAddress LinkLocal = IPAddress.Parse("fe80::1");
    private static readonly IPAddress LinkLocalGateway = IPAddress.Parse("fe80::fffe");

    private static DnsAdapter Adapter(bool ipv4 = true, bool ipv6 = true, bool usableIpv6 = true, string name = "Ethernet 2") => new()
    {
        Id = "{ADAPTER}",
        Name = name,
        Status = OperationalStatus.Up,
        Ipv4 = new("192.0.2.53", "192.0.2.53"),
        Ipv6 = new("2001:db8::53", "2001:db8::53"),
        HasIpv4 = ipv4,
        HasIpv6 = ipv6,
        HasUsableIpv6 = usableIpv6,
    };

    private static readonly DnsProfile Cloudflare = new()
    {
        Name = "Cloudflare",
        Ipv4Primary = "1.1.1.1",
        Ipv4Secondary = "1.0.0.1",
        Ipv6Primary = "2606:4700:4700::1111",
        Ipv6Secondary = "2606:4700:4700::1001",
    };

    [Theory]
    [InlineData("2001:db8::10", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("::ffff:192.0.2.1", false)]
    [InlineData("192.0.2.1", false)]
    public void IsUsableIpv6Address_ClassifiesScopes(string text, bool expected)
    {
        Assert.Equal(expected, DnsLogic.IsUsableIpv6Address(IPAddress.Parse(text)));
    }

    [Fact]
    public void HasUsableIpv6_RequiresUpRoutableAddressAndGateway()
    {
        Assert.True(DnsLogic.HasUsableIpv6(OperationalStatus.Up, new[] { LinkLocal, Global }, new[] { LinkLocalGateway }));
        Assert.True(DnsLogic.HasUsableIpv6(OperationalStatus.Up, new[] { UniqueLocal }, new[] { LinkLocalGateway }));
        Assert.False(DnsLogic.HasUsableIpv6(OperationalStatus.Down, new[] { Global }, new[] { LinkLocalGateway }));
        Assert.False(DnsLogic.HasUsableIpv6(OperationalStatus.Up, new[] { LinkLocal }, new[] { LinkLocalGateway }), "link-local only is not routable");
        Assert.False(DnsLogic.HasUsableIpv6(OperationalStatus.Up, new[] { Global }, Array.Empty<IPAddress>()), "no gateway means no route");
        Assert.False(DnsLogic.HasUsableIpv6(OperationalStatus.Up, new[] { Global }, new[] { IPAddress.Parse("192.0.2.1") }), "IPv4 gateway does not count");
    }

    [Fact]
    public void FormatAddresses_FiltersFamilyAndDeduplicates()
    {
        var all = new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4"), Global };
        Assert.Equal("8.8.8.8, 8.8.4.4", DnsLogic.FormatAddresses(all, AddressFamily.InterNetwork));
        Assert.Equal("2001:db8::10", DnsLogic.FormatAddresses(all, AddressFamily.InterNetworkV6));
        Assert.Equal("-", DnsLogic.FormatAddresses(Array.Empty<IPAddress>(), AddressFamily.InterNetwork));
    }

    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData(" 9.9.9.9 ", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("1.1", false)]
    [InlineData("010.0.0.1", false)]
    [InlineData("8.8.8.8:53", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("300.1.1.1", false)]
    [InlineData("2606:4700:4700::1111", false)]
    [InlineData("", false)]
    [InlineData("not an ip", false)]
    public void TryParseAddress_Ipv4(string text, bool expected)
    {
        var ok = DnsLogic.TryParseAddress(text, AddressFamily.InterNetwork, out var address, out var error);
        Assert.Equal(expected, ok);
        if (ok) Assert.Equal(AddressFamily.InterNetwork, address!.AddressFamily);
        else Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("[2001:4860:4860::8888]", true)]
    [InlineData("[2001:4860:4860::8888]:53", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1%12", false)]
    [InlineData("::", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:1.1.1.1", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("", false)]
    public void TryParseAddress_Ipv6(string text, bool expected)
    {
        var ok = DnsLogic.TryParseAddress(text, AddressFamily.InterNetworkV6, out var address, out var error);
        Assert.Equal(expected, ok);
        if (ok) Assert.Equal(AddressFamily.InterNetworkV6, address!.AddressFamily);
        else Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ValidateProfile_AcceptsPresetsAndDhcp()
    {
        Assert.Empty(DnsLogic.ValidateProfile(Cloudflare));
        Assert.Empty(DnsLogic.ValidateProfile(new DnsProfile { Name = "Auto", UseDhcp = true }));
        Assert.Empty(DnsLogic.ValidateProfile(new DnsProfile { Name = "v4 only", Ipv4Primary = "9.9.9.9" }));
        Assert.Empty(DnsLogic.ValidateProfile(new DnsProfile { Name = "v6 only", Ipv6Primary = "2620:fe::fe" }));
    }

    [Fact]
    public void ValidateProfile_ReportsEveryProblem()
    {
        var empty = DnsLogic.ValidateProfile(new DnsProfile { Name = "Custom", IsCustom = true });
        Assert.Contains(empty, e => e.Contains("at least one primary", StringComparison.OrdinalIgnoreCase));

        var orphanSecondary = DnsLogic.ValidateProfile(new DnsProfile { Name = "x", Ipv4Secondary = "1.0.0.1" });
        Assert.Contains(orphanSecondary, e => e.Contains("requires an IPv4 primary", StringComparison.OrdinalIgnoreCase));

        var same = DnsLogic.ValidateProfile(new DnsProfile { Name = "x", Ipv4Primary = "1.1.1.1", Ipv4Secondary = "1.1.1.1" });
        Assert.Contains(same, e => e.Contains("must differ", StringComparison.OrdinalIgnoreCase));

        var bad = DnsLogic.ValidateProfile(new DnsProfile { Name = "x", Ipv4Primary = "1.1.1.1", Ipv6Primary = "garbage" });
        Assert.Contains(bad, e => e.StartsWith("IPv6 primary", StringComparison.Ordinal));
    }

    [Fact]
    public void Normalize_TrimsAndRemovesBrackets()
    {
        var normalized = DnsLogic.Normalize(new DnsProfile
        {
            Name = "Custom",
            IsCustom = true,
            Ipv4Primary = " 1.1.1.1 ",
            Ipv6Primary = "[2606:4700:4700::1111]",
        });
        Assert.Equal("1.1.1.1", normalized.Ipv4Primary);
        Assert.Equal("2606:4700:4700::1111", normalized.Ipv6Primary);
        Assert.Equal(string.Empty, normalized.Ipv4Secondary);
        Assert.True(normalized.IsCustom);
    }

    [Fact]
    public void PlanApply_Dhcp_ResetsEveryStackThatExists()
    {
        var plan = DnsLogic.PlanApply(Adapter(), new DnsProfile { Name = "Auto", UseDhcp = true });
        Assert.Null(plan.Error);
        Assert.Equal(2, plan.Steps.Count);
        Assert.All(plan.Steps, s => Assert.Contains("source=dhcp", s.Args));
        Assert.Equal(new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 }, plan.TargetFamilies);

        var v4Only = DnsLogic.PlanApply(Adapter(ipv6: false, usableIpv6: false), new DnsProfile { Name = "Auto", UseDhcp = true });
        Assert.Single(v4Only.Steps);
        Assert.Equal("ipv4", v4Only.Steps[0].Args[1]);

        var none = DnsLogic.PlanApply(Adapter(ipv4: false, ipv6: false, usableIpv6: false), new DnsProfile { Name = "Auto", UseDhcp = true });
        Assert.NotNull(none.Error);
        Assert.Empty(none.Steps);
    }

    [Fact]
    public void PlanApply_Static_WithUsableIpv6_ConfiguresBothStacksInOrder()
    {
        var plan = DnsLogic.PlanApply(Adapter(), Cloudflare);
        Assert.Null(plan.Error);
        Assert.Equal(4, plan.Steps.Count);
        Assert.Equal(new[] { "interface", "ipv4", "set", "dnsservers", "name=Ethernet 2", "source=static", "address=1.1.1.1", "register=primary", "validate=no" }, plan.Steps[0].Args);
        Assert.Equal(new[] { "interface", "ipv4", "add", "dnsservers", "name=Ethernet 2", "address=1.0.0.1", "index=2", "validate=no" }, plan.Steps[1].Args);
        Assert.Equal("ipv6", plan.Steps[2].Args[1]);
        Assert.Contains("address=2606:4700:4700::1111", plan.Steps[2].Args);
        Assert.Contains("index=2", plan.Steps[3].Args);
        Assert.Equal(new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 }, plan.TargetFamilies);
        Assert.Empty(plan.Notes);
    }

    [Fact]
    public void PlanApply_AdapterNameIsASingleArgumentEvenWithSpacesQuotesAndUnicode()
    {
        const string name = "Wi-Fi \"Büro\" 2";
        var plan = DnsLogic.PlanApply(Adapter(name: name), Cloudflare);
        Assert.All(plan.Steps, s => Assert.Contains($"name={name}", s.Args));
        Assert.All(plan.Steps, s => Assert.Equal(1, s.Args.Count(a => a.StartsWith("name=", StringComparison.Ordinal))));
    }

    [Fact]
    public void PlanApply_SkipsIpv6WhenAdapterHasNoUsableRoute()
    {
        var plan = DnsLogic.PlanApply(Adapter(usableIpv6: false), Cloudflare);
        Assert.Null(plan.Error);
        Assert.Equal(2, plan.Steps.Count);
        Assert.All(plan.Steps, s => Assert.Equal("ipv4", s.Args[1]));
        Assert.Equal(AddressFamily.InterNetwork, Assert.Single(plan.TargetFamilies));
        Assert.Contains(plan.Notes, n => n.Contains("no usable IPv6 route", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlanApply_NotesWhenProfileLacksAStack()
    {
        var v4Only = new DnsProfile { Name = "v4", Ipv4Primary = "9.9.9.9" };
        var plan = DnsLogic.PlanApply(Adapter(), v4Only);
        Assert.Single(plan.Steps);
        Assert.Contains(plan.Notes, n => n.Contains("profile has no IPv6 DNS", StringComparison.OrdinalIgnoreCase));

        var noIpv4Adapter = Adapter(ipv4: false);
        var failed = DnsLogic.PlanApply(noIpv4Adapter, v4Only);
        Assert.NotNull(failed.Error);
        Assert.Empty(failed.Steps);
    }

    [Fact]
    public void DescribeSuccess_MentionsStacksAndNotes()
    {
        var plan = DnsLogic.PlanApply(Adapter(usableIpv6: false), Cloudflare);
        var text = DnsLogic.DescribeSuccess(plan);
        Assert.Contains("Cloudflare", text);
        Assert.Contains("Ethernet 2", text);
        Assert.Contains("IPv4", text);
        Assert.Contains("IPv6 skipped", text);

        var dhcp = new DnsProfile { Name = "Auto", UseDhcp = true };
        var dhcpText = DnsLogic.DescribeSuccess(DnsLogic.PlanApply(Adapter(), dhcp));
        Assert.Contains("automatic", dhcpText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectAfterRefresh_PicksFirstInitiallyButNeverSubstitutesALostAdapter()
    {
        var a = new DnsAdapter { Id = "{A}", Name = "A" };
        var b = new DnsAdapter { Id = "{B}", Name = "B" };
        var list = new List<DnsAdapter> { a, b };
        Assert.Same(b, DnsLogic.SelectAfterRefresh(list, "{b}"));
        Assert.Null(DnsLogic.SelectAfterRefresh(list, "{missing}"));
        Assert.Same(a, DnsLogic.SelectAfterRefresh(list, null));
        Assert.Null(DnsLogic.SelectAfterRefresh(new List<DnsAdapter>(), "{A}"));
    }

    [Fact]
    public void CurrentDns_HidesUnusedIpv6ButShowsAManualOverrideWithoutARoute()
    {
        var adapter = Adapter(usableIpv6: false);
        Assert.Contains("2001:db8::53 (manual)", adapter.CurrentIpv6);
        var automatic = adapter with { Ipv6 = new("-", "") };
        Assert.Null(automatic.CurrentIpv6);
        var ipv6Only = automatic with { HasIpv4 = false };
        Assert.Null(ipv6Only.CurrentIpv4);
        Assert.Contains("no servers yet", ipv6Only.CurrentIpv6);
    }

    [Fact]
    public async Task Picker_ShowsConnectedAdaptersIncludingVpnsAndPrefersAGateway()
    {
        var wifi = Adapter(name: "Wi-Fi") with { InterfaceType = NetworkInterfaceType.Wireless80211, HasGateway = true };
        var vpn = Adapter(name: "Company VPN") with { Id = "vpn", InterfaceType = NetworkInterfaceType.Ppp };
        var tunnel = Adapter(ipv4: false, name: "Office") with { Id = "office", InterfaceType = NetworkInterfaceType.Tunnel };
        var cable = Adapter(name: "Ethernet") with { Id = "cable", Status = OperationalStatus.Down, HasGateway = true };
        var loopback = Adapter() with { Id = "loop", InterfaceType = NetworkInterfaceType.Loopback };
        var filter = Adapter(ipv4: false, ipv6: false, usableIpv6: false) with { Id = "filter" };
        var f = new Fixture { Live = [filter, cable, loopback, tunnel, vpn, wifi] };

        var vm = await f.OpenAsync();
        Assert.Equal([wifi, vpn, tunnel], vm.Adapters);
        Assert.Same(wifi, vm.SelectedAdapter);
        Assert.True(vm.CanShowAllAdapters);
        vm.SelectedAdapter = vpn;
        vm.ShowAllAdapters = true;
        Assert.Equal([wifi, vpn, tunnel, cable], vm.Adapters);
        Assert.Same(vpn, vm.SelectedAdapter);
        Assert.Equal(1, f.Reads);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Picker_DisconnectionOrFilteringNeverMovesADraftToAnotherAdapter()
    {
        var vpn = Adapter(name: "VPN");
        var other = Adapter() with { Id = "other" };
        var f = new Fixture { Live = [vpn, other] };
        var vm = await f.OpenAsync();
        vm.SelectedAdapter = vpn;
        vm.SelectedProfile = vm.Profiles.Single(p => p.IsCustom);
        vm.CustomIpv4Primary = "192.0.2.9";
        var disconnected = vpn with { Status = OperationalStatus.Down, HasUsableIpv6 = false };
        f.Live = [disconnected, other];
        await vm.RefreshAsync();
        Assert.Same(other, Assert.Single(vm.Adapters));
        Assert.Null(vm.SelectedAdapter);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        vm.ShowAllAdapters = true;
        Assert.Same(disconnected, vm.SelectedAdapter);
        vm.ShowAllAdapters = false;
        Assert.Null(vm.SelectedAdapter);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        f.Live = [vpn, other];
        await vm.RefreshAsync();
        Assert.Same(vpn, vm.SelectedAdapter);
        Assert.Equal("192.0.2.9", vm.CustomIpv4Primary);
    }

    [Fact]
    public async Task Picker_RevealsDisconnectedAdaptersWithoutRescanning()
    {
        var f = new Fixture { Current = Adapter() with { Status = OperationalStatus.Down, HasUsableIpv6 = false } };
        var vm = await f.OpenAsync();
        Assert.Empty(vm.Adapters);
        Assert.Contains("Show all adapters", vm.EmptyMessage);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        vm.ShowAllAdapters = true;
        Assert.Same(f.Current, vm.SelectedAdapter);
        Assert.Equal(1, f.Reads);
        vm.ShowAllAdapters = false;
        f.Live = [];
        await vm.RefreshAsync();
        Assert.False(vm.CanShowAllAdapters);
        Assert.Contains("No network adapters", vm.EmptyMessage);
    }

    [Fact]
    public async Task Picker_HiddenAdaptersStillCountWhenCheckingTheTargetName()
    {
        var current = Adapter();
        var duplicate = current with { Id = "other", Status = OperationalStatus.Down };
        var f = new Fixture { Live = [current, duplicate] };
        var vm = await f.OpenAsync();
        Assert.Same(current, Assert.Single(vm.Adapters));
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Empty(f.Calls);
        Assert.Contains("identity", vm.Warning);
    }

    [Fact]
    public async Task Preview_OnlyShowsTheFinalServersThatWillChange()
    {
        var f = new Fixture { Current = Adapter(usableIpv6: false) };
        var vm = await f.OpenAsync();
        Assert.Equal("IPv4   1.1.1.1, 1.0.0.1", vm.ProposedDns);
        f.Current = f.Current with { Ipv4 = new("192.0.2.53", "") };
        await vm.RefreshAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.UseDhcp);
        Assert.Contains("IPv6", vm.ProposedDns);
        Assert.DoesNotContain("IPv4", vm.ProposedDns);
        f.Current = f.Current with { Ipv6 = new("-", "") };
        await vm.RefreshAsync();
        Assert.Null(vm.ProposedDns);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Custom_IgnoresHiddenFieldsAndRestoresThemOnReturn()
    {
        var dual = Adapter();
        var ipv4 = Adapter(usableIpv6: false, name: "Wi-Fi") with { Id = "other" };
        var f = new Fixture { Live = [dual, ipv4], Confirmed = false };
        var vm = await f.OpenAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.IsCustom);
        vm.CustomIpv4Primary = "192.0.2.2";
        vm.CustomIpv6Primary = "incomplete";
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        vm.SelectedAdapter = ipv4;
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Prompts);
        Assert.DoesNotContain("incomplete", prompt);
        Assert.Contains("no usable IPv6 route", prompt);
        vm.SelectedAdapter = dual;
        Assert.Equal("incomplete", vm.CustomIpv6Primary);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
    }

    [Fact]
    public async Task ViewModel_PreviewsNormalizedCustomAddressesAndSwitchesBackToPresets()
    {
        var f = new Fixture { Current = Adapter(), Confirmed = false };
        var vm = await f.OpenAsync();
        Assert.False(vm.IsCustomProfile);

        vm.SelectedProfile = vm.Profiles.Single(p => p.IsCustom);
        vm.CustomIpv4Primary = " 9.9.9.9 ";
        vm.CustomIpv6Primary = "[2620:fe::fe]";
        Assert.True(vm.IsCustomProfile);

        Assert.Null(vm.PreviewNotice);
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Prompts);
        Assert.Contains("After · 9.9.9.9 (manual)", prompt);
        Assert.Contains("After · 2620:fe::fe (manual)", prompt);

        vm.SelectedProfile = vm.Profiles.First(p => p.Name == "Google");
        Assert.Contains("8.8.8.8, 8.8.4.4", vm.ProposedDns);
    }

    [Fact]
    public void ViewModel_ApplyIsDisabledWithoutAnAdapter()
    {
        var vm = new DnsDeskViewModel(new NullLogger(), new StatusService(), new RecentActionsService(), new PermissionService(), new ConfirmationService());
        Assert.Null(vm.SelectedAdapter);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        Assert.True(vm.FlushDnsCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("192.0.2.51 192.0.2.52", false, "192.0.2.51, 192.0.2.52")]
    [InlineData(" 2001:0db8::2, 2001:db8::1", true, "2001:db8::2, 2001:db8::1")]
    [InlineData("  ", false, "")]
    [InlineData("192.0.2.53", true, null)]
    [InlineData("not DNS", false, null)]
    [InlineData(",", true, null)]
    [InlineData(null, true, null)]
    public void ParseManualServers_DistinguishesAutomaticFromUnreadable(string? text, bool ipv6, string? expected)
    {
        var family = ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        Assert.Equal(expected, DnsLogic.ParseManualServers(text, family));
        Assert.Null(DnsLogic.ParseManualServers(123, family));
    }

    private static DnsServers Manual(string addresses) => new(addresses, addresses);

    private sealed class Fixture : IConfirmationService
    {
        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly List<string[]> Calls = [];
        public readonly List<string> Prompts = [];
        public IReadOnlyList<DnsAdapter> Live = [Adapter(ipv6: false, usableIpv6: false)];
        public DnsAdapter Current { get => Live.Single(); set => Live = [value]; }
        public int Reads;
        public bool Confirmed = true;
        public bool FailRead;
        public Action? DuringPrompt;
        public Action<int>? OnCommand;
        public (int Code, string Output, string Error) Exit = (0, "OK", "");
        public Task WaitForExit = Task.CompletedTask;
        public TimeSpan? Timeout;

        public bool Confirm(string message, string title, string action, bool destructive = false)
        {
            Prompts.Add(message);
            DuringPrompt?.Invoke();
            return Confirmed;
        }

        public async Task<DnsDeskViewModel> OpenAsync(bool admin = true)
        {
            var log = new NullLogger();
            var service = new DnsService(log, () =>
            {
                Reads++;
                return FailRead ? throw new IOException("Read failed") : Live;
            }, async (file, args, token) =>
            {
                Calls.Add(args);
                OnCommand?.Invoke(Calls.Count);
                await WaitForExit.WaitAsync(token);
                return Exit;
            }, Timeout);
            var vm = new DnsDeskViewModel(log, Status, Recent, new PermissionService(), this, service, admin);
            await vm.InitializeAsync();
            vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Cloudflare");
            return vm;
        }
    }

    [Fact]
    public async Task Apply_ZeroExitWithUnchangedDns_DoesNotReportSuccess()
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        await vm.ApplyProfileCommand.ExecuteAsync(null);

        Assert.Single(f.Calls);
        Assert.Equal(3, f.Reads);
        Assert.Empty(f.Recent.Items);
        Assert.Equal(StatusKind.Error, f.Status.Kind);
        Assert.Contains("IPv4", f.Status.Message);
        Assert.Contains("192.0.2.53", vm.Warning);
        Assert.Equal(f.Current, vm.SelectedAdapter);
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Apply_CancelShowsExactPreviewWithoutRunningAnyCommands()
    {
        var f = new Fixture { Current = Adapter(usableIpv6: false, name: "Wi-Fi Büro"), Confirmed = false };
        var vm = await f.OpenAsync();
        Assert.Contains("192.0.2.53", vm.SelectedAdapter?.CurrentIpv4);
        Assert.Contains("2001:db8::53", vm.SelectedAdapter?.CurrentIpv6);
        Assert.Contains("1.1.1.1, 1.0.0.1", vm.ProposedDns);
        Assert.DoesNotContain("IPv6", vm.ProposedDns);

        await vm.ApplyProfileCommand.ExecuteAsync(null);
        var message = Assert.Single(f.Prompts);
        Assert.Contains("Wi-Fi Büro", message);
        Assert.Contains("Cloudflare", message);
        Assert.Contains("IPv4 now · 192.0.2.53 (manual)\nAfter · 1.1.1.1, 1.0.0.1 (manual)", message);
        Assert.Contains("IPv6 now · 2001:db8::53 (manual)\nIPv6 skipped because the adapter has no usable IPv6 route", message);
        Assert.DoesNotContain(Cloudflare.Ipv6Primary, message);
        Assert.Empty(f.Calls);
        Assert.Equal(1, f.Reads);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Apply_UnelevatedCanReviewButCannotWrite()
    {
        var f = new Fixture();
        var vm = await f.OpenAsync(admin: false);
        Assert.Contains("1.1.1.1", vm.ProposedDns);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Empty(f.Prompts);
        Assert.Empty(f.Calls);
        Assert.Empty(f.Recent.Items);
    }

    [Fact]
    public async Task Custom_ValidationAndCanonicalPreviewTrackEveryEdit()
    {
        var f = new Fixture { Current = Adapter() };
        var vm = await f.OpenAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.IsCustom);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        vm.CustomIpv4Secondary = "9.9.9.9";
        Assert.Contains("requires", vm.PreviewNotice);
        vm.CustomIpv4Primary = "1.1.1.1";
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));
        vm.CustomIpv6Primary = "[2001:0db8::10]";
        vm.CustomIpv6Secondary = "2001:db8::10";
        Assert.Contains("must differ", vm.PreviewNotice);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Empty(f.Prompts);
        Assert.Empty(f.Calls);

        vm.CustomIpv4Primary = vm.CustomIpv4Secondary = vm.CustomIpv6Secondary = "";
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));
        f.OnCommand = _ => f.Current = f.Current with { Ipv6 = Manual("2001:db8::10") };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Prompts);
        Assert.Contains("IPv4 skipped", prompt);
        Assert.Contains("2001:db8::10", prompt);
        Assert.Contains("address=2001:db8::10", Assert.Single(f.Calls));
        Assert.Single(f.Recent.Items);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_VerifiesEachFamilyAndDoesNotRepeatMatchingSettings(bool dualStack)
    {
        var f = new Fixture { Current = Adapter(ipv6: dualStack, usableIpv6: dualStack) };
        var vm = await f.OpenAsync();
        f.OnCommand = count => f.Current = count switch
        {
            1 => f.Current with { Ipv4 = Manual("1.1.1.1") },
            2 => f.Current with { Ipv4 = Manual("1.1.1.1, 1.0.0.1") },
            3 => f.Current with { Ipv6 = Manual("2606:4700:4700::1111") },
            4 => f.Current with { Ipv6 = Manual("2606:4700:4700::1111, 2606:4700:4700::1001") },
            _ => throw new InvalidOperationException(),
        };

        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(dualStack ? 4 : 2, f.Calls.Count);
        Assert.Equal(f.Calls.Count + 2, f.Reads);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.Contains("Cloudflare", Assert.Single(f.Recent.Items).Description);
        Assert.Equal(f.Current, vm.SelectedAdapter);
        Assert.Null(vm.Warning);
        Assert.Contains("already matches", vm.PreviewNotice, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Single(f.Prompts);
        Assert.Single(f.Recent.Items);
    }

    [Fact]
    public async Task Dhcp_ClearsBothOverridesEvenWithoutIpv6RouteAndWithSameActiveResolvers()
    {
        var f = new Fixture { Current = Adapter(usableIpv6: false) };
        var vm = await f.OpenAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.UseDhcp);
        Assert.Contains("IPv4 and IPv6", vm.ProposedDns);
        f.OnCommand = count => f.Current = count == 1
            ? f.Current with { Ipv4 = new("192.0.2.53", "") }
            : f.Current with { Ipv6 = new("-", "") };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Calls.Count);
        Assert.All(f.Calls, c => Assert.Contains("source=dhcp", c));
        Assert.Contains("192.0.2.53 (automatic)", vm.SelectedAdapter?.CurrentIpv4);
        Assert.Null(vm.SelectedAdapter?.CurrentIpv6);
        Assert.Equal(new DnsServers("-", ""), vm.SelectedAdapter?.Ipv6);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.Single(f.Recent.Items);
    }

    [Theory]
    [InlineData("192.0.2.53")]
    [InlineData(null)]
    public async Task Dhcp_ChangedActiveListCannotProveAutomaticAssignment(string? manual)
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.UseDhcp);
        f.OnCommand = _ => f.Current = f.Current with { Ipv4 = new("-", manual) };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Single(f.Calls);
        Assert.Empty(f.Recent.Items);
        Assert.Contains("Expected automatic DNS", vm.Warning);
        Assert.Equal(manual is not null, vm.ApplyProfileCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("1.0.0.1, 1.1.1.1", "1.1.1.1, 1.0.0.1")]
    [InlineData("1.1.1.1, 1.0.0.1, 192.0.2.53", "1.1.1.1, 1.0.0.1")]
    [InlineData("1.1.1.1, 1.0.0.1", "")]
    [InlineData("1.1.1.1, 1.0.0.1", "1.1.1.1")]
    public async Task Apply_RequiresOrderedExactActiveAndManualServers(string active, string manual)
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        f.OnCommand = count => f.Current = f.Current with
        {
            Ipv4 = count == 1 ? Manual("1.1.1.1") : new(active, manual),
        };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Calls.Count);
        Assert.Contains("Could not verify IPv4", vm.Warning);
        Assert.Empty(f.Recent.Items);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("replaced")]
    [InlineData("renamed")]
    [InlineData("ambiguous")]
    [InlineData("dns")]
    [InlineData("mode")]
    [InlineData("route")]
    [InlineData("down")]
    [InlineData("capabilities")]
    public async Task Apply_ChangedDuringConfirmation_BlocksAllWritesAndRefreshes(string change)
    {
        var before = Adapter();
        var f = new Fixture { Current = before };
        var vm = await f.OpenAsync();
        f.DuringPrompt = () => f.Live = change switch
        {
            "missing" => [],
            "replaced" => [before with { Id = "{OTHER}" }],
            "renamed" => [before with { Name = "New name" }],
            "ambiguous" => [before, before with { Id = "{OTHER}", Name = before.Name.ToUpperInvariant() }],
            "dns" => [before with { Ipv6 = Manual("2001:db8::2") }],
            "mode" => [before with { Ipv4 = new(before.Ipv4.Active, "") }],
            "route" => [before with { HasUsableIpv6 = false }],
            "down" => [before with { Status = OperationalStatus.Down }],
            "capabilities" => [before with { HasIpv4 = false }],
            _ => throw new InvalidOperationException(),
        };

        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Single(f.Prompts);
        Assert.Empty(f.Calls);
        Assert.Equal(2, f.Reads);
        Assert.Equal(f.Live.Where(a => a.IsUp), vm.Adapters);
        Assert.Contains("No commands were run", vm.Warning);
        Assert.Empty(f.Recent.Items);
        if (change is "replaced" or "missing" or "down")
        {
            Assert.Null(vm.SelectedAdapter);
            Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        }
    }

    [Fact]
    public async Task Apply_SelectionChangedWhileConfirming_RequiresANewReview()
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        f.DuringPrompt = () => vm.SelectedProfile = vm.Profiles.First(p => p.UseDhcp);
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Contains("Cloudflare", Assert.Single(f.Prompts));
        Assert.True(vm.SelectedProfile?.UseDhcp);
        Assert.Contains("network's DNS servers for IPv4", vm.ProposedDns);
        Assert.Empty(f.Calls);
        Assert.Empty(f.Recent.Items);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
    }

    [Fact]
    public async Task Apply_AdapterReplacedAfterFirstCommand_StopsBeforeSecondary()
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        f.OnCommand = _ => f.Current = f.Current with { Id = "{OTHER}", Ipv4 = Manual("1.1.1.1") };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Single(f.Calls);
        Assert.Contains("identity", vm.Warning);
        Assert.Contains("may have changed", vm.Warning);
        Assert.Empty(f.Recent.Items);
        Assert.Null(vm.SelectedAdapter);
        Assert.Equal(f.Current, Assert.Single(vm.Adapters));
    }

    [Fact]
    public async Task Apply_PreviouslyVerifiedFamilyDrifts_StopsAndShowsLatestValues()
    {
        var f = new Fixture { Current = Adapter() };
        var vm = await f.OpenAsync();
        f.OnCommand = count => f.Current = count switch
        {
            1 => f.Current with { Ipv4 = Manual("1.1.1.1") },
            2 => f.Current with { Ipv4 = Manual("1.1.1.1, 1.0.0.1") },
            _ => f.Current with { Ipv4 = Manual("192.0.2.99"), Ipv6 = Manual(Cloudflare.Ipv6Primary) },
        };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(3, f.Calls.Count);
        Assert.Contains("192.0.2.99", vm.SelectedAdapter?.CurrentIpv4);
        Assert.Contains("IPv4", vm.Warning);
        Assert.Empty(f.Recent.Items);
    }

    [Theory]
    [InlineData(1, "Access denied")]
    [InlineData(-2, "netsh.exe did not finish within 15 seconds.")]
    [InlineData(-1, "Could not start netsh.exe.")]
    [InlineData(null, "Process unavailable")]
    public async Task Apply_PartialFailure_RereadsStopsAndAllowsRetry(int? code, string error)
    {
        var f = new Fixture { Current = Adapter() };
        var vm = await f.OpenAsync();
        f.OnCommand = count =>
        {
            if (count == 1) f.Current = f.Current with { Ipv4 = Manual("1.1.1.1") };
            else if (code is null) throw new IOException(error);
            else f.Exit = (code.Value, "extra output", error);
        };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Calls.Count);
        Assert.Equal(4, f.Reads);
        Assert.Equal(StatusKind.Error, f.Status.Kind);
        Assert.Contains("IPv4 secondary", vm.Warning);
        Assert.Contains(error, vm.Warning);
        Assert.Equal("1.1.1.1", vm.SelectedAdapter?.Ipv4.Active);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.IsBusy);

        vm.SelectedProfile = vm.Profiles.Single(p => p.UseDhcp);
        f.Exit = (0, "", "");
        f.OnCommand = count => f.Current = count == 3
            ? f.Current with { Ipv4 = new("192.0.2.53", "") }
            : f.Current with { Ipv6 = new("2001:db8::53", "") };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Null(vm.Warning);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.Single(f.Recent.Items);
        Assert.Equal(2, f.Prompts.Count);
    }

    [Fact]
    public async Task Apply_DeadlineCancelsStalledRunnerAndReadsBackTheAttempt()
    {
        var f = new Fixture
        {
            Timeout = TimeSpan.FromMilliseconds(50),
            WaitForExit = new TaskCompletionSource().Task,
        };
        var vm = await f.OpenAsync();
        f.OnCommand = _ => f.Current = f.Current with { Ipv4 = Manual("1.1.1.1") };
        await vm.ApplyProfileCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(f.Calls);
        Assert.Equal(3, f.Reads);
        Assert.Contains("timed out", vm.Warning);
        Assert.Equal("1.1.1.1", vm.SelectedAdapter?.Ipv4.Active);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Apply_TimeoutDespiteMatchingReadback_ShowsChangeWithoutClaimingSuccess()
    {
        var f = new Fixture { Exit = (-2, "", "Timed out") };
        var vm = await f.OpenAsync();
        vm.SelectedProfile = vm.Profiles.Single(p => p.UseDhcp);
        f.OnCommand = _ => f.Current = f.Current with { Ipv4 = new("192.0.2.53", "") };
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Contains("Timed out", vm.Warning);
        Assert.Contains("(automatic)", vm.SelectedAdapter?.CurrentIpv4);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Apply_ReaderFails_InvalidatesStalePreviewUntilRefresh(bool before, bool processFailed)
    {
        var f = new Fixture();
        var vm = await f.OpenAsync();
        f.FailRead = before;
        if (processFailed) f.Exit = (1, "Write denied", "");
        f.OnCommand = _ => f.FailRead = true;
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        Assert.Equal(before ? 0 : 1, f.Calls.Count);
        Assert.Contains("Could not read DNS", vm.Warning);
        if (processFailed) Assert.Contains("Write denied", vm.Warning);
        Assert.False(vm.HasScan);
        Assert.Null(vm.SelectedAdapter);
        Assert.Null(vm.ProposedDns);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        Assert.Empty(f.Recent.Items);

        await vm.RefreshAsync();
        Assert.NotNull(vm.Warning);
        f.FailRead = false;
        await vm.RefreshAsync();
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));
        Assert.True(vm.HasScan);
        Assert.Null(vm.Warning);
    }

    [Fact]
    public async Task Refresh_FailureOrMissingAdapterNeverRetargetsTheDraft()
    {
        var first = Adapter(name: "Other") with { Id = "{OTHER}" };
        var second = Adapter();
        var f = new Fixture { Live = [first, second] };
        var vm = await f.OpenAsync();
        vm.SelectedAdapter = second;
        vm.SelectedProfile = vm.Profiles.Single(p => p.IsCustom);
        vm.CustomIpv4Primary = "9.9.9.9";
        f.FailRead = true;
        await vm.RefreshAsync();
        Assert.Null(vm.SelectedAdapter);
        f.FailRead = false;
        await vm.RefreshAsync();
        Assert.Equal(second, vm.SelectedAdapter);
        f.Live = [first];
        await vm.RefreshAsync();
        await vm.RefreshAsync();
        Assert.Null(vm.SelectedAdapter);
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
        Assert.Equal("9.9.9.9", vm.CustomIpv4Primary);
    }

    [Fact]
    public async Task Apply_BlocksRefreshAndFlushUntilReadback()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new Fixture { WaitForExit = release.Task, OnCommand = _ => started.SetResult() };
        var vm = await f.OpenAsync();
        var apply = vm.ApplyProfileCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.True(vm.IsBusy);
            Assert.False(vm.ApplyProfileCommand.CanExecute(null));
            Assert.False(vm.FlushDnsCommand.CanExecute(null));
            Assert.False(vm.RefreshCommand.CanExecute(null));
            await vm.RefreshAsync();
            await vm.FlushDnsCommand.ExecuteAsync(null);
            Assert.Single(f.Calls);
            Assert.Equal(2, f.Reads);
        }
        finally { release.SetResult(); }
        await apply;
        Assert.Equal(3, f.Reads);
        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }
}
