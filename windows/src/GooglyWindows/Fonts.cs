using System.Windows.Media;

namespace GooglyWindows;

/// <summary>The bundled display faces (port of <c>Fonts.swift</c> <c>registerBundled</c>).</summary>
internal static class Fonts
{
    private static FontFamily? _display;
    private static FontFamily? _sans;
    private static FontFamily? _mono;

    /// <summary>Fredoka — the rounded display face from the design.</summary>
    public static FontFamily Display => _display ??= new FontFamily(
        new Uri("pack://application:,,,/"), "/Resources/Fredoka.ttf#Fredoka");

    /// <summary>IBM Plex Sans — readable body face for research cards.</summary>
    public static FontFamily Sans => _sans ??= new FontFamily(
        new Uri("pack://application:,,,/"), "/Resources/IBMPlexSans.ttf#IBM Plex Sans");

    /// <summary>IBM Plex Mono — small uppercase labels and prompts.</summary>
    public static FontFamily Mono => _mono ??= new FontFamily(
        new Uri("pack://application:,,,/"), "/Resources/IBMPlexMono-Regular.ttf#IBM Plex Mono");
}
