using ClickZen.App.Services;
using ClickZen.Core.Geometry;
using ClickZen.Core.Input;
using ClickZen.Device.Scrcpy;

namespace ClickZen.App.Tests;

public sealed class MirrorInputGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NoopTransport : IScrcpyTransport
    {
        public Task<ScrcpyStartResult> StartAsync(string serial, Device.Scrcpy.Protocol.ScrcpyServerOptions options, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>An IMirrorInput whose methods throw synchronously before returning a Task (Issue #9 crash pattern).</summary>
    private sealed class SynchronouslyThrowingMirrorInput(string message) : IMirrorInput
    {
        public int Calls;

        public Task TouchAsync(TouchPhase phase, int finger, PointI device, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException(message);
        }

        public Task KeyAsync(int keyCode, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException(message);
        }

        public Task TextAsync(string text, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException(message);
        }

        public Task ScrollAsync(PointI device, float hscroll, float vscroll, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException(message);
        }
    }

    [Fact]
    public async Task Guard_catches_synchronous_throws_and_async_faults_without_faulting_returned_task()
    {
        var errors = new List<string>();
        void OnError(string m) { lock (errors) errors.Add(m); }

        // Synchronous throw inside factory: Guard(Task) would have missed this; Guard(Func<Task>) catches it.
        var syncTask = MirrorInputGuard.RunAsync(() => throw new InvalidOperationException("Device is not connected."), OnError);
        await syncTask;
        Assert.True(syncTask.IsCompletedSuccessfully);

        // Asynchronous fault.
        await MirrorInputGuard.RunAsync(() => Task.FromException(new InvalidOperationException("Device is not connected.")), OnError);

        // Cancellation is ignored (not reported as an input failure).
        await MirrorInputGuard.RunAsync(() => Task.FromCanceled(new CancellationToken(canceled: true)), OnError);

        // Success path does not report errors.
        var okRan = false;
        await MirrorInputGuard.RunAsync(() => { okRan = true; return Task.CompletedTask; }, OnError);

        Assert.True(okRan);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal("Device is not connected.", e));
    }

    [Fact]
    public async Task MirrorView_forward_pattern_survives_synchronous_input_exceptions_on_down_move_up_wheel_key_text()
    {
        var input = new SynchronouslyThrowingMirrorInput("Device is not connected.");
        var errors = new List<string>();

        // This is the exact fire-and-forget invocation shape used by MirrorView.Forward / wheel / keys / text.
        var tasks = new List<Task>
        {
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Down, 0, new PointI(10, 10), CancellationToken.None), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Move, 0, new PointI(20, 20), CancellationToken.None), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Up, 0, new PointI(20, 20), CancellationToken.None), errors.Add),
            MirrorInputGuard.RunAsync(() => input.ScrollAsync(new PointI(20, 20), 0, 1, CancellationToken.None), errors.Add),
            MirrorInputGuard.RunAsync(() => input.KeyAsync(4, CancellationToken.None), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TextAsync("a", CancellationToken.None), errors.Add),
        };

        await Task.WhenAll(tasks);
        Assert.All(tasks, t => Assert.True(t.IsCompletedSuccessfully));
        Assert.Equal(6, input.Calls);
        Assert.Equal(6, errors.Count);
    }

    [Fact]
    public async Task Disconnected_scrcpy_session_input_through_ScrcpyMirrorInput_is_safe_via_guard()
    {
        await using var session = new ScrcpySession("xiaomi-serial", new NoopTransport());
        Assert.False(session.IsControlAvailable);
        IMirrorInput input = new ScrcpyMirrorInput(session.Injector);
        var errors = new List<string>();

        var tasks = new List<Task>
        {
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Down, 0, new PointI(100, 200), Ct), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Move, 0, new PointI(110, 210), Ct), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Up, 0, new PointI(110, 210), Ct), errors.Add),
            MirrorInputGuard.RunAsync(() => input.ScrollAsync(new PointI(100, 200), 0, -1f, Ct), errors.Add),
            MirrorInputGuard.RunAsync(() => input.KeyAsync(4, Ct), errors.Add),
            MirrorInputGuard.RunAsync(() => input.TextAsync("hello", Ct), errors.Add),
        };

        await Task.WhenAll(tasks);
        Assert.All(tasks, t => Assert.True(t.IsCompletedSuccessfully));
        Assert.Equal(6, errors.Count);

        // Drain of exceptions: none were left as unobserved task faults.
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    [Fact]
    public async Task ScrcpyTouchInjector_with_synchronously_throwing_send_delegate_is_caught_by_guard()
    {
        var injector = new ScrcpyTouchInjector((_, _) => throw new InvalidOperationException("Device is not connected."),
            () => new SizeI(1080, 2400), () => new SizeI(1080, 2400));
        IMirrorInput input = new ScrcpyMirrorInput(injector);
        var errors = new List<string>();

        await MirrorInputGuard.RunAsync(() => input.TouchAsync(TouchPhase.Down, 0, new PointI(1, 1), Ct), errors.Add);
        await MirrorInputGuard.RunAsync(() => input.ScrollAsync(new PointI(1, 1), 0, 1, Ct), errors.Add);
        await MirrorInputGuard.RunAsync(() => input.TextAsync("中文", Ct), errors.Add); // clipboard paste path

        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public async Task WindowMirrorInput_using_disconnected_live_scrcpy_channel_is_caught_by_guard()
    {
        await using var session = new ScrcpySession("xiaomi", new NoopTransport());
        var fallback = new SynchronouslyThrowingMirrorInput("fallback disconnected");
        var windowInput = new WindowMirrorInput(() => session.Injector, () => new SizeI(1080, 2400), () => new SizeI(1080, 2400), fallback);
        var errors = new List<string>();

        await MirrorInputGuard.RunAsync(() => windowInput.TouchAsync(TouchPhase.Down, 0, new PointI(1, 1), Ct), errors.Add);
        await MirrorInputGuard.RunAsync(() => windowInput.TouchAsync(TouchPhase.Up, 0, new PointI(1, 1), Ct), errors.Add);
        await MirrorInputGuard.RunAsync(() => windowInput.ScrollAsync(new PointI(1, 1), 0, 1, Ct), errors.Add);

        Assert.Equal(3, errors.Count);
    }
}
