namespace Mixamp;

sealed partial class Session
{
    bool allowDownloads, playingDownload;
    string downloadedPlaylist="";
    OfflineLibrary Downloads => new(Store,Scope);

    public IReadOnlySet<string> DownloadedIds { get; private set; }=new HashSet<string>();
    void RefreshDownloadMarkers()
    {
        DownloadedIds=Downloads.AvailableIds();
        ScheduleWarmQueue();
        Changed(nameof(DownloadedIds));
    }

    void OpenDownloads(bool choose)
    {
        if(choose)
        {
            var lists=Downloads.Playlists();
            int choice=lists.Length==0 ? 0 : Dialogs.Choose("Downloads",["All downloaded tracks",..lists.Select(p=>p.Name)]);
            downloadedPlaylist=choice==0 ? "" : lists[choice-1].Id;
        }
        Section="Downloads";
        Show(Downloads.Tracks(downloadedPlaylist));
        CollectionCount=$"{Rows.Count:N0} downloaded tracks";Changed(nameof(CollectionCount));
    }

    public async Task DownloadPlaylist(PlaylistEntry entry) => await DownloadMusic([],entry.Id,entry.Name);
    async Task DownloadMusic(IEnumerable<string> ids,string list="",string name="")
    {
        var api=Api ?? throw new IOException("Connect to Plex to download music.");
        if(!allowDownloads)throw new IOException("Ask the server owner to enable downloads for this library.");
        try
        {
            var count=await Downloads.Download(api,ids,list,name,text=>Status=text,connection.Token);
            Status=$"{count:N0} tracks available in Downloads.";
        }
        finally { RefreshDownloadMarkers(); }
    }
}
