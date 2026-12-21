using System.Drawing;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.ColorPicker.Services;
using PowerDesk.Modules.ColorPicker.ViewModels;
using ScreenPickSession = PowerDesk.Modules.ColorPicker.ViewModels.ColorPickerViewModel.ScreenPickSession;

namespace PowerDesk.Tests.Modules;

public sealed class ColorPickerWorkflowTests : IScreenPixelReader, ILogger
{
    private readonly StatusService _status = new();
    private readonly List<Point> _reads = [];
    private Point? _cursor = new(-1601, -27);
    private int _colorRef = 0x00563412;
    private bool _throwOnRead;
    private int _clicks;
    private int _finished;
    private int _hidden;
    private readonly TaskCompletionSource _cleared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    Point? IScreenPixelReader.CursorPosition() => _cursor;
    Point IScreenPixelReader.ClickPosition()
    {
        _clicks++;
        return _cursor!.Value;
    }

    int IScreenPixelReader.ReadColorRef(int x, int y)
    {
        _reads.Add(new Point(x, y));
        if (_throwOnRead) throw new InvalidOperationException("Read failed");
        return _colorRef;
    }

    string ILogger.LogFilePath => string.Empty;
    void ILogger.Info(string message) { }
    void ILogger.Warn(string message) { }
    void ILogger.Error(string message, Exception? ex) { }

    private ScreenPickSession Start(ColorPickerViewModel vm) => new(vm, () =>
    {
        _hidden++;
        return _cleared.Task;
    }, () => _finished++);

    [Theory]
    [InlineData(0x00000000u, 0, 0)]
    [InlineData(0xffff0001u, 1, -1)]
    [InlineData(0xff88f880u, -1920, -120)]
    [InlineData(0x7fff8000u, -32768, 32767)]
    public void MousePosition_DecodesSignedScreenPixels(uint packed, int x, int y)
        => Assert.Equal(new Point(x, y), ScreenPixelReader.DecodePosition(packed));

    [Fact]
    public void ImmediateCommand_UsesTheLiveCursorAndSupportsQuietFailure()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        _cursor = new Point(-50, 7);
        vm.SampleCursorPixelCommand.Execute(null);
        Assert.Equal(_cursor.Value, Assert.Single(_reads));
        Assert.Equal(0, _clicks);
        Assert.Equal("Sampled #123456 at -50,7.", _status.Message);
        _cursor = null;
        Assert.False(vm.SampleAtCursor(announce: false));
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.False(vm.SampleAtCursor());
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Single(_reads);
        Assert.Single(vm.History);
    }

    [Fact]
    public async Task Click_RemembersPhysicalPositionBeforeOverlayClears()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var pending = Start(vm).PickAsync();
        Assert.Empty(_reads);
        _cursor = new Point(812, 111);
        _cleared.SetResult();
        await pending;

        Assert.Equal(new Point(-1601, -27), Assert.Single(_reads));
        Assert.Equal(1, _clicks);
        Assert.Equal("Sampled #123456 at -1601,-27.", _status.Message);
        Assert.Equal("#123456", Assert.Single(vm.History).Hex);
        Assert.Equal(1, _finished);
    }

    [Fact]
    public async Task CloseWhileHidden_DiscardsThePendingSample()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var session = Start(vm);
        var pending = session.PickAsync();
        session.Cancel();
        vm.Hex = "#fcc";
        _cleared.SetResult();
        await pending;

        Assert.Empty(_reads);
        Assert.Empty(vm.History);
        Assert.Equal("#fcc", vm.Hex);
        Assert.Equal(1, _finished);
    }

    [Theory]
    [InlineData("#cc")]
    [InlineData("#ccff00")]
    public async Task KeepVisible_EditingDuringTheDelaySupersedesThePick(string draft)
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var pending = Start(vm).PickAsync();
        vm.Hex = draft;
        _cleared.SetResult();
        await pending;
        Assert.Equal(draft, vm.Hex);
        Assert.Empty(_reads);
        Assert.Empty(vm.History);
        Assert.Equal(1, _finished);
    }

    [Fact]
    public async Task KeepVisible_ImmediateSampleSupersedesTheEarlierClick()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var pending = Start(vm).PickAsync();
        _cursor = new Point(29, 56);
        vm.SampleCursorPixelCommand.Execute(null);
        _colorRef = 0;
        _cleared.SetResult();
        await pending;
        Assert.Equal(_cursor.Value, Assert.Single(_reads));
        Assert.Equal("Sampled #123456 at 29,56.", _status.Message);
        Assert.Equal("#123456", Assert.Single(vm.History).Hex);
        Assert.Equal(1, _finished);
    }

    [Fact]
    public async Task SecondClickWhileHidden_DoesNotStartAnotherSample()
    {
        var session = Start(new ColorPickerViewModel(this, _status, this));
        var first = session.PickAsync();
        var second = session.PickAsync();
        _cleared.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, _hidden);
        Assert.Single(_reads);
        Assert.Equal(1, _finished);
    }

    [Fact]
    public async Task CancelBeforeClick_ClosesOnceAndIgnoresLaterInput()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var session = Start(vm);
        session.Cancel();
        session.Cancel();
        await session.PickAsync();
        Assert.Equal("Screen pick cancelled.", _status.Message);
        Assert.Equal(1, _finished);
        Assert.Equal(0, _clicks);
        Assert.Equal(0, _hidden);
        Assert.Empty(_reads);
        Assert.Empty(vm.History);
    }

    [Fact]
    public async Task CancelAndRepick_LateFailureCannotReplaceNewerStatusOrHistory()
    {
        var vm = new ColorPickerViewModel(this, _status, this);
        var first = Start(vm);
        var old = first.PickAsync();
        first.Cancel();
        _cursor = new Point(0, -10);
        var second = new ScreenPickSession(vm, () => Task.CompletedTask, () => _finished++);
        await second.PickAsync();
        second.Cancel();
        _cleared.SetException(new InvalidOperationException("Stale overlay"));
        await old;
        Assert.Equal("Sampled #123456 at 0,-10.", _status.Message);
        Assert.Equal("#123456", Assert.Single(vm.History).Hex);
        Assert.Equal(_cursor.Value, Assert.Single(_reads));
        Assert.Equal(2, _finished);
    }

    [Theory]
    [InlineData("click")]
    [InlineData("hide")]
    [InlineData("invalid")]
    [InlineData("exception")]
    public async Task FailedPick_KeepsDraftAndReleasesOverlayForRetry(string failure)
    {
        var vm = new ColorPickerViewModel(this, _status, this) { Hex = "#c" };
        if (failure == "click") _cursor = null;
        if (failure == "hide") _cleared.SetException(new InvalidOperationException("Hide failed"));
        else _cleared.SetResult();
        if (failure == "invalid") _colorRef = -1;
        _throwOnRead = failure == "exception";
        var session = Start(vm);
        await session.PickAsync();
        session.Cancel();
        Assert.Equal(1, _finished);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Equal("#c", vm.Hex);
        Assert.False(vm.CanCopy);
        Assert.Empty(vm.History);

        _cursor = new Point(23, -111);
        _colorRef = 0;
        _throwOnRead = false;
        await new ScreenPickSession(vm, () => Task.CompletedTask, () => _finished++).PickAsync();
        Assert.Equal("#000000", vm.Hex);
        Assert.True(vm.CanCopy);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal(2, _finished);
    }
}
