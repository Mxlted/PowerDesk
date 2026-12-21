using PowerDesk.Core.Services;

namespace PowerDesk.Tests.Core;

public sealed class StartupRegistrationTests
{
    private const string Exe = @"C:\Tools\PowerDesk\PowerDesk.exe";

    [Fact]
    public void BuildCommand_QuotesThePath()
    {
        Assert.Equal("\"" + Exe + "\"", StartupRegistration.BuildCommand(Exe));
    }

    [Theory]
    [InlineData("\"C:\\Tools\\PowerDesk\\PowerDesk.exe\"", true)]
    [InlineData("\"c:\\tools\\powerdesk\\POWERDESK.EXE\"", true)]
    [InlineData("C:\\Tools\\PowerDesk\\PowerDesk.exe", true)]
    [InlineData("  \"C:\\Tools\\PowerDesk\\PowerDesk.exe\"  ", true)]
    [InlineData("\"C:\\Tools\\PowerDesk\\PowerDesk.exe\" --relaunched", true)]
    [InlineData("\"C:\\Old\\PowerDesk.exe\"", false)]
    [InlineData("C:\\Old\\PowerDesk.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void CommandMatchesExe_ComparesTheProgramToken(string? command, bool expected)
    {
        Assert.Equal(expected, StartupRegistration.CommandMatchesExe(command, Exe));
    }

    [Fact]
    public void CommandMatchesExe_RejectsMissingExePath()
    {
        Assert.False(StartupRegistration.CommandMatchesExe("\"" + Exe + "\"", null));
        Assert.False(StartupRegistration.CommandMatchesExe("\"" + Exe + "\"", " "));
    }
}
