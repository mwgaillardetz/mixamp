using System.Globalization;
using System.Windows.Data;

namespace Mixamp;

// Navigation buttons and playlist buttons live at different levels of the tree.
// Match by command or stable playlist ID, never by the displayed label.
public sealed class SidebarSelection : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values switch
        {
            [string section, string command, _] => section == command,
            [string section, NavPlaylist list, Session session] => session.IsCurrentNavList(section, list),
            _ => false
        };

    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

sealed partial class Session
{
    internal bool IsCurrentNavList(string section, NavPlaylist list) =>
        section == NavLists && navPlaylist?.Id == list.Id;
}
