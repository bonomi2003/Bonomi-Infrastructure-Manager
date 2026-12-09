using Bonomi.BIM.Agent.Metrics;

namespace Bonomi.BIM.Agent.Tests;

[Trait("Req", "RF027")]
public class ProcParserTests
{
    [Fact]
    public void Cpu_usage_is_computed_from_two_proc_stat_samples()
    {
        var a = ProcParser.ParseCpu("cpu  100 0 100 800 0 0 0 0 0 0\ncpu0 1 2 3");
        var b = ProcParser.ParseCpu("cpu  150 0 150 900 0 0 0 0 0 0\ncpu0 1 2 3");

        // delta total = 200, delta idle = 100 -> 50%
        Assert.Equal(50.0, ProcParser.CpuPercent(a, b), 1);
    }

    [Fact]
    public void Memory_usage_uses_mem_available()
    {
        const string meminfo = "MemTotal:        8000000 kB\nMemFree:          500000 kB\nMemAvailable:    6000000 kB\n";
        var (total, percent) = ProcParser.ParseMemory(meminfo);
        Assert.Equal(8000000L * 1024, total);
        Assert.Equal(25.0, percent, 1);
    }

    [Fact]
    public void Identical_samples_yield_zero_cpu()
    {
        var a = ProcParser.ParseCpu("cpu  100 0 100 800 0 0 0 0");
        Assert.Equal(0, ProcParser.CpuPercent(a, a));
    }
}
