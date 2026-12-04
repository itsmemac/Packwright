namespace Packwright.Core.Tasks;

/// <summary>
/// Measures how fast a task's byte counter moves and estimates the time left. The rate is smoothed over the last few
/// seconds so a pause or a burst does not make the numbers jump, and it starts over whenever the step changes (a new
/// stage or total, or the counter going back), because each step counts its own bytes.
/// </summary>
public sealed class TransferRateMeter
{
    private const double SmoothingSeconds = 5;
    private const double SampleSeconds = 1;
    private const double WarmUpSeconds = 2;

    private string _stage = string.Empty;
    private long _total = -1;
    private long _lastBytes;
    private DateTime _lastTime;
    private DateTime _started;
    private double _rate;
    private bool _hasRate;

    /// <summary>Bytes per second, or null while there is not enough to go on yet.</summary>
    public double? BytesPerSecond => _hasRate && _rate > 0 ? _rate : null;

    /// <summary>Takes the latest counter reading.</summary>
    public void Update(string stage, long currentBytes, long totalBytes, DateTime nowUtc)
    {
        stage ??= string.Empty;
        if (!string.Equals(stage, _stage, StringComparison.Ordinal) || totalBytes != _total || currentBytes < _lastBytes)
        {
            _stage = stage;
            _total = totalBytes;
            _lastBytes = currentBytes;
            _lastTime = _started = nowUtc;
            _rate = 0;
            _hasRate = false;
            return;
        }
        double seconds = (nowUtc - _lastTime).TotalSeconds;
        if (seconds < SampleSeconds) return;
        double sample = (currentBytes - _lastBytes) / seconds;
        if (!_hasRate)
        {
            // Wait a moment before showing anything: the first second of a step is often reading headers or opening
            // files, which says little about the speed of the rest.
            if ((nowUtc - _started).TotalSeconds < WarmUpSeconds) return;
            // Nothing was taken in during the warm-up, so this first sample covers the whole step so far.
            _rate = sample;
            _hasRate = true;
        }
        else
        {
            double weight = 1 - Math.Exp(-seconds / SmoothingSeconds);
            _rate += (sample - _rate) * weight;
        }
        _lastBytes = currentBytes;
        _lastTime = nowUtc;
    }

    /// <summary>Time left for the current step at the current rate, or null when it cannot be told.</summary>
    public TimeSpan? Remaining(long currentBytes, long totalBytes)
    {
        if (BytesPerSecond is not { } rate || totalBytes <= 0) return null;
        double seconds = Math.Max(0, totalBytes - currentBytes) / rate;
        return seconds > TimeSpan.FromDays(30).TotalSeconds ? null : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>"850 KB/s", "12.4 MB/s", "305 MB/s", "1.2 GB/s": whole numbers from 100 up, one decimal below.</summary>
    public static string FormatRate(double bytesPerSecond)
    {
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s"];
        double value = Math.Max(0, bytesPerSecond);
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        string number = value >= 100 || unit == 0
            ? Math.Round(value).ToString("0", System.Globalization.CultureInfo.CurrentCulture)
            : value.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture);
        return $"{number} {units[unit]}";
    }

    /// <summary>"45 s", "12 min", "1 h 05 min".</summary>
    public static string FormatDuration(TimeSpan time)
    {
        if (time.TotalHours >= 1) return $"{(int)time.TotalHours} h {time.Minutes:00} min";
        if (time.TotalMinutes >= 10) return $"{(int)Math.Round(time.TotalMinutes)} min";
        if (time.TotalMinutes >= 1) return $"{(int)time.TotalMinutes} min {time.Seconds:00} s";
        return $"{Math.Max(1, (int)Math.Ceiling(time.TotalSeconds))} s";
    }
}
