namespace Mixamp.Core;

public record Change(Track Track, string Type, string From, string To, string Before, string After,
    string SourcePath = "", string TargetPath = "")
{
    // Keep older serialized journal entries byte-compatible with CompleteChange.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MatchAlbum { get; init; }

    public bool MatchesTrack(Track current)
    {
        if (current.Identity == Track.Identity) return true;
        if (Type != "Metadata" || Track.Parts.Length != 1 || current.Parts.Length != 1) return false;
        if (current.FilePath != Track.FilePath && current.FilePath != To) return false;
        var part = Track.Parts[0] with { File = current.FilePath };
        // A combined tag edit can also change the container size while Plex is indexing the move.
        if (From == "Tags" && part.Id.Length > 0 && part.Id == current.Parts[0].Id)
            part = part with { Size = current.Parts[0].Size };
        return current.Identity == (Track with { Parts = [part] }).Identity;
    }

    public Change Reverse() => Type switch
    {
        "Move" => this with { From = To, To = From, Before = After, After = Before,
            SourcePath = TargetPath, TargetPath = SourcePath },
        "Tags" => this with { Before = After, After = Before, To = TargetPath.Length == 0 ? To + ".redo" : TargetPath, TargetPath = To },
        _ => this with { Before = After, After = Before }
    };
}
public record UndoStep(long Id, string Name, Change Change, string Batch="")
{
    public bool DeferredMatch => Batch.StartsWith("match-local:",StringComparison.Ordinal);
    public bool IsMatch => DeferredMatch || Batch.StartsWith("match:",StringComparison.Ordinal) || Change.MatchAlbum!=null;
}
