using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.ColorPicker.Services;
using PowerDesk.Modules.ColorPicker.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class ColorPickerTests
{
    private sealed class NullLogger : ILogger
    {
        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    // ---------- hex parsing ----------

    [Theory]
    [InlineData("#3b82f6", 59, 130, 246)]
    [InlineData("3B82F6", 59, 130, 246)]
    [InlineData("  #3b82f6  ", 59, 130, 246)]
    [InlineData("#fff", 255, 255, 255)]
    [InlineData("abc", 170, 187, 204)]
    [InlineData("#abcd", 170, 187, 204)]          // #RGBA, alpha ignored
    [InlineData("#3b82f680", 59, 130, 246)]       // #RRGGBBAA, alpha ignored
    [InlineData("0x3b82f6", 59, 130, 246)]
    [InlineData("#000000", 0, 0, 0)]
    public void TryParseHex_AcceptsSupportedForms(string input, int r, int g, int b)
    {
        Assert.True(ColorLogic.TryParseHex(input, out var pr, out var pg, out var pb));
        Assert.Equal((r, g, b), (pr, pg, pb));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("#")]
    [InlineData("#3b")]
    [InlineData("#3b82f")]
    [InlineData("#3b82f6a")]
    [InlineData("#gggggg")]
    [InlineData("##abc")]
    [InlineData("0x#abc")]
    [InlineData("#123z")]
    [InlineData("123456!0")]
    [InlineData("#3b82f6aa0")]
    [InlineData("rgb(1,2,3)")]
    [InlineData("# 3b82f6")]
    public void TryParseHex_RejectsPartialOrInvalidInput(string? input)
        => Assert.False(ColorLogic.TryParseHex(input, out _, out _, out _));

    [Fact]
    public void FormatHex_IsLowercaseAndClamped()
    {
        Assert.Equal("#3b82f6", ColorLogic.FormatHex(59, 130, 246));
        Assert.Equal("#ff0000", ColorLogic.FormatHex(300, -5, 0));
        Assert.Equal("rgb(255, 0, 0)", ColorLogic.FormatRgb(300, -5, 0));
    }

    // ---------- HSL ----------

    [Theory]
    [InlineData(59, 130, 246, 217, 91, 60)]
    [InlineData(255, 0, 0, 0, 100, 50)]
    [InlineData(0, 255, 0, 120, 100, 50)]
    [InlineData(0, 0, 255, 240, 100, 50)]
    [InlineData(255, 255, 255, 0, 0, 100)]
    [InlineData(0, 0, 0, 0, 0, 0)]
    [InlineData(128, 128, 128, 0, 0, 50)]
    [InlineData(255, 255, 0, 60, 100, 50)]
    [InlineData(0, 255, 255, 180, 100, 50)]
    [InlineData(255, 0, 255, 300, 100, 50)]
    public void ToHsl_MatchesCssReferenceValues(int r, int g, int b, int h, int s, int l)
        => Assert.Equal((h, s, l), ColorLogic.ToHsl(r, g, b));

    [Fact]
    public void DialogSpectrum_PreservesExactChannelsAndWrapsTheHueEndpoint()
    {
        foreach (var color in new[] { (59, 130, 246), (128, 128, 128), (255, 0, 1), (0, 0, 0), (255, 255, 255) })
        {
            var (r, g, b) = color;
            var (hue, saturation, lightness) = ColorLogic.HslValues(r, g, b);
            Assert.Equal(color, ColorLogic.FromHsl(hue, saturation, lightness));
        }
        Assert.Equal((255, 0, 0), ColorLogic.FromHsl(360, 100, 50));
        Assert.Equal((128, 128, 128), ColorLogic.FromHsl(180, 0, 50));
    }

    [Fact]
    public void ToHsl_HueNear360WrapsToZero()
    {
        // Nearly pure red with a hint of blue: hue is 359.76 degrees, which must round to 0 not 360.
        var (h, _, _) = ColorLogic.ToHsl(255, 0, 1);
        Assert.Equal(0, h);
    }

    [Fact]
    public void ToHsl_RoundsHalfAwayFromZero()
    {
        // 128,128,128 -> lightness 50.196 -> 50; 64,64,64 -> 25.098 -> 25; 191,191,191 -> 74.9 -> 75.
        Assert.Equal(25, ColorLogic.ToHsl(64, 64, 64).Lightness);
        Assert.Equal(75, ColorLogic.ToHsl(191, 191, 191).Lightness);
        Assert.Equal("hsl(0, 0%, 75%)", ColorLogic.FormatHsl(191, 191, 191));
    }

    [Theory]
    [InlineData("hsl(0, 100%, 50%)", "#ff0000")]
    [InlineData(" HSL(360,100%,50%) ", "#ff0000")]
    [InlineData("hsl(90, 100%, 50%)", "#80ff00")]
    [InlineData("hsl(120, 100%, 25%)", "#008000")]
    [InlineData("hsl(210, 100%, 50%)", "#0080ff")]
    [InlineData("hsl(240, 100%, 50%)", "#0000ff")]
    [InlineData("hsl(300, 100%, 50%)", "#ff00ff")]
    [InlineData("hsl(217.22, 91.22%, 59.8%)", "#3b82f6")]
    [InlineData("hsl(10, 0%, 50%)", "#808080")]
    [InlineData("hsl(99, 10%, 100%)", "#ffffff")]
    public void HslInput_ConvertsToExpectedRgb(string hsl, string hex)
    {
        Assert.True(ColorLogic.TryParseHsl(hsl, out var r, out var g, out var b));
        Assert.Equal(hex, ColorLogic.FormatHex(r, g, b));
    }

    [Theory]
    [InlineData("#123456")]
    [InlineData("#03e4ea")]
    [InlineData("#3b82f6")]
    [InlineData("#ff0001")]
    [InlineData("#010101")]
    public void DisplayedValues_CanBePastedBackWithoutChangingTheColor(string hex)
    {
        var vm = CreateVm();
        vm.Hex = hex;
        var rgb = vm.Rgb;
        var hsl = vm.Hsl;
        vm.Hex = "#000";
        vm.Rgb = rgb;
        Assert.Equal(hex, vm.Hex);
        vm.Hex = "#fff";
        vm.Hsl = hsl;
        Assert.Equal(hex, vm.Hex);
        Assert.Equal(rgb, vm.Rgb);
    }

    // ---------- COLORREF ----------

    [Fact]
    public void TryDecodeColorRef_UsesBgrByteOrderAndRejectsInvalid()
    {
        Assert.True(ColorLogic.TryDecodeColorRef(0x00F6823B, out var r, out var g, out var b));
        Assert.Equal((59, 130, 246), (r, g, b));
        Assert.False(ColorLogic.TryDecodeColorRef(-1, out _, out _, out _));
    }

    // ---------- history ----------

    [Fact]
    public void PushHistory_MovesDuplicatesToFrontAndCapsLength()
    {
        var history = new List<string> { "#000001", "#000002", "#000003" };

        Assert.True(ColorLogic.PushHistory(history, "#000003", limit: 3));
        Assert.Equal(new[] { "#000003", "#000001", "#000002" }, history);

        Assert.False(ColorLogic.PushHistory(history, "#000003", limit: 3)); // already at front
        Assert.True(ColorLogic.PushHistory(history, "#000004", limit: 3));
        Assert.Equal(new[] { "#000004", "#000003", "#000001" }, history);
    }

    [Fact]
    public void PushHistory_IsCaseInsensitiveAndIgnoresBlank()
    {
        var history = new List<string> { "#ABCDEF" };
        Assert.False(ColorLogic.PushHistory(history, "#abcdef"));
        Assert.False(ColorLogic.PushHistory(history, "  "));
        Assert.Single(history);
    }

    // ---------- view model (headless) ----------

    private static ColorPickerViewModel CreateVm() => new(new NullLogger(), new StatusService());

    [Theory]
    [InlineData("hex", "#abcg", "hex digits")]
    [InlineData("red", "256", "Red")]
    [InlineData("green", "-1", "Green")]
    [InlineData("blue", "", "Blue")]
    [InlineData("blue", "2.5", "Blue")]
    [InlineData("rgb", "rgb(1, 2)", "rgb(")]
    [InlineData("rgb", "rgb(1, 2, 256)", "rgb(")]
    [InlineData("rgb", "rgb(1, 2, 3, 4)", "rgb(")]
    [InlineData("hsl", "hsl(360.1, 50%, 50%)", "hsl(")]
    [InlineData("hsl", "hsl(210, 65%, 101%)", "hsl(")]
    [InlineData("hsl", "hsl(210, 65, 50)", "hsl(")]
    [InlineData("hsl", "hsl(NaN, 12%, 12%)", "hsl(")]
    [InlineData("hsl", "hsl(40, -1%, 12%)", "hsl(")]
    public void IncompleteEdits_DisableCopyAndKeepLastColorUntilCorrected(string field, string input, string message)
    {
        var vm = CreateVm();
        var swatch = vm.SwatchBrush;
        var copyChanges = 0;
        vm.CopyHexCommand.CanExecuteChanged += (_, _) => copyChanges++;
        switch (field)
        {
            case "hex": vm.Hex = input; break;
            case "red": vm.RedText = input; break;
            case "green": vm.GreenText = input; break;
            case "blue": vm.BlueText = input; break;
            case "rgb": vm.Rgb = input; break;
            case "hsl": vm.Hsl = input; break;
        }
        Assert.Contains(message, vm.InputError);
        Assert.False(vm.CopyHexCommand.CanExecute(null));
        Assert.False(vm.CopyRgbCommand.CanExecute(null));
        Assert.False(vm.CopyHslCommand.CanExecute(null));
        vm.CommitHexCommand.Execute(null);
        Assert.Empty(vm.History);
        Assert.Same(swatch, vm.SwatchBrush);
        Assert.Equal("#3b82f6", vm.CanonicalHex);

        vm.Rgb = " RGB(1,2, 3) ";
        Assert.Equal("#010203", vm.Hex);
        Assert.Equal(("1", "2", "3"), (vm.RedText, vm.GreenText, vm.BlueText));
        Assert.Equal(" RGB(1,2, 3) ", vm.Rgb);
        Assert.Empty(vm.InputError);
        Assert.True(vm.IsHexValid);
        Assert.True(vm.CopyHexCommand.CanExecute(null));
        Assert.True(vm.CopyRgbCommand.CanExecute(null));
        Assert.True(vm.CopyHslCommand.CanExecute(null));
        Assert.Equal(2, copyChanges);
        vm.CommitHexCommand.Execute(null);
        Assert.Equal("rgb(1, 2, 3)", vm.Rgb);
        Assert.Equal("#010203", Assert.Single(vm.History).Hex);
    }

    [Fact]
    public void ChannelEdits_KeepEveryDraftUntilTheWholeTripletIsValid()
    {
        var vm = CreateVm();
        vm.RedText = "";
        vm.GreenText = "x";
        vm.BlueText = "00";
        Assert.Equal("#3b82f6", vm.Hex);
        Assert.Contains("Red", vm.InputError);
        vm.RedText = "255";
        Assert.Contains("Green", vm.InputError);
        vm.GreenText = "0";
        Assert.Equal("00", vm.BlueText);
        Assert.Equal(("#ff0000", "rgb(255, 0, 0)", "hsl(0, 100%, 50%)"), (vm.Hex, vm.Rgb, vm.Hsl));
        vm.CommitHexCommand.Execute(null);
        Assert.Equal("0", vm.BlueText);
        Assert.Equal(vm.Hex, Assert.Single(vm.History).Hex);
    }

    [Fact]
    public void CorrectedEntry_ClearsCommitWarningAndRecordsTheColorOnce()
    {
        var status = new StatusService();
        var vm = new ColorPickerViewModel(new NullLogger(), status);
        Assert.False(vm.HasPendingEdit);
        vm.Hsl = "hsl(";
        vm.CommitHexCommand.Execute(null);
        Assert.Equal(StatusKind.Warning, status.Kind);
        Assert.Equal(vm.InputError, status.Message);
        vm.Hsl = "hsl(30,100%,50%)";
        Assert.True(vm.HasPendingEdit);
        vm.CommitHexCommand.Execute(null);
        Assert.False(vm.HasPendingEdit);
        Assert.Equal("hsl(30, 100%, 50%)", vm.Hsl);
        Assert.Equal("#ff8000", Assert.Single(vm.History).Hex);
        Assert.NotEqual(StatusKind.Warning, status.Kind);
    }

    [Fact]
    public void HslRoundTrips_UseDecimalPointsEvenInCommaLocales()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("hsl(217.22, 91.22%, 59.8%)", ColorLogic.FormatHsl(59, 130, 246));
            for (var r = 0; r < 256; r += 17)
            for (var g = 0; g < 256; g += 17)
            for (var b = 0; b < 256; b += 17)
            {
                var text = ColorLogic.FormatHsl(r, g, b);
                Assert.True(ColorLogic.TryParseHsl(text, out var red, out var green, out var blue));
                Assert.Equal((r, g, b), (red, green, blue));
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void TypingHex_UpdatesChannelsWithoutRewritingText()
    {
        var vm = CreateVm();

        vm.Hex = "#fff";
        Assert.Equal("#fff", vm.Hex);
        Assert.Equal((255, 255, 255), (vm.Red, vm.Green, vm.Blue));
        Assert.True(vm.IsHexValid);
        Assert.Equal("#ffffff", vm.CanonicalHex);

        vm.Hex = "#ff0";
        Assert.Equal((255, 255, 0), (vm.Red, vm.Green, vm.Blue));

        vm.Hex = "#ff0a";  // #RGBA -> ff ff 00, alpha ignored
        Assert.Equal((255, 255, 0), (vm.Red, vm.Green, vm.Blue));

        vm.Hex = "#12";
        Assert.False(vm.IsHexValid);
        Assert.Equal((255, 255, 0), (vm.Red, vm.Green, vm.Blue)); // channels keep last valid color
    }

    [Fact]
    public void ChangingChannel_RewritesHexAndDerivedStrings()
    {
        var vm = CreateVm();

        vm.Red = 255;
        vm.Green = 0;
        vm.Blue = 0;

        Assert.Equal("#ff0000", vm.Hex);
        Assert.Equal("rgb(255, 0, 0)", vm.Rgb);
        Assert.Equal("hsl(0, 100%, 50%)", vm.Hsl);
        Assert.True(vm.IsHexValid);
    }

    [Fact]
    public void ChannelValues_AreClamped()
    {
        var vm = CreateVm();
        vm.Red = 999;
        vm.Blue = -20;
        Assert.Equal(255, vm.Red);
        Assert.Equal(0, vm.Blue);
    }

    [Fact]
    public void CommitHex_NormalizesTextAndRecordsHistory()
    {
        var vm = CreateVm();
        Assert.False(vm.HasHistory);

        vm.Hex = "ABC";
        vm.CommitHexCommand.Execute(null);

        Assert.Equal("#aabbcc", vm.Hex);
        Assert.True(vm.HasHistory);
        Assert.Equal("#aabbcc", vm.History[0].Hex);

        vm.CommitHexCommand.Execute(null);
        Assert.Single(vm.History); // no duplicate entry for the same color
    }

    [Fact]
    public void SelectHistory_RestoresColorAndMovesItToFront()
    {
        var vm = CreateVm();
        vm.Hex = "#111111";
        vm.CommitHexCommand.Execute(null);
        vm.Hex = "#222222";
        vm.CommitHexCommand.Execute(null);

        var older = vm.History.Single(h => h.Hex == "#111111");
        vm.SelectHistoryCommand.Execute(older);

        Assert.Equal("#111111", vm.Hex);
        Assert.Equal("#111111", vm.History[0].Hex);
        Assert.Equal(2, vm.History.Count);

        vm.ClearHistoryCommand.Execute(null);
        Assert.False(vm.HasHistory);
    }
}
