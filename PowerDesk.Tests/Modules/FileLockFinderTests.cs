using System.IO;
using PowerDesk.Modules.FileLockFinder.Models;
using PowerDesk.Modules.FileLockFinder.Services;

namespace PowerDesk.Tests.Modules;

public sealed class FileLockFinderTests
{
    private const int CurrentPid = 4242;

    private static LockingProcessInfo Proc(int pid, string app = "", string name = "proc", DateTime? startUtc = null, bool self = false, bool critical = false)
        => new()
        {
            ProcessId = pid,
            AppName = app,
            ProcessName = name,
            StartTimeUtc = startUtc,
            ObservedStartTimeUtc = startUtc,
            IsCurrentProcess = self,
            IsCriticalSystemProcess = critical,
        };

    [Fact]
    public void Classify_CurrentProcess_IsSelf()
        => Assert.Equal(ProcessRisk.Self, FileLockLogic.Classify(CurrentPid, "PowerDesk", false, CurrentPid));

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Classify_KernelPids_AreCritical(int pid)
        => Assert.Equal(ProcessRisk.Critical, FileLockLogic.Classify(pid, "System", false, CurrentPid));

    [Theory]
    [InlineData("csrss")]
    [InlineData("CSRSS.EXE")]
    [InlineData("  lsass.exe ")]
    [InlineData("svchost")]
    [InlineData("winlogon")]
    public void Classify_KnownSystemProcessNames_AreCritical(string name)
        => Assert.Equal(ProcessRisk.Critical, FileLockLogic.Classify(1000, name, false, CurrentPid));

    [Fact]
    public void Classify_RestartManagerCriticalFlag_IsCritical()
        => Assert.Equal(ProcessRisk.Critical, FileLockLogic.Classify(1000, "someapp", true, CurrentPid));

    [Theory]
    [InlineData("notepad")]
    [InlineData("explorer")]
    [InlineData("chrome.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void Classify_OrdinaryProcesses_AreNotCritical(string? name)
        => Assert.Equal(ProcessRisk.None, FileLockLogic.Classify(1000, name, false, CurrentPid));

    [Theory]
    [InlineData("svchost.exe", "svchost")]
    [InlineData("SVCHOST.EXE", "SVCHOST")]
    [InlineData("  notepad ", "notepad")]
    [InlineData("exe", "exe")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeProcessName_StripsExtensionAndWhitespace(string? input, string expected)
        => Assert.Equal(expected, FileLockLogic.NormalizeProcessName(input));

    [Fact]
    public void SameStartTime_EvenOneTickApart_IsFalse()
    {
        var t = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(FileLockLogic.SameStartTime(t, t.AddTicks(1)));
    }

    [Fact]
    public void SameStartTime_OutsideTolerance_IsFalse()
    {
        var t = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(FileLockLogic.SameStartTime(t, t.AddSeconds(5)));
    }

    [Fact]
    public void SameStartTime_NullHandling()
    {
        var t = DateTime.UtcNow;
        Assert.False(FileLockLogic.SameStartTime(null, null));
        Assert.False(FileLockLogic.SameStartTime(t, null));
        Assert.False(FileLockLogic.SameStartTime(null, t));
        Assert.False(FileLockLogic.SameStartTime(DateTime.MinValue, DateTime.MinValue));
    }

    [Fact]
    public void SameStartTime_ComparesAcrossKinds()
    {
        var utc = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        var local = utc.ToLocalTime();
        Assert.True(FileLockLogic.SameStartTime(utc, local));
    }

    [Fact]
    public void FileTimeToUtc_ZeroIsNull()
        => Assert.Null(FileLockLogic.FileTimeToUtc(0, 0));

    [Fact]
    public void FileTimeToUtc_RoundTripsKnownValue()
    {
        var expected = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var ft = expected.ToFileTimeUtc();
        var high = (int)(ft >> 32);
        var low = (int)(ft & 0xFFFFFFFF);
        var actual = FileLockLogic.FileTimeToUtc(high, low);
        Assert.Equal(expected, actual);
        Assert.Equal(DateTimeKind.Utc, actual!.Value.Kind);
    }

    [Fact]
    public void FileTimeToUtc_HandlesHighBitInLowWord()
    {
        // Low DWORD with the sign bit set must not be sign-extended.
        var ft = (0x01DAL << 32) | 0x8000_0000L;
        var expected = DateTime.FromFileTimeUtc(ft);
        Assert.Equal(expected, FileLockLogic.FileTimeToUtc(0x01DA, unchecked((int)0x8000_0000)));
    }

    [Theory]
    [InlineData(0, false, true, "no files")]
    [InlineData(0, false, false, "No resources")]
    [InlineData(512, true, true, "first 512")]
    [InlineData(7, false, true, "7 files")]
    [InlineData(1, false, false, "Checked 1 file")]
    public void BuildScopeLabel_DescribesScan(int count, bool limited, bool isFolder, string expectedFragment)
        => Assert.Contains(expectedFragment, FileLockLogic.BuildScopeLabel(new FileLockScanResult
        {
            ResourceCount = count, ResourceLimitReached = limited, IsFolder = isFolder,
        }));

    [Fact]
    public void Sort_OrdersByDisplayNameCaseInsensitiveThenPid()
    {
        var sorted = FileLockLogic.Sort(
        [
            Proc(30, app: "zeta"),
            Proc(20, app: "Alpha"),
            Proc(10, app: "alpha"),
            Proc(5, name: "beta"),
        ]);
        Assert.Equal([10, 20, 5, 30], sorted.Select(p => p.ProcessId));
    }

    [Fact]
    public void Dedupe_CollapsesSamePidAndStartTime_KeepsReusedPid()
    {
        var t = DateTime.UtcNow;
        var list = FileLockLogic.Dedupe(
        [
            Proc(100, startUtc: t),
            Proc(100, startUtc: t),
            Proc(100, startUtc: t.AddTicks(1)),
            Proc(200, startUtc: t),
        ]);
        Assert.Equal(3, list.Count);
        Assert.Equal(2, list.Count(p => p.ProcessId == 100));
    }

    [Fact]
    public void PickDropTarget_FirstExistingWins_CountsIgnored()
    {
        var (target, ignored) = FileLockLogic.PickDropTarget(
            ["missing", " C:\\real ", "", "C:\\other"],
            p => p.StartsWith("C:\\"));
        Assert.Equal("C:\\real", target);
        Assert.Equal(2, ignored);
    }

    [Fact]
    public void PickDropTarget_NoneExisting_ReturnsNull()
    {
        var (target, ignored) = FileLockLogic.PickDropTarget(["a", "b"], _ => false);
        Assert.Null(target);
        Assert.Equal(2, ignored);
    }

    [Fact]
    public void PickDropTarget_NullPayload_IsEmpty()
    {
        var (target, ignored) = FileLockLogic.PickDropTarget(null, _ => true);
        Assert.Null(target);
        Assert.Equal(0, ignored);
    }

    [Fact]
    public void BuildStopConfirmation_CriticalHasStrongWarning()
    {
        var text = FileLockLogic.BuildStopConfirmation(Proc(77, app: "Windows Logon"), ProcessRisk.Critical, "target");
        Assert.Contains("WARNING", text);
        Assert.Contains("Windows Logon", text);
        Assert.Contains("77", text);
    }

    [Fact]
    public void BuildStopConfirmation_NormalMentionsProcessAndUnsavedWork()
    {
        var text = FileLockLogic.BuildStopConfirmation(Proc(12, app: "Notepad"), ProcessRisk.None, "target");
        Assert.DoesNotContain("WARNING", text);
        Assert.Contains("Notepad (PID 12)", text);
        Assert.Contains("Unsaved work", text);
    }

    [Fact]
    public void Model_DisplayNameFallsBackToProcessName()
    {
        Assert.Equal("Notepad", Proc(1, app: "Notepad", name: "notepad").DisplayName);
        Assert.Equal("notepad", Proc(1, app: "  ", name: "notepad").DisplayName);
    }

    [Fact]
    public void Model_KindLabelAndCanStop()
    {
        var self = Proc(CurrentPid, startUtc: DateTime.UtcNow, self: true);
        Assert.Equal("PowerDesk", self.KindLabel);
        Assert.False(self.CanStop);
        Assert.False(Proc(4, startUtc: DateTime.UtcNow, critical: true).CanStop);
        Assert.Equal("System", Proc(1, critical: true).KindLabel);
        Assert.True(Proc(77, startUtc: DateTime.UtcNow, critical: true).CanStop);
        Assert.Equal(string.Empty, Proc(1).KindLabel);
        Assert.False(Proc(1).HasKindLabel);
        Assert.Equal("Service", new LockingProcessInfo { ServiceName = "Spooler" }.KindLabel);
    }

    [Theory]
    [InlineData(511, false)]
    [InlineData(512, false)]
    [InlineData(513, true)]
    public void CollectFolder_StopsReadingAfterFirstExtraFile(int size, bool limited)
    {
        var reads = 0;
        IEnumerable<(string, FileAttributes)> Files(string _)
        {
            for (var i = 0; i < size; i++)
            {
                reads++;
                yield return ($"file-{i}", FileAttributes.Normal);
            }
            if (limited) throw new InvalidOperationException("Read beyond the limit.");
        }

        var (files, scope) = RestartManagerService.CollectFolder("root", default, Files);
        Assert.Equal(size, reads);
        Assert.Equal(Math.Min(size, 512), files.Count);
        Assert.Equal(files.Count, scope.ResourceCount);
        Assert.Equal(limited, scope.ResourceLimitReached);
        Assert.Equal(limited, scope.IsPartial);
    }

    [Fact]
    public void CollectFolder_BoundsDirectoryQueueEvenWithNoFiles()
    {
        IEnumerable<(string, FileAttributes)> Directories(string path)
        {
            Assert.Equal("root", path);
            for (var i = 0; i <= FileLockLogic.MaxFolderEntries; i++)
                yield return ($"dir-{i}", FileAttributes.Directory);
            throw new InvalidOperationException("Read beyond the limit.");
        }

        var (files, scope) = RestartManagerService.CollectFolder("root", default, Directories);
        Assert.Empty(files);
        Assert.True(scope.IsPartial);
        Assert.True(scope.EntryLimitReached);
        Assert.False(scope.ResourceLimitReached);
        Assert.Contains("folder entries", FileLockLogic.BuildScopeLabel(scope));
        Assert.DoesNotContain("contains no files", FileLockLogic.BuildScopeLabel(scope));
    }

    [Fact]
    public void CollectFolder_PreservesPartialReadsContinuesWithSiblingsAndSkipsLinkedFolders()
    {
        IEnumerable<(string, FileAttributes)> Read(string path)
        {
            switch (path)
            {
                case "root":
                    yield return ("denied", FileAttributes.Directory);
                    yield return ("broken", FileAttributes.Directory);
                    yield return ("cycle", FileAttributes.Directory | FileAttributes.ReparsePoint);
                    yield return ("other", FileAttributes.Directory);
                    yield return ("hidden", FileAttributes.Hidden);
                    break;
                case "denied": throw new UnauthorizedAccessException();
                case "broken":
                    yield return ("first", FileAttributes.Normal);
                    throw new IOException();
                case "other":
                    yield return ("placeholder", FileAttributes.ReparsePoint);
                    break;
                default: throw new InvalidOperationException("Followed a folder link.");
            }
        }

        var (files, scope) = RestartManagerService.CollectFolder("root", default, Read);
        Assert.Equal(["hidden", "first", "placeholder"], files);
        Assert.True(scope.IsPartial);
        Assert.Equal(2, scope.UnreadableFolders);
        Assert.Equal(1, scope.SkippedLinks);
        var label = FileLockLogic.BuildScopeLabel(scope);
        Assert.Contains("3 files", label);
        Assert.Contains("2 folders", label);
        Assert.Contains("folder link", label);
    }

    [Fact]
    public void CollectFolder_CancellationDuringEnumerationDisposesEnumerator()
    {
        using var source = new CancellationTokenSource();
        var disposed = false;
        IEnumerable<(string, FileAttributes)> Read(string _)
        {
            try
            {
                yield return ("one", FileAttributes.Normal);
                source.Cancel();
                yield return ("two", FileAttributes.Normal);
                throw new InvalidOperationException("Read past cancellation.");
            }
            finally { disposed = true; }
        }

        Assert.Throws<OperationCanceledException>(() => RestartManagerService.CollectFolder("root", source.Token, Read));
        Assert.True(disposed);
        Assert.Throws<OperationCanceledException>(() => new RestartManagerService().FindLockingProcesses("missing", source.Token));
    }

    [Fact]
    public void CollectFolder_DisposableTreeIncludesNestedAndHiddenFilesAndReleasesHandles()
    {
        var root = Directory.CreateTempSubdirectory("PowerDeskTests-");
        try
        {
            var empty = new RestartManagerService().FindLockingProcesses(root.FullName);
            Assert.True(empty.IsFolder);
            Assert.False(empty.IsPartial);
            Assert.Equal(0, empty.ResourceCount);
            var nested = root.CreateSubdirectory("sub");
            var first = Path.Combine(root.FullName, "hidden.txt");
            var second = Path.Combine(nested.FullName, "child.txt");
            File.WriteAllText(first, "");
            File.SetAttributes(first, FileAttributes.Hidden);
            File.WriteAllText(second, "");
            var (files, scope) = RestartManagerService.CollectFolder(root.FullName, default);
            Assert.Equal([first, second], files);
            Assert.False(scope.IsPartial);
            Assert.Equal(2, scope.ResourceCount);
        }
        finally { root.Delete(recursive: true); }
    }
}
