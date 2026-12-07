using System.Windows.Input;

namespace Mixamp;

public partial class MainWindow
{
    readonly string trackDragFormat = "Mixamp.Tracks." + Guid.NewGuid().ToString("N");
    (Point Position, Track Track)? trackPress;
    DataGridCell? deferredCell;
    Session.PlaylistEntry? droppedPlaylist;

    void BeginTrackGesture(object sender, MouseButtonEventArgs e)
    {
        trackPress = null;
        deferredCell = null;
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None || vm.Api == null ||
            ItemsControl.ContainerFromElement(Songs,e.OriginalSource as DependencyObject) is not DataGridRow row ||
            row.Item is not Track { Id.Length: > 0 } track)
            return;
        trackPress = (e.GetPosition(Songs),track);
        // Let a plain click collapse the selection only after we know it wasn't a drag.
        if (row.IsSelected && Songs.SelectedItems.Count > 1 &&
            e.OriginalSource is DependencyObject source && FindCell(source) is {} cell)
        {
            deferredCell = cell;
            Songs.CaptureMouse();
            e.Handled = true;
        }
    }

    static DataGridCell? FindCell(DependencyObject? element)
    {
        while (element != null && element is not DataGridCell)
            element = element is FrameworkContentElement content ? content.Parent : System.Windows.Media.VisualTreeHelper.GetParent(element);
        return element as DataGridCell;
    }

    void FinishTrackClick(object sender, MouseButtonEventArgs e)
    {
        trackPress = null;
        if (deferredCell is not {} cell) return;
        deferredCell = null;
        Songs.ReleaseMouseCapture();
        Songs.UnselectAll();
        Songs.SelectedItem = cell.DataContext;
        Songs.CurrentCell = new DataGridCellInfo(cell);
        cell.Focus();
        e.Handled = true;
    }

    async void DragTracks(object sender, MouseEventArgs e)
    {
        if (trackPress is not {} start || e.LeftButton != MouseButtonState.Pressed) return;
        var distance = e.GetPosition(Songs) - start.Position;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        trackPress = null;
        e.Handled = true;
        Track[] tracks = deferredCell == null ? [start.Track] :
            Songs.SelectedItems.Cast<Track>().OrderBy(t => Songs.Items.IndexOf(t)).ToArray();
        deferredCell = null;
        if (Songs.IsMouseCaptureWithin) Mouse.Capture(null);
        if (tracks.Length == 0) return;
        var api = vm.Api;
        var rows = vm.DisplayRows;
        droppedPlaylist = null;
        var result = DragDrop.DoDragDrop(Songs,new DataObject(trackDragFormat,"tracks"),DragDropEffects.Copy);
        if (result == DragDropEffects.Copy && droppedPlaylist is {} playlist && vm.Api == api && vm.DisplayRows == rows)
            await PlaylistAction(() => vm.AppendToPlaylist(playlist,tracks));
    }

    void OverPlaylistFolder(object sender, DragEventArgs e)
    {
        if (!PlaylistFolder.IsExpanded && e.Data.GetDataPresent(trackDragFormat,false))
            PlaylistFolder.IsExpanded = true;
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    void EnablePlaylistDrop(ListBoxItem item, Session.PlaylistEntry entry)
    {
        item.AllowDrop = true;
        item.DragEnter += OverPlaylist;
        item.DragOver += OverPlaylist;
        item.DragLeave += (_, _) => item.ClearValue(BorderBrushProperty);
        item.Drop += (_, e) =>
        {
            item.ClearValue(BorderBrushProperty);
            if (!e.Data.GetDataPresent(trackDragFormat,false)) return;
            droppedPlaylist = entry;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
    }

    void OverPlaylist(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(trackDragFormat,false)) return;
        ((ListBoxItem)sender).SetResourceReference(BorderBrushProperty,"Accent");
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }
}
