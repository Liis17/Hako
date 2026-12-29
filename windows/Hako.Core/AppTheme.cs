namespace Hako.Core;

public enum AppTheme
{
    System,
    Light,
    Dark
}

public static class AppThemes
{
    public static AppTheme Parse(string? value) => value?.ToLowerInvariant() switch
    {
        "light" => AppTheme.Light,
        "dark" => AppTheme.Dark,
        _ => AppTheme.System
    };

    public static string ToTag(this AppTheme theme) => theme switch
    {
        AppTheme.Light => "light",
        AppTheme.Dark => "dark",
        _ => "system"
    };
}
