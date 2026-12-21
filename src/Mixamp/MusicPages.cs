using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Data;
using System.Globalization;

namespace Mixamp;

public sealed class CreditConverter : IValueConverter
{
    public object? Convert(object value,Type targetType,object parameter,CultureInfo culture) =>
        value is Track track ? MusicCredit.For(track,(string)parameter) : null;
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture) => throw new NotSupportedException();
}

public partial class MainWindow
{
    async void OpenCreditLink(object sender,RoutedEventArgs e)
    {
        if (sender is not Hyperlink { Tag: MusicCredit credit } || Keyboard.Modifiers!=ModifierKeys.None) return;
        e.Handled=true;
        await PlaylistAction(()=>vm.OpenCredit(credit));
    }
}

sealed partial class Session
{
    MusicCredit? creditPage;
    public ArtistOverview? ArtistProfile { get; private set; }
    public bool IsLocalArtist => creditPage?.Local==true;

    public async Task PlayPopular(Track track)
    {
        if(ArtistProfile==null)return;
        var byId=ArtistProfile.Tracks.ToDictionary(t=>t.Id);
        var popular=ArtistProfile.Popular.Select(id=>byId[id]).ToArray();
        var at=Array.IndexOf(popular,track);
        if(at<0 || ChangingPlayer)return;
        if(OnAssistant){await SendQueue(CastDevice!,popular,at);return;}
        Queue.Clear();
        foreach(var item in popular)Queue.Add(item);
        queueId="";SetStationName("");index=at;
        await Start(track);
    }
    CancellationTokenSource? creditRequest;
    LocalPlaylist? localPlaylist;
    public LocalPlaylist[] SavedLocalPlaylists => Store.LocalPlaylists();
    public LocalPlaylist? CurrentLocalPlaylist => Section == "Local playlists" ? localPlaylist : null;
    public void OpenLocalPlaylist(LocalPlaylist playlist) => OpenLocal("Local playlists", playlist);
    bool IsMusicPage => IsNavPage || Section is "Artist" or "Album" or "Local library" or "Local playlists";
    public bool LocalOptionsVisible => Section is "Local library" or "Local playlists";

    public async Task OpenCredit(MusicCredit credit)
    {
        if (!IsNav(credit.Id) && !credit.Local && Api==null) throw new IOException("Connect to Plex to open this page.");
        if (Section is "Artist" or "Album" && credit==creditPage && Rows.Count>0 && !restoringPage) return;
        creditPage=credit;
        Section=credit.Kind=="Album" ? "Album" : "Artist";
        searchText="";Changed(nameof(SearchText));
        await LoadCredit(credit);
    }

    async Task LoadCredit(MusicCredit credit)
    {
        creditRequest?.Cancel();
        using var request=new CancellationTokenSource();
        creditRequest=request;
        Show([]);
        Status="Loading "+credit.Name+"…";
        try
        {
            Track[] tracks;
            if(credit.Kind=="Album")
                tracks=IsNav(credit.Id)?await NavServer.Tracks(credit.Id,false,request.Token):credit.Local ? credit.Ordered(Store.LocalTracks()) : await Library.CreditTracks(credit,request.Token);
            else
            {
                var profile=IsNav(credit.Id)?await NavServer.Artist(credit.Id,request.Token):credit.Local ? await Task.Run(()=>Store.LocalArtistReleases(credit,request.Token),request.Token)
                    : await Library.ArtistReleases(credit,request.Token);
                if(request.IsCancellationRequested)return;
                ArtistProfile=profile;
                tracks=profile.Tracks;
                Changed(nameof(ArtistProfile));
            }
            if(request.IsCancellationRequested)return;
            Show(tracks);
            Status=$"{tracks.Length:N0} tracks";
        }
        catch(OperationCanceledException) when(request.IsCancellationRequested) { }
        finally { if(creditRequest==request)creditRequest=null; }
    }

    void OpenLocal(string section,LocalPlaylist? playlist=null)
    {
        localPlaylist=playlist;
        Section=section;
        searchText="";Changed(nameof(SearchText));
        Show(section=="Local library" ? Store.LocalTracks() : playlist==null ? [] : Store.LocalTracks(playlist.Id));
        Status=$"{Rows.Count:N0} local tracks";
    }

    async Task LocalMusicAction(string command)
    {
        switch(command)
        {
            case "Local library": OpenLocal(command); break;
            case "Local playlists":
                var lists=Store.LocalPlaylists();
                OpenLocal(command,lists.Length==0 ? null : lists[Dialogs.Choose(command,lists.Select(p=>p.Name).ToArray())]);
                break;
            case "Add local audio files…":
                var picker=new Microsoft.Win32.OpenFileDialog {Title="Add to Local library",Multiselect=true,
                    Filter="Audio files|"+string.Join(";",MusicImport.Extensions.Select(ext=>"*"+ext))};
                if(picker.ShowDialog()!=true)return;
                await Task.Run(()=>Store.AddLocalFiles(picker.FileNames));
                OpenLocal("Local library");
                break;
            case "New local playlist…":
                OpenLocal("Local playlists",NewLocalPlaylist());
                break;
            case "Add to local playlist…":
                var tracks=Selection();
                if(tracks.Length==0 || !tracks.All(Store.IsLocal))throw new IOException("Choose tracks from the Local library.");
                var ids=tracks.Select(t=>t.Id).ToArray();
                var options=Store.LocalPlaylists();
                int index=Dialogs.Choose(command,[..options.Select(p=>p.Name),"New local playlist…"]);
                var target=index==options.Length ? NewLocalPlaylist() : options[index];
                Store.UpdateLocalPlaylist(target.Id,ids);
                OpenLocal("Local playlists",target);
                break;
            case "Remove from local playlist":
                if(localPlaylist==null)return;
                Store.UpdateLocalPlaylist(localPlaylist.Id,Selection().Select(t=>t.Id),remove:true);
                OpenLocal("Local playlists",localPlaylist);
                break;
            case "Delete local playlist…":
                if(localPlaylist==null || MessageBox.Show($"Delete “{localPlaylist.Name}” from Local playlists?",
                    "Delete local playlist",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
                Store.DeleteLocalPlaylist(localPlaylist.Id);
                Changed(nameof(SavedLocalPlaylists));
                OpenLocal("Local playlists",Store.LocalPlaylists().FirstOrDefault());
                break;
            case "Remove from Local library…":
                var selected=Selection();
                if(!Dialogs.Review("Remove from Local library","The audio files will stay on this device.",selected.Select(t=>t.Title),"Remove"))return;
                Store.RemoveLocalMusic(selected.Select(t=>t.Id));
                OpenLocal("Local library");
                break;
        }
    }

    LocalPlaylist NewLocalPlaylist()
    {
        var name=Dialogs.Input("New local playlist").Trim();
        var playlist = new LocalPlaylist(Store.CreateLocalPlaylist(name),name);
        Changed(nameof(SavedLocalPlaylists));
        return playlist;
    }
}
