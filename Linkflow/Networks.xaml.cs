using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Linkflow;
public partial class Networks : Window
{
    bool joining;
    public Networks()
    {
        InitializeComponent();
        Closing+=(_,e)=>e.Cancel=joining;
    }
    async void LoadNetworks(object sender,RoutedEventArgs e) => await Scan();
    async Task Scan()
    {
        Rescan.IsEnabled=false;
        Info.Text="Looking for nearby networks…";
        List.Children.Clear();
        try
        {
            var networks=await WifiService.ScanAsync();
            Info.Text=networks.Count==0?"No visible Wi-Fi networks. Check the radio and scan again.":
                "Each adapter joins one network at a time. To add a new network, connect in Windows first, then scan again.";
            foreach(var group in networks.GroupBy(n=>n.AdapterId))
            {
                List.Children.Add(new TextBlock{Text=group.First().AdapterName,Margin=new Thickness(6,8,0,4),Foreground=(Brush)FindResource("Accent"),FontWeight=FontWeights.SemiBold});
                foreach(var network in group)
                {
                    var row=new DockPanel{Margin=new Thickness(6,8,6,8)};
                    var action=new Button {Content=network.Connected?"Connected":network.Profile==null?"Set up":"Connect", MinWidth=102,
                        IsEnabled=!network.Connected,VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(8,0,0,0) };
                    if(network.Profile==null) action.Click+=WindowsWifi;
                    else action.Click+=async (_,_)=>await Connect(network);
                    DockPanel.SetDock(action,Dock.Right);
                    row.Children.Add(action);
                    row.Children.Add(new StackPanel{ Children={
                        new TextBlock{Text=network.Ssid, ToolTip=network.Ssid, TextTrimming=TextTrimming.CharacterEllipsis,FontWeight=FontWeights.SemiBold,FontSize=15},
                        new TextBlock{Text=$"{network.Signal}% signal   ·   {(network.Secure?"Secured":"Open")}"+(network.Profile!=null?"   ·   Saved":""),Style=(Style)FindResource("Sub")}
                    }});
                    List.Children.Add(row);
                }
            }
        }
        catch(Exception ex) {Info.Text=ex.Message;}
        finally {Rescan.IsEnabled=true;}
    }

    async Task Connect(WifiChoice network)
    {
        if(MessageBox.Show(this,$"Connect {network.AdapterName} to “{network.Ssid}”? This replaces its current connection and could interrupt other apps.",
            "Switch Wi-Fi",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        joining=true;
        List.IsEnabled=Rescan.IsEnabled=Done.IsEnabled=false;
        Info.Text="Waiting for Windows to confirm the connection…";
        try { await WifiService.ConnectAsync(network); await Scan(); }
        catch(Exception ex) { Info.Text=ex.Message; }
        finally {joining=false; List.IsEnabled=Rescan.IsEnabled=Done.IsEnabled=true;}
    }

    void WindowsWifi(object sender,RoutedEventArgs e) => Settings("ms-settings:network-wifi");
    void Location(object sender,RoutedEventArgs e) => Settings("ms-settings:privacy-location");
    void Settings(string target)
    {
        try {Process.Start(new ProcessStartInfo(target){UseShellExecute=true});}
        catch(Exception ex) {Info.Text=ex.Message;}
    }
}
