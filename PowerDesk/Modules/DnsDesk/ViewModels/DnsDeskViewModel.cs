using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Modules.DnsDesk.Models;
using PowerDesk.Modules.DnsDesk.Services;

namespace PowerDesk.Modules.DnsDesk.ViewModels;

public sealed partial class DnsDeskViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly DnsService _dns;
    private DnsApplyPlan? _plan;
    private string? _lastAdapterId;

    public ObservableCollection<DnsAdapter> Adapters { get; } = new();
    public ObservableCollection<DnsProfile> Profiles { get; } = new()
    {
        new DnsProfile { Name = "Automatic (DHCP)", UseDhcp = true },
        new DnsProfile
        {
            Name = "Cloudflare",
            Ipv4Primary = "1.1.1.1",
            Ipv4Secondary = "1.0.0.1",
            Ipv6Primary = "2606:4700:4700::1111",
            Ipv6Secondary = "2606:4700:4700::1001",
        },
        new DnsProfile
        {
            Name = "Google",
            Ipv4Primary = "8.8.8.8",
            Ipv4Secondary = "8.8.4.4",
            Ipv6Primary = "2001:4860:4860::8888",
            Ipv6Secondary = "2001:4860:4860::8844",
        },
        new DnsProfile
        {
            Name = "Quad9",
            Ipv4Primary = "9.9.9.9",
            Ipv4Secondary = "149.112.112.112",
            Ipv6Primary = "2620:fe::fe",
            Ipv6Secondary = "2620:fe::9",
        },
        new DnsProfile
        {
            Name = "OpenDNS",
            Ipv4Primary = "208.67.222.222",
            Ipv4Secondary = "208.67.220.220",
            Ipv6Primary = "2620:119:35::35",
            Ipv6Secondary = "2620:119:53::53",
        },
        new DnsProfile { Name = "Custom", IsCustom = true },
    };

    [ObservableProperty]
    private DnsAdapter? _selectedAdapter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomProfile))]
    private DnsProfile? _selectedProfile;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(FlushDnsCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private DateTime? _lastRefresh;

    [ObservableProperty] private string? _warning;

    [ObservableProperty] private string _customIpv4Primary = string.Empty;
    [ObservableProperty] private string _customIpv4Secondary = string.Empty;
    [ObservableProperty] private string _customIpv6Primary = string.Empty;
    [ObservableProperty] private string _customIpv6Secondary = string.Empty;

    public bool IsAdmin { get; }
    public bool IsCustomProfile => SelectedProfile?.IsCustom == true;
    public int AdapterCount => Adapters.Count;
    public int OnlineCount => Adapters.Count(a => a.IsUp);
    public bool HasAdapters => Adapters.Count > 0;
    public string EmptyMessage => LastRefresh is null ? "Adapter information unavailable" : "No network adapters found";
    public string? Ipv4Preview => _plan?.Ipv4Preview;
    public string? Ipv6Preview => _plan?.Ipv6Preview;
    public string? PreviewNotice => _plan?.Error;

    public DnsDeskViewModel(
        ILogger log,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm)
        : this(log, status, recent, permissions, confirm, new DnsService(log), permissions.IsAdministrator)
    {
    }

    internal DnsDeskViewModel(ILogger log, StatusService status, RecentActionsService recent,
        PermissionService permissions, IConfirmationService confirm, DnsService dns, bool isAdmin)
    {
        _log = log;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        _dns = dns;
        IsAdmin = isAdmin;
        SelectedProfile = Profiles.FirstOrDefault();
    }

    /// <summary>First adapter scan at startup: fills the grid without claiming the shared status bar.</summary>
    public Task InitializeAsync() => RefreshCoreAsync(announce: false);

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public Task RefreshAsync() => RefreshCoreAsync(announce: true);

    private async Task RefreshCoreAsync(bool announce)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var adapters = await Task.Run(_dns.GetAdapters);
            ApplyAdapters(adapters);
            Warning = null;
            if (announce)
                _status.Set($"DnsDesk found {adapters.Count} adapter(s), {adapters.Count(a => a.IsUp)} online.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("DnsDesk refresh", ex);
            ApplyAdapters(null);
            Warning = $"Could not load DNS settings. {ex.Message} Refresh to try again.";
            _status.Set(Warning, StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyAdapters(IReadOnlyList<DnsAdapter>? adapters)
    {
        SelectedAdapter = null;
        Adapters.Clear();
        if (adapters is not null)
        {
            foreach (var adapter in adapters) Adapters.Add(adapter);
            SelectedAdapter = DnsLogic.SelectAfterRefresh(adapters, _lastAdapterId);
        }
        LastRefresh = adapters is null ? null : DateTime.Now;
        OnPropertyChanged(nameof(AdapterCount));
        OnPropertyChanged(nameof(OnlineCount));
        OnPropertyChanged(nameof(HasAdapters));
    }

    partial void OnSelectedAdapterChanged(DnsAdapter? value)
    {
        // Keep the target across a failed scan or a temporary disconnect.
        if (value is not null) _lastAdapterId = value.Id;
        UpdatePreview();
    }

    partial void OnSelectedProfileChanged(DnsProfile? value) => UpdatePreview();
    partial void OnCustomIpv4PrimaryChanged(string value) => UpdatePreview();
    partial void OnCustomIpv4SecondaryChanged(string value) => UpdatePreview();
    partial void OnCustomIpv6PrimaryChanged(string value) => UpdatePreview();
    partial void OnCustomIpv6SecondaryChanged(string value) => UpdatePreview();

    private void UpdatePreview()
    {
        _plan = SelectedAdapter is null || SelectedProfile is null
            ? null : DnsLogic.PlanApply(SelectedAdapter, BuildEffectiveProfile());
        OnPropertyChanged(nameof(Ipv4Preview));
        OnPropertyChanged(nameof(Ipv6Preview));
        OnPropertyChanged(nameof(PreviewNotice));
        ApplyProfileCommand.NotifyCanExecuteChanged();
    }

    private bool CanApplyProfile() => !IsBusy && IsAdmin && _plan is { Error: null };

    [RelayCommand(CanExecute = nameof(CanApplyProfile))]
    private async Task ApplyProfileAsync()
    {
        if (IsBusy) return;
        if (!IsAdmin)
        {
            _status.Set("Administrator privileges are required to change DNS settings.", StatusKind.Warning);
            return;
        }

        var plan = _plan;
        if (plan is null || plan.Error is not null)
        {
            _status.Set(plan?.Error ?? "Select an adapter and a DNS profile first.", StatusKind.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            if (!_confirm.Confirm(plan.Confirmation, "Apply DNS profile", destructive: true))
            {
                _status.Set("DNS change cancelled.");
                return;
            }
            if (_plan != plan)
            {
                _status.Set("The selection changed. Review the DNS settings again.", StatusKind.Warning);
                return;
            }

            var result = await _dns.ApplyProfileAsync(plan);
            ApplyAdapters(result.Adapters);
            Warning = result.Success ? null : result.Message;
            _status.Set(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            if (result.Success) _recent.Add("DnsDesk", result.Message);
        }
        catch (Exception ex)
        {
            _log.Error("Apply DNS profile", ex);
            ApplyAdapters(null);
            Warning = $"DNS profile change failed. {ex.Message} Refresh to check the adapter.";
            _status.Set(Warning, StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanFlushDns() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanFlushDns))]
    private async Task FlushDnsAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await _dns.FlushDnsAsync();
            _status.Set(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
            if (result.Success) _recent.Add("DnsDesk", "Flushed DNS resolver cache.");
        }
        catch (Exception ex)
        {
            _log.Error("Flush DNS", ex);
            _status.Set($"DNS flush failed: {ex.Message}", StatusKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RelaunchAsAdmin() => _permissions.RequestElevation(_status);

    /// <summary>
    /// The profile that will actually be applied: the selected preset, or a normalized copy of the
    /// custom addresses typed into the view.
    /// </summary>
    internal DnsProfile BuildEffectiveProfile()
    {
        var selected = SelectedProfile ?? Profiles[0];
        if (!selected.IsCustom) return DnsLogic.Normalize(selected);
        return DnsLogic.Normalize(new DnsProfile
        {
            Name = "Custom",
            IsCustom = true,
            Ipv4Primary = CustomIpv4Primary,
            Ipv4Secondary = CustomIpv4Secondary,
            Ipv6Primary = CustomIpv6Primary,
            Ipv6Secondary = CustomIpv6Secondary,
        });
    }
}
