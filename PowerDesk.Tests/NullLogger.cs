using PowerDesk.Core.Logging;

namespace PowerDesk.Tests;

internal sealed class NullLogger : ILogger
{
    public string LogFilePath => string.Empty;
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}
