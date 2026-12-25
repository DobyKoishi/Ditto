using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class PlaytimeService
{
    public static PlaytimeData RecordSession(long sessionSeconds)
    {
        var data = LauncherConfigStore.LoadPlaytime();
        var clamped = Math.Max(0, sessionSeconds);
        data.LastSessionSeconds = clamped;
        data.TotalSeconds += clamped;
        LauncherConfigStore.SavePlaytime(data);
        return data;
    }

    public static PlaytimeData Reset()
    {
        var data = new PlaytimeData();
        LauncherConfigStore.SavePlaytime(data);
        return data;
    }

    public static string FormatDuration(long totalSeconds, bool chinese)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, totalSeconds));
        if (span.TotalHours >= 1)
        {
            return chinese
                ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分"
                : $"{(int)span.TotalHours}h {span.Minutes}m";
        }
        if (span.TotalMinutes >= 1)
        {
            return chinese
                ? $"{span.Minutes} 分 {span.Seconds} 秒"
                : $"{span.Minutes}m {span.Seconds}s";
        }
        return chinese ? $"{span.Seconds} 秒" : $"{span.Seconds}s";
    }
}
