using System.Collections.Specialized;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Mixamp;

public partial class MainWindow
{
    CancellationTokenSource? letterRequest;
    Dictionary<string,int> letterOffsets=[];
    bool letterRefreshQueued;
    Button? pendingLetter;
    int jumpNumber;

    void InitializeLetterIndex()
    {
        foreach(char letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ")
        {
            var button=new Button { Content=letter.ToString() };
            AutomationProperties.SetName(button,"Jump to "+letter);
            button.Click+=JumpToLetter;
            LetterButtons.Children.Add(button);
        }
        LetterToggle.Click+=(_,_)=>QueueLetterRefresh();
        Songs.IsVisibleChanged+=(_,_)=>QueueLetterRefresh();
        ((INotifyCollectionChanged)Songs.Items).CollectionChanged+=(_,_)=>{
            if(!vm.HasRemoteTrackOrder)QueueLetterRefresh();
        };
        vm.PropertyChanged+=(_,e)=>{
            if(vm.HasRemoteTrackOrder && e.PropertyName is (nameof(vm.SearchText) or nameof(vm.SearchField)))
            {
                letterRequest?.Cancel();
                letterOffsets=[];
                foreach(Button b in LetterButtons.Children)b.IsEnabled=false;
            }
            if(e.PropertyName is nameof(vm.Rows) or nameof(vm.Section) or nameof(vm.CollectionCount))QueueLetterRefresh();
        };
        Closed+=(_,_)=>letterRequest?.Cancel();
        QueueLetterRefresh();
    }

    void QueueLetterRefresh()
    {
        letterRequest?.Cancel();
        if(letterRefreshQueued)return;
        letterRefreshQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(RefreshLetters));
    }

    async void RefreshLetters()
    {
        letterRefreshQueued=false;
        bool remote=vm.HasRemoteTrackOrder;
        string column=remote ? vm.SortColumn : Songs.Items.SortDescriptions.FirstOrDefault().PropertyName ?? "";
        if(column==nameof(Track.AlbumArtistSortKey))column="Artist";
        if(column==nameof(Track.TrackArtistSortKey))column="ArtistDisplay";
        LetterToggle.Visibility=Songs.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        LetterToggle.IsEnabled=TrackLetters.Supports(column);
        LetterToggle.ToolTip=LetterToggle.IsEnabled ? "Show or hide letter index" : "Sort by a text column to jump by letter";
        bool open=Songs.IsVisible && LetterToggle.IsChecked==true && LetterToggle.IsEnabled;
        LetterStrip.Visibility=open ? Visibility.Visible : Visibility.Collapsed;
        using var request=new CancellationTokenSource();
        letterRequest=request;
        pendingLetter=null;
        try
        {
            letterOffsets=[];
            if(!open)return;
            foreach(Button b in LetterButtons.Children)
            {
                b.IsEnabled=true;
                b.ToolTip="Finding letters…";
            }
            var offsets=remote ? await vm.RemoteLetterOffsets(request.Token) :
                TrackLetters.FromKeys(Songs.Items.OfType<Track>().Select(t=>TrackLetters.Key(t,column)));
            if(request.IsCancellationRequested)return;
            letterOffsets=offsets;
        }
        catch(OperationCanceledException) when(request.IsCancellationRequested) { }
        catch(Exception ex){if(!request.IsCancellationRequested)vm.Status=Session.Message(ex);}
        finally
        {
            if(letterRequest==request)
            {
                letterRequest=null;
                if(open && !request.IsCancellationRequested)
                {
                    foreach(Button b in LetterButtons.Children)
                    {
                        b.IsEnabled=letterOffsets.ContainsKey((string)b.Content);
                        b.ToolTip=null;
                    }
                    if(pendingLetter is { IsEnabled:true } button)JumpToLetter(button,new RoutedEventArgs());
                    pendingLetter=null;
                }
            }
        }
    }

    async void JumpToLetter(object sender,RoutedEventArgs e)
    {
        if(letterRequest!=null)
        {
            pendingLetter=(Button)sender;
            return;
        }
        var offsets=letterOffsets;
        if(!offsets.TryGetValue((string)((Button)sender).Content,out var index))return;
        var jump=++jumpNumber;
        try
        {
            if(vm.HasRemoteTrackOrder && !await vm.LoadLetterTarget(index))return;
            if(jump!=jumpNumber || offsets!=letterOffsets || letterRefreshQueued || index>=Songs.Items.Count)return;
            Songs.SelectedIndex=index;
            Songs.ScrollIntoView(Songs.Items[index]);
            FindChild<ScrollViewer>(Songs)?.ScrollToVerticalOffset(index);
        }
        catch(Exception ex){vm.Status=Session.Message(ex);}
    }
}

sealed partial class Session
{
    internal bool HasRemoteTrackOrder => Ranged;

    internal Task<Dictionary<string,int>> RemoteLetterOffsets(CancellationToken ct)
    {
        if(Api==null || Rows is not SongRows)return Task.FromResult(new Dictionary<string,int>());
        var query=SearchText;
        var column=SortColumn;
        var reverse=Descending;
        if(Section=="Playlists")
        {
            var browser=playlistBrowser;
            return browser==null ? Task.FromResult(new Dictionary<string,int>()) :
                Task.Run(()=>browser.Letters(query,column,reverse,ct),ct);
        }
        var library=Library;
        var field=SearchField;
        return Task.Run(()=>library.SongLetters(column,reverse,query,field,ct),ct);
    }

    internal async Task<bool> LoadLetterTarget(int index)
    {
        if(Rows is not SongRows rows || Api==null)return false;
        int offset=index-index%SongPage.Size;
        if(!rows.HasPage(offset))
        {
            int generation=readGeneration;
            var page=await ReadPage(offset,search.Token);
            if(Rows!=rows || generation!=readGeneration || !Ranged)return false;
            rows.Apply(offset,page,index,IsRowSelected);
        }
        return index<rows.Count && rows[index] is not SongRows.Placeholder;
    }
}
