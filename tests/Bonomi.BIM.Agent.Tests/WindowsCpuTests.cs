using Bonomi.BIM.Agent.Metrics;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RNF006")]
public class WindowsCpuTests
{
    [Fact]
    public void Cpu_percent_from_system_times_where_kernel_includes_idle()
    {
        var a = new WindowsCpuSample(Idle: 1000, Kernel: 1500, User: 500);
        var b = new WindowsCpuSample(Idle: 1600, Kernel: 2300, User: 900);
        // total = (2300-1500)+(900-500) = 1200 ; idle = 600 -> 50%
        Assert.Equal(50.0, WindowsCpuSample.CpuPercent(a, b), 1);
    }

    [Fact]
    public void Same_sample_is_zero()
    {
        var a = new WindowsCpuSample(1, 2, 3);
        Assert.Equal(0, WindowsCpuSample.CpuPercent(a, a));
    }

    [Fact]
    public void Memory_percent_from_total_and_available()
        => Assert.Equal(25.0, WindowsCpuSample.MemoryPercent(totalBytes: 8_000, availableBytes: 6_000), 1);
}
