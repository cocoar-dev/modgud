using System.Diagnostics;
using Modgud.Authentication.Api;

namespace Modgud.Tests.Unit.Api;

public class UniformResponseTimeTests
{
    [Theory]
    [InlineData(400, 0, 400)]
    [InlineData(400, 150, 250)]   // work is absorbed, not added
    [InlineData(400, 400, 0)]
    [InlineData(400, 401, 199)]   // an overrun is rounded up to the next step
    [InlineData(400, 1050, 150)]
    public void The_answer_leaves_at_the_drawn_moment(int target, int elapsed, int expected) =>
        Assert.Equal(TimeSpan.FromMilliseconds(expected),
            UniformResponseTime.Remaining(TimeSpan.FromMilliseconds(target), TimeSpan.FromMilliseconds(elapsed)));

    [Fact]
    public async Task Holding_waits_at_least_the_minimum()
    {
        var watch = Stopwatch.StartNew();
        await UniformResponseTime.Start().HoldAsync();
        Assert.True(watch.ElapsedMilliseconds >= 280, $"answered after {watch.ElapsedMilliseconds} ms");
    }
}
