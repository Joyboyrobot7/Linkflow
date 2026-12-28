using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Shape = System.Windows.Shapes.Path;

namespace Linkflow;

public partial class MainWindow : Window
{
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly Dictionary<string,bool> choices = new();
    readonly Dictionary<string,TextBlock> labels = new();
    readonly Dictionary<string,long> previous = new();
    readonly Dictionary<string,string> receipt = new();
    readonly List<double> samples = new();
    readonly Stopwatch elapsed = new();
    List<Link> adapters = new();
    Transfer? current;
    CancellationTokenSource? cancel;
    double lastTime;
    string? resultPath;
    bool closeAfter, reading;
    string folder = Downloads();

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
    static string Downloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(id,0,0,out var ptr) == 0)
        {
            try
            {
                var path = Marshal.PtrToStringUni(ptr);
                if (Directory.Exists(path)) return path;
            }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    public MainWindow()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        SetFolder(folder);
        tick.Tick += (_,_)=>UpdateTransfer();
        poll.Tick += async (_,_)=>await Scan();
    }

    async void OnLoaded(object sender,RoutedEventArgs e)
    {
        await Scan(true);
        poll.Start();
        Url.Focus();
    }

    void SetFolder(string path)
    {
        folder = path;
        Destination.Text = folder;
        Destination.ToolTip = folder;
    }

    async Task Scan(bool force=false)
    {
        if (current!=null || reading) return;
        reading = true;
        try
        {
            var found = await Task.Run(Link.Find);
            if(current!=null || (!force && adapters.SequenceEqual(found))) return;
            adapters = found;
            Rows.Children.Clear();
            labels.Clear();
            foreach (var link in adapters)
            {
                if(link.Ready && !choices.ContainsKey(link.Id)) choices[link.Id]=true;
                var row = new DockPanel { Margin = new Thickness(0,8,2,9), ToolTip=link.Description };
                var toggle = new CheckBox { IsEnabled=link.Ready, IsChecked=link.Ready && choices.GetValueOrDefault(link.Id),
                    Style=(Style)FindResource("Switch"), VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(8,0,0,0) };
                System.Windows.Automation.AutomationProperties.SetName(toggle,"Use "+link.Name);
                toggle.Click += (_,_)=> { choices[link.Id] = toggle.IsChecked==true; Summary(); };
                DockPanel.SetDock(toggle,Dock.Right);
                row.Children.Add(toggle);
                var icon = new Border { Background=BrushOf(link.Ready?"Ice":"Field"), Width=41,Height=41,CornerRadius=new(13), Margin=new(0,0,11,0),
                    Child=new Shape { Style=(Style)FindResource("Icon"), Data=(Geometry)FindResource(link.Wireless?"Wifi":"Cable"), Stroke=BrushOf(link.Ready?"Accent":"Muted"),
                    VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center }};
                DockPanel.SetDock(icon,Dock.Left);
                row.Children.Add(icon);
                var name = new TextBlock { Text=link.Name, FontWeight=FontWeights.SemiBold, FontSize=15, TextTrimming=TextTrimming.CharacterEllipsis };
                var label = new TextBlock { Style=(Style)FindResource("Sub"), Margin=new(0,2,0,0),
                    Text=link.Ready?receipt.GetValueOrDefault(link.Id,$"Connected  ·  {link.Address}"):"Disconnected", TextWrapping=TextWrapping.NoWrap, TextTrimming=TextTrimming.CharacterEllipsis };
                labels[link.Id]=label;
                row.Children.Add(new StackPanel { VerticalAlignment=VerticalAlignment.Center, Children={name,label} });
                Rows.Children.Add(row);
            }
            if (adapters.Count==0) Rows.Children.Add(new TextBlock{Style=(Style)FindResource("Sub"),Text="No network adapters found."});
            Summary();
        }
        catch(Exception ex) { Warn("Could not read the network adapters. "+ex.Message); }
        finally { reading=false; }
    }

    Brush BrushOf(string key) => (Brush)FindResource(key);
    Link[] Selected() => adapters.Where(x=>x.Ready && choices.GetValueOrDefault(x.Id)).ToArray();
    void Summary()
    {
        int count=Selected().Length;
        int connected=adapters.Count(x=>x.Ready);
        Start.IsEnabled=count>0 && current==null;
        Selection.Text=count switch { 0=>"Select a connection to start",1=>"1 connection selected",_=>$"{count} connections selected" };
        if(connected<2)
        {
            HintTitle.Text=connected==0?"Get connected":"Add a second connection";
            Hint.Text=connected==0?"Connect a network with an IPv4 gateway. Linkflow checks again every five seconds.":
                "Use a separate internet source via Ethernet, USB tethering or a second Wi-Fi adapter.";
        }
        else
        {
            HintTitle.Text=count>1?"Ready to combine":"Select your connections";
            Hint.Text=count>1?"Each selected network will use data. Faster links download more of the file.":"Turn on two or more independent connections to split a supported file.";
        }
    }

    async void RefreshClick(object sender,RoutedEventArgs e) => await Scan(true);

    void PasteClick(object sender,RoutedEventArgs e)
    {
        try
        {
            var value=Clipboard.GetText().Trim();
            if(value.Length==0) { Warn("Copy a file link to the clipboard first."); return; }
            SetUrl(value);
        }
        catch (Exception) { Warn("The clipboard is busy. Paste the link with Ctrl+V."); }
    }
    void SetUrl(string value) { Url.Text=value; Url.Focus(); Url.CaretIndex=value.Length; }
    void UrlChanged(object sender,TextChangedEventArgs e)
    {
        UrlHint.Visibility=Url.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        if(Error!=null) Error.Visibility=Visibility.Collapsed;
    }
    void UrlKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Start.IsEnabled){ e.Handled=true; StartClick(Start,e); }
    }
    void DragOverWindow(object sender,DragEventArgs e)
    {
        e.Effects=current==null && e.Data.GetDataPresent(DataFormats.UnicodeText)?DragDropEffects.Copy:DragDropEffects.None;
        e.Handled=true;
    }
    void DropLink(object sender,DragEventArgs e)
    {
        e.Handled=true;
        if(current==null && e.Data.GetData(DataFormats.UnicodeText) is string text) SetUrl(text.Trim());
    }
    void SelectFolder(object sender,RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title="Choose a download folder", InitialDirectory=folder };
        if(picker.ShowDialog(this)==true) SetFolder(picker.FolderName);
    }
    void ToggleOptions(object sender,RoutedEventArgs e)
    {
        bool show=Advanced.Visibility!=Visibility.Visible;
        Advanced.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        Options.Content=show?"Remove checksum":"Verify SHA-256";
        if(show) Hash.Focus();
        else Hash.Clear();
    }
    void Warn(string message)
    {
        Error.Text=message;
        Error.Visibility=Visibility.Visible;
    }

    void Busy(bool busy)
    {
        Rows.IsEnabled=Refresh.IsEnabled=WifiButton.IsEnabled=Form.IsEnabled=!busy;
        Start.IsEnabled=!busy && Selected().Length>0;
        Action.Visibility=busy||resultPath!=null?Visibility.Visible:Visibility.Collapsed;
        Action.IsEnabled=true;
        Action.Content=busy?"Cancel":"Show file";
        if(busy) { tick.Start(); poll.Stop(); } else { tick.Stop(); poll.Start(); }
    }

    async void StartClick(object sender,RoutedEventArgs e)
    {
        if(current!=null) return;
        if(!Uri.TryCreate(Url.Text.Trim(),UriKind.Absolute,out var uri)||!Transfer.IsWeb(uri))
        { Warn("Paste an HTTP or HTTPS link directly to the file."); Url.Focus(); return; }
        Transfer job;
        try { job = new Transfer(uri,folder,Rename.Text,Selected(),Hash.Text); }
        catch(Exception ex) { Warn(ex.Message); return; }
        current=job;
        cancel=new();
        var token=cancel.Token;
        Error.Visibility=Visibility.Collapsed;
        resultPath=null;
        samples.Clear(); previous.Clear(); receipt.Clear();
        foreach(var adapter in adapters.Where(x=>x.Ready)) labels[adapter.Id].Text="Not selected";
        SpeedLabel.Text="Combined speed";
        elapsed.Restart(); lastTime=0;
        Light.Fill=ColorBrush("#74ECC3");
        Busy(true);
        UpdateTransfer();
        Action.BringIntoView();
        try
        {
            resultPath=await Task.Run(()=>job.RunAsync(token));
            UpdateTransfer();
            var contributing=job.Channels.Count(c=>c.Saved>0);
            foreach (var ch in job.Channels)
            {
                receipt[ch.Link.Id]=$"Last file  ·  {Size(ch.Saved)}";
                labels[ch.Link.Id].Text=receipt[ch.Link.Id];
            }
            Status.Text="Download complete";
            string savedName=Path.GetFileName(resultPath);
            if(savedName.Length>65) savedName=savedName[..52]+"…"+savedName[^10..];
            Note.Text=savedName+"  ·  "+ (contributing>1?$"{contributing} connections": "1 connection")+
                (job.Digest==null?"":"  ·  SHA-256 verified") + (job.ZoneMarked?"":"  ·  Internet zone unavailable")+
                (job.UsedRanges? "" : (job.Detail==""?"":"\n"+job.Detail));
            Percent.Text="100%";
            FillScale.ScaleX=1;
            Progress.Text=Size(job.Done)+" saved  ·  "+Duration(elapsed.Elapsed.TotalSeconds);
            SpeedLabel.Text="Average speed";
            Speed.Text=Rate(job.Done / Math.Max(elapsed.Elapsed.TotalSeconds,.01));
            Url.Clear(); Rename.Clear(); Hash.Clear();
        }
        catch(OperationCanceledException)
        {
            Status.Text="Download canceled";
            Note.Text="The partial file was removed. Start again when you’re ready.";
            ResetProgress();
        }
        catch(Exception ex)
        {
            Status.Text="Download failed";
            Light.Fill=ColorBrush("#FFAD97");
            Note.Text=ex.Message;
            ResetProgress();
        }
        finally
        {
            elapsed.Stop();
            current=null;
            cancel.Dispose(); cancel=null;
            job.Dispose();
            Busy(false);
            if(closeAfter) Close();
            else await Scan(true);
        }
    }

    void ResetProgress()
    {
        Percent.Text="0%"; FillScale.ScaleX=0;
        Speed.Text="0.0"; Progress.Text="No file saved";
        samples.Clear(); DrawGraph();
    }
    void ActionClick(object sender,RoutedEventArgs e)
    {
        if (cancel!=null)
        {
            cancel.Cancel();
            Action.IsEnabled=false;
            Action.Content="Canceling…";
        }
        else if(resultPath!=null)
        {
            if(!File.Exists(resultPath)) { Warn("The downloaded file was moved or deleted."); return; }
            try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\""+resultPath+"\"") {UseShellExecute=true}); }
            catch(Exception ex) { Warn(ex.Message); }
        }
    }

    static SolidColorBrush ColorBrush(string value) => new((Color)ColorConverter.ConvertFromString(value));
    static string Rate(double bytesPerSecond) => (bytesPerSecond * .000008).ToString("0.0");
    static string Size(long n)
    {
        string[] units=["B","KiB","MiB","GiB","TiB"];
        int index=0; double value=n;
        while(value>=1024 && index<units.Length-1) {value/=1024;index++;}
        return $"{value:0.#} {units[index]}";
    }
    static string Duration(double seconds)
    {
        if(seconds<1) return "<1 s";
        if(seconds>3600000) return ">1000 h";
        var t=TimeSpan.FromSeconds(seconds);
        return t.TotalHours>=1?$"{(int)t.TotalHours} h {t.Minutes} min":t.Minutes>0?$"{t.Minutes} min {t.Seconds} s":$"{t.Seconds} s";
    }
    void UpdateTransfer()
    {
        if(current==null) return;
        double now=elapsed.Elapsed.TotalSeconds, seconds=Math.Max(.05,now-lastTime), speed=0;
        lastTime=now;
        foreach(var ch in current.Channels)
        {
            var bytes=Interlocked.Read(ref ch.Received);
            double delta=(bytes-previous.GetValueOrDefault(ch.Link.Id))/seconds;
            speed+=delta;
            previous[ch.Link.Id]=bytes;
            var label=labels[ch.Link.Id];
            label.Text=ch.State=="Downloading"?$"{Rate(delta)} Mbps  ·  {Size(bytes)}":ch.State;
            label.ToolTip=$"{ch.State} · {Size(bytes)} received";
        }
        if (seconds>.1) samples.Add(speed);
        if(samples.Count>75) samples.RemoveAt(0);
        DrawGraph();
        long total=Interlocked.Read(ref current.Length), done=current.Done;
        double fraction=total>0?Math.Clamp((double)done/total,0,1):0;
        FillScale.ScaleX=fraction;
        Percent.Text=total>0?$"{fraction:0.0%}":"—";
        Progress.Text=Size(done)+(total>0?" of "+Size(total):" transferred");
        var smooth=samples.Count<1?0:samples.TakeLast(5).Average();
        if(total>done && smooth>0 && now>1.5) Progress.Text+="  ·  "+Duration((total-done)/smooth)+" left";
        Status.Text=current.Phase;
        Note.Text=string.IsNullOrEmpty(current.Detail)?"Downloading from "+current.Host:current.Detail;
        Speed.Text=Rate(smooth);
    }
    void GraphSized(object sender,SizeChangedEventArgs e) => DrawGraph();
    void DrawGraph()
    {
        double w=Graph.ActualWidth-4,h=Graph.ActualHeight-4;
        if(w<8 || h<8 || Line==null) return;
        double max=Math.Max(1,samples.DefaultIfEmpty(0).Max())*1.07;
        var pts=new PointCollection();
        for(int i=0;i<75;i++)
        {
            int sample=i-75+samples.Count;
            double val=sample<0?0:samples[sample];
            pts.Add(new Point(w*i/74,h-(h-4)*val/max));
        }
        Line.Points=pts;
        Area.Points=new PointCollection(pts){new(w,h),new(0,h)};
        Canvas.SetLeft(Dot,w-3.5);Canvas.SetTop(Dot,pts[^1].Y-3.5);
    }
    void OnClosing(object? sender,CancelEventArgs e)
    {
        if(current!=null)
        {
            e.Cancel=true;
            if(!closeAfter && MessageBox.Show(this,"Cancel the active download, remove the partial file and exit?","Linkflow",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes)
            { closeAfter=true; cancel?.Cancel(); }
        }
        else { poll.Stop(); tick.Stop(); }
    }
    async void ShowWifi(object sender,RoutedEventArgs e)
    {
        new Networks { Owner=this }.ShowDialog();
        await Scan(true);
    }
    void ShowHelp(object sender,RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "1. Connect independent internet sources. Try Wi-Fi with Ethernet, USB phone tethering, or another Wi-Fi adapter. Two paths to the same router may share one speed limit.\n\n"+
            "2. Choose your adapters. Connected IPv4 adapters start selected. Turn off any you do not want to charge for data. Linkflow makes direct connections and does not use a system proxy. If you rely on a VPN, check its routing rules first.\n\n"+
            "3. Copy the direct download link from your browser. Paste or drop it here. Choose a name or verify a SHA-256 checksum if needed.\n\n"+
            "Linkflow divides compatible files into verified byte ranges. Servers without range support use one connection. Without a strong version tag, splitting requires an expected SHA-256. Sign-in pages and browser cookies are not supported.\n\n"+
            "This applies to downloads started in Linkflow. Other apps and Windows routing stay unchanged.",
            "How Linkflow works",MessageBoxButton.OK,MessageBoxImage.Information);
    }
}
