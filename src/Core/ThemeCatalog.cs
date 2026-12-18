namespace Mixamp.Core;

public sealed record ThemePalette(string Canvas, string Side, string Paper, string Stripe,
    string Ink, string Muted, string Accent, string Tint, string Line, string DeckTop, string DeckBottom);

public sealed record PlayerTheme(string Name, string Description, ThemePalette Palette);

public sealed record SelectionAccent(string Name, string Top, string Bottom, string Text);

public static class ThemeCatalog
{
    public const string Clicktunes = "Clicktunes";
    public const string ClicktunesDark = "Clicktunes Dark";

    public static IReadOnlyList<SelectionAccent> ClicktunesAccents { get; } =
    [
        new("Graphite", "#696969", "#484848", "#FFFFFF"),
        new("Peach", "#E4A383", "#C98262", "#261A16"),
        new("Green", "#B6DB6A", "#92BD4B", "#18200D"),
        new("Blue", "#386DAE", "#23538A", "#FFFFFF"),
        new("Purple", "#8B54A9", "#63357F", "#FFFFFF")
    ];

    public static SelectionAccent ResolveClicktunesAccent(string? name)
    {
        var label = name switch {
            "Dark peach" => "Peach", "Lime green" => "Green",
            "iTunes blue" => "Blue", "Joker purple" => "Purple", _ => name
        };
        return ClicktunesAccents.FirstOrDefault(a => a.Name == label) ?? ClicktunesAccents[0];
    }

    public static IReadOnlyList<PlayerTheme> All { get; } =
    [
        new(Clicktunes, "Classic iTunes · brushed graphite, glossy blue scrollbars and a pale green LCD", new(
            "#8C8C8C", "#C4CBD1", "#F8F9FA", "#E2EAF2", "#111316", "#2F353A",
            "#191D20", "#DEE5EB", "#62666A", "#B2B2B2", "#848484")),
        new(ClicktunesDark, "Graphite controls, slate library stripes and a pale green LCD", new(
            "#24272C", "#272D35", "#1A1D22", "#22272F", "#EEF1F5", "#B6BFCB",
            "#89BAF2", "#334B65", "#48505B", "#454A52", "#292D33")),
        new("Silver Halide", "Brushed silver with cool teal detailing", new(
            "#F4F5F3", "#E7EAE8", "#FAFBFA", "#EFF2F1", "#162A30", "#52646A",
            "#16696B", "#CEDDD9", "#CAD1CE", "#F8F9F8", "#CDD3D0")),
        new("Groovamp", "Gruvbox Dark · toasted browns, cream and amber", new(
            "#282828", "#32302F", "#1D2021", "#282828", "#EBDBB2", "#BDAE93",
            "#FABD2F", "#504638", "#665C54", "#504945", "#3C3836")),
        new("Bitstream 98", "Classic Winamp · graphite metal and a green LED display", new(
            "#292A3A", "#343546", "#080909", "#080909", "#E2E2EA", "#C7C6CE",
            "#20FF36", "#242965", "#595A70", "#525367", "#282939")),
        new("LimeWireframe", "Lime enamel, violet transport keys and a green LCD playlist", new(
            "#17250D", "#21360E", "#091006", "#101C09", "#EDFBCF", "#B5D399",
            "#AEFF38", "#354F18", "#4E702C", "#BFFF54", "#559600")),
        new("Phosphor FM", "Green phosphor on a dark terminal", new(
            "#0C1510", "#0F2015", "#101B13", "#132218", "#C4F4CD", "#8FBE99",
            "#8AFFA3", "#22452C", "#345F40", "#172E1E", "#122318")),
        new("Cyanotype", "Prussian blue ink on pale blue paper", new(
            "#DFEDF4", "#CEDFEA", "#F2F8FB", "#E5F0F6", "#123955", "#416074",
            "#005C91", "#B6D7E9", "#91B2C4", "#E2F0F6", "#A9CADC")),
        new("Dracula", "Pink LEDs on charcoal", new(
            "#282A36", "#242530", "#282A36", "#30323F", "#F8F8F2", "#C9BEDB",
            "#FF79C6", "#44475A", "#626580", "#353748", "#242530")),
        new("Nord", "Frost blue controls on slate", new(
            "#2E3440", "#282E39", "#2E3440", "#343B49", "#ECEFF4", "#CCD5E1",
            "#88C0D0", "#3B4252", "#566379", "#3B4252", "#2E3440")),
        new("Tokyo Night", "Ink blue with electric periwinkle accents", new(
            "#1A1B26", "#16161E", "#1F2335", "#24283B", "#C0CAF5", "#A9B1D6",
            "#7AA2F7", "#283457", "#414868", "#292E42", "#16161E")),
        new("Everforest", "Forest greens, warm parchment text and sage accents", new(
            "#2D353B", "#272E33", "#2D353B", "#343F44", "#D3C6AA", "#B5BDAB",
            "#A7C080", "#3C4841", "#4F585E", "#374145", "#272E33")),
        new("Rosé Pine Dawn", "Pale rose, plum ink and deep berry accents", new(
            "#FAF4ED", "#F2E9E1", "#FFFAF3", "#FAF4ED", "#575279", "#6E6A86",
            "#904563", "#F0DCE2", "#D8CFC8", "#FFFAF3", "#F2E9E1")),
    ];

    public static PlayerTheme Resolve(string? saved)
    {
        string? name = saved switch
        {
            "Solarized Light" => "Rosé Pine Dawn",
            "Silver Library" => "Silver Halide",
            "Terminal Green" => "Phosphor FM",
            "Midnight Amp" => "Bitstream 98",
            "Studio Dark" or "Ochre Rewind" => "Groovamp",
            "Velvet Mocha" or "Clickwheel Silver" => Clicktunes,
            "Fluent Light" => "Cyanotype",
            _ => saved
        };
        return All.FirstOrDefault(t => t.Name == name) ?? All.First(t=>t.Name==Clicktunes);
    }
}
