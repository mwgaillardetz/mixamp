namespace Mixamp.Core;

public static class VisualizerStyles
{
    public const string Off = "Off", Pixels = "Pixel spectrum", Mirror = "Mirrored peaks", Dots = "Dot matrix", Wave = "Oscilloscope";
    public static IReadOnlyList<string> All { get; } = [Off, Pixels, Mirror, Dots, Wave];
    public static string Read(Store store, string oldMeterKey)
    {
        if (store.Get("installation", "nowPlayingVisualizer") is string saved && All.Contains(saved)) return saved;
        var background = store.Get("installation", "visualizerBackground");
        if (background != null && background != Off && All.Contains(background)) return background;
        return store.Get("installation", oldMeterKey) == "off" ? Off : Pixels;
    }
}
