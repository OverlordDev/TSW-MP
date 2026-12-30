using System.Diagnostics;

namespace TswMp.Client;

/// <summary>Matches QueryPerformanceCounter milliseconds used by tswkin4.dll.</summary>
public static class GameClock
{
    public static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
    public static double MonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
