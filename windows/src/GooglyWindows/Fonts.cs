using System.Windows.Media;

namespace GooglyWindows;

/// <summary>The bundled display faces (port of <c>Fonts.swift</c> <c>registerBundled</c>).</summary>
internal static class Fonts
{
    private static FontFamily? _display;

    /// <summary>Fredoka — the rounded display face from the design.</summary>
    public static FontFamily Display => _display ??= new FontFamily(
        new Uri("pack://application:,,,/"), "/Resources/Fredoka.ttf#Fredoka");
}
