using ClickZen.App.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClickZen.App.Tests;

public sealed class McpServiceLifecycleTests
{
    [Fact]
    public async Task Stop_and_dispose_are_idempotent_and_disposal_blocks_restart()
    {
        var service = new McpService(null!, null!, NullLoggerFactory.Instance);

        await Task.WhenAll(
            service.StopAsync(),
            service.StopAsync(),
            service.DisposeAsync().AsTask(),
            service.DisposeAsync().AsTask());
        await service.StopAsync();
        await service.StartAsync();
        await service.DisposeAsync();
    }
}
