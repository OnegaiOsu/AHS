using System.Diagnostics;
using HSAssist.Core.Inference;

namespace HSAssist.Tests;

public sealed class GpuTests
{
    [Fact]
    public void A_program_that_never_answers_is_stopped()
    {
        var clock = Stopwatch.StartNew();
        var (program, arguments) = OperatingSystem.IsWindows() ? ("cmd", "/c ping -n 60 127.0.0.1 >nul") : ("sleep", "60");
        Assert.Throws<IOException>(() => Gpu.FirstLine(program, arguments, 1));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 10);
        // One that answers is read as before.
        var (say, what) = OperatingSystem.IsWindows() ? ("cmd", "/c echo 581.29, 8.9") : ("echo", "581.29, 8.9");
        Assert.Equal(Gpu.Fit.Fits, Gpu.FitOf(Gpu.FirstLine(say, what, 20)));
    }
}
