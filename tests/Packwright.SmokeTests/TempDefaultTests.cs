using Packwright.Infrastructure;

namespace Packwright.SmokeTests;

/// <summary>
/// Temporary files go next to the output by default, and settings saved before that default (off, without anyone
/// choosing it) are switched on once; a choice the user made stays.
/// Usage: SmokeTests temp-default
/// </summary>
internal static class TempDefaultTests
{
    private static int _failures;

    public static int Run()
    {
        Check("a new install keeps them next to the output", AppSettingsNormalizer.Normalize(new AppSettings()).TempNextToOutput);
        Check("older settings with it off are switched on",
            AppSettingsNormalizer.Normalize(new AppSettings { TempNextToOutput = false }).TempNextToOutput);
        Check("a temporary folder the user picked stays in use",
            !AppSettingsNormalizer.Normalize(new AppSettings { TempNextToOutput = false, TempDirectory = @"D:\Temp" }).TempNextToOutput);
        Check("turning it off in Settings stays off",
            !AppSettingsNormalizer.Normalize(new AppSettings { TempNextToOutput = false, TempLocationChosen = true }).TempNextToOutput);
        Console.WriteLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }
}
