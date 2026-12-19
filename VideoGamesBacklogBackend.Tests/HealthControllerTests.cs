using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using VideoGamesBacklogBackend.Controllers.Common;

namespace VideoGamesBacklogBackend.Tests;

public class HealthControllerTests
{
    [Fact]
    public void Live_ReturnsOkWithAliveStatusWithoutDatabase()
    {
        var controller = new HealthController(NullLogger<HealthController>.Instance);

        var result = controller.Live();

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        var status = ok.Value.GetType().GetProperty("status")?.GetValue(ok.Value);
        Assert.Equal("alive", status);
    }
}
