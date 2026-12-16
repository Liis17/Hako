namespace Hako.Core;

public enum WindowBackdrop
{
    Acrylic,
    Mica
}

public static class WindowBackdrops
{
    public static WindowBackdrop Parse(string? value) =>
        string.Equals(value, "mica", StringComparison.OrdinalIgnoreCase) ? WindowBackdrop.Mica : WindowBackdrop.Acrylic;

    public static string ToTag(this WindowBackdrop backdrop) => backdrop == WindowBackdrop.Mica ? "mica" : "acrylic";
}
