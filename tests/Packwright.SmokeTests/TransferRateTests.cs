using Packwright.Core.Tasks;

namespace Packwright.SmokeTests;

/// <summary>
/// The transfer rate and time left shown on the Tasks page, fed with made-up readings at set times.
/// Usage: SmokeTests transfer-rate
/// </summary>
internal static class TransferRateTests
{
    private static int _failures;

    public static int Run()
    {
        const long MiB = 1024 * 1024;
        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime At(double seconds) => start.AddSeconds(seconds);

        Console.WriteLine("== a steady 100 MiB/s");
        var meter = new TransferRateMeter();
        long total = 10_000 * MiB;
        meter.Update("Writing", 0, total, At(0));
        meter.Update("Writing", 100 * MiB, total, At(1));
        Check("nothing is shown during the first moments", meter.BytesPerSecond is null);
        for (int second = 2; second <= 20; second++) meter.Update("Writing", second * 100 * MiB, total, At(second));
        Check("the rate is 100 MiB/s", meter.BytesPerSecond is { } rate && Math.Abs(rate - 100 * MiB) < MiB);
        Check("80 s left for the last 8000 MiB",
            meter.Remaining(2000 * MiB, total) is { } left && Math.Abs(left.TotalSeconds - 80) < 1);
        meter.Update("Writing", 2000 * MiB + 1, total, At(20.4));
        Check("readings closer than a second apart are kept for later", meter.BytesPerSecond is { } same && Math.Abs(same - 100 * MiB) < MiB);

        Console.WriteLine("== slowing down");
        long bytes = 2000 * MiB;
        for (int second = 21; second <= 40; second++) meter.Update("Writing", bytes += 10 * MiB, total, At(second));
        Check("the rate follows a slowdown within seconds", meter.BytesPerSecond is { } slow && slow < 15 * MiB && slow > 9 * MiB);

        Console.WriteLine("== a new step");
        meter.Update("Verifying", 0, 500 * MiB, At(41));
        Check("starts over when the step changes", meter.BytesPerSecond is null);
        meter.Update("Verifying", 100 * MiB, 500 * MiB, At(44));
        Check("and measures the new step on its own", meter.BytesPerSecond is { } verify && Math.Abs(verify - 100 * MiB / 3d) < MiB);
        meter.Update("Verifying", 50 * MiB, 500 * MiB, At(46));
        Check("starts over when the counter goes back", meter.BytesPerSecond is null);

        Console.WriteLine("== stalled");
        var stalled = new TransferRateMeter();
        stalled.Update("Writing", 0, total, At(0));
        stalled.Update("Writing", 0, total, At(5));
        Check("no rate and no time left while nothing moves", stalled.BytesPerSecond is null && stalled.Remaining(0, total) is null);

        Console.WriteLine("== durations");
        Check("45 s", TransferRateMeter.FormatDuration(TimeSpan.FromSeconds(44.2)) == "45 s");
        Check("3 min 05 s", TransferRateMeter.FormatDuration(TimeSpan.FromSeconds(185)) == "3 min 05 s");
        Check("25 min", TransferRateMeter.FormatDuration(TimeSpan.FromMinutes(25.2)) == "25 min");
        Check("2 h 07 min", TransferRateMeter.FormatDuration(TimeSpan.FromMinutes(127)) == "2 h 07 min");

        Console.WriteLine("== speeds");
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Check("305 MB/s", TransferRateMeter.FormatRate(305.07 * MiB) == "305 MB/s");
        Check("12.4 MB/s", TransferRateMeter.FormatRate(12.4 * MiB) == "12.4 MB/s");
        Check("1.2 GB/s", TransferRateMeter.FormatRate(1.2 * 1024 * MiB) == "1.2 GB/s");
        Check("850 KB/s", TransferRateMeter.FormatRate(850 * 1024) == "850 KB/s");

        Console.WriteLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }
}
