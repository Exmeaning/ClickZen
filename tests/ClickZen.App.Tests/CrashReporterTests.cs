using ClickZen.App.Services;
using ClickZen.App.Services.Logging;
using ClickZen.Core.Persistence;

namespace ClickZen.App.Tests;

public sealed class CrashReporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clickzen-crash-tests-" + Guid.NewGuid().ToString("N"));
    private readonly CrashReporter _reporter;

    public CrashReporterTests()
    {
        _reporter = new CrashReporter(new AppPaths(_root), new InMemoryLogSink());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Writes_one_report_for_each_exception_signature()
    {
        var first = _reporter.Write(CreateInvalidOperationException("first message"), "UI");
        var duplicate = _reporter.Write(CreateInvalidOperationException("different message"), "AppDomain");
        var distinct = _reporter.Write(CreateArgumentException(), "UI");

        Assert.NotNull(first);
        Assert.Equal(first, duplicate);
        Assert.NotNull(distinct);
        Assert.NotEqual(first, distinct);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "crash"), "crash-*.txt").Length);
    }

    [Fact]
    public void Concurrent_duplicate_writes_create_only_one_report()
    {
        var exception = CreateInvalidOperationException("same signature");
        var reports = new string?[64];

        Parallel.For(0, reports.Length, i => reports[i] = _reporter.Write(exception, "UI"));

        Assert.All(reports, report => Assert.Equal(reports[0], report));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "crash"), "crash-*.txt"));
    }

    private static InvalidOperationException CreateInvalidOperationException(string message)
    {
        try
        {
            throw new InvalidOperationException(message);
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    private static ArgumentException CreateArgumentException()
    {
        try
        {
            throw new ArgumentException("different type");
        }
        catch (ArgumentException exception)
        {
            return exception;
        }
    }
}
